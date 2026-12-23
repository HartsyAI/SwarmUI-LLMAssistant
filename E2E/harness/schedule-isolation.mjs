// Runs in the Playwright worker with a separate authenticated stack and temporary data.
import assert from 'node:assert/strict';
import net from 'node:net';
import { request } from '@playwright/test';

async function unusedPort() {
    let server = net.createServer();
    await new Promise((resolve, reject) => server.once('error', reject).listen(0, '127.0.0.1', resolve));
    let port = server.address().port;
    await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
    return port;
}

export async function runScheduleIsolation() {
let oldSwarmPort = process.env.E2E_SWARM_PORT, oldMockPort = process.env.E2E_MOCK_PORT;
process.env.E2E_SWARM_PORT = String(await unusedPort());
do { process.env.E2E_MOCK_PORT = String(await unusedPort()); } while (process.env.E2E_MOCK_PORT === process.env.E2E_SWARM_PORT);
let { startStack, SWARM_URL, MOCK_URL } = await import('./stack.mjs');
let stack;
let contexts = [];
async function post(ctx, route, data = {}) {
    let response = await ctx.post(`${SWARM_URL}/API/${route}`, { data });
    assert.ok(response.ok(), `${route}: HTTP ${response.status()}`);
    return await response.json();
}
async function session(ctx) {
    let result = await post(ctx, 'GetNewSession');
    assert.ok(result.session_id, 'Expected an authenticated Swarm session');
    return result.session_id;
}
async function account(name) {
    let ctx = await request.newContext();
    contexts.push(ctx);
    let credentials = { username: name, password: 'Only-Test-Pass-4932' };
    assert.equal((await post(ctx, 'RegisterBasic', credentials)).success, 'true');
    assert.equal((await post(ctx, 'Login', credentials)).success, 'true');
    return { ctx, sessionId: await session(ctx) };
}
async function verify(account, title, count = 1) {
    let result = await post(account.ctx, 'LLMAssistantGetSchedules', { session_id: account.sessionId });
    assert.equal(result.success, true, JSON.stringify(result));
    assert.equal(result.schedules.length, count);
    let record = result.schedules.find(s => s.title === title);
    assert.ok(record, `Missing ${title}`);
    assert.equal(record.trigger.everyMinutes, 45);
    assert.equal(record.task, undefined);
}
async function until(description, check, timeoutMs = 90000) {
    let deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        let result = await check();
        if (result) return result;
        await new Promise(resolve => setTimeout(resolve, 500));
    }
    throw new Error(`Timed out waiting for ${description}`);
}
try {
    stack = await startStack({ isolated: true });
    let first = await account('alphaschedule');
    let second = await account('betaschedule');
    for (let [owner, title] of [[first, 'Alpha legacy'], [second, 'Beta legacy']]) {
        let result = await post(owner.ctx, 'LLMAssistantSaveSchedule', {
            session_id: owner.sessionId,
            schedule: { title, prompt: 'Legacy test', enabled: false, trigger: { kind: 'every', everyMinutes: 45 }, toolIds: [] }
        });
        assert.equal(result.success, true, JSON.stringify(result));
    }
    await verify(first, 'Alpha legacy');
    await verify(second, 'Beta legacy');
    let mock = await request.newContext();
    contexts.push(mock);
    let scenario = await mock.put(`${MOCK_URL}/__scenarios`, { data: [{ match: 'legacy-catchup-unique', rounds: [{ text: 'Legacy catch-up completed.' }] }] });
    assert.ok(scenario.ok());
    let due = Date.now() + 20000;
    let saved = await post(first.ctx, 'LLMAssistantSaveSchedule', {
        session_id: first.sessionId,
        schedule: { title: 'Legacy catch-up', prompt: 'legacy-catchup-unique', model: 'mock-model', enabled: true,
            trigger: { kind: 'at', at: new Date(due).toISOString() }, toolIds: [] }
    });
    assert.equal(saved.success, true, JSON.stringify(saved));
    await stack.restart(async () => {
        assert.ok(Date.now() < due, 'The old server must stop before the schedule is due');
        await new Promise(resolve => setTimeout(resolve, Math.max(0, due - Date.now() + 100)));
    });
    // No user reconnects until the mock has received the scheduled request: the scheduler must discover the owner itself.
    await until('the background catch-up model request', async () => {
        let response = await mock.get(`${MOCK_URL}/__requests`);
        return (await response.json()).some(r => JSON.stringify(r.body).includes('legacy-catchup-unique'));
    });
    first.sessionId = await session(first.ctx);
    second.sessionId = await session(second.ctx);
    await verify(first, 'Alpha legacy', 2);
    await verify(second, 'Beta legacy');
    let finished = await until('the catch-up run to finish', async () => {
        let list = await post(first.ctx, 'LLMAssistantGetSchedules', { session_id: first.sessionId });
        let item = list.schedules?.find(s => s.id === saved.id);
        if (!item?.lastThreadId) return null;
        let result = await post(first.ctx, 'LLMAssistantGetThread', { session_id: first.sessionId, threadId: item.lastThreadId });
        return result.thread?.sessionStatus === 'done' ? { item, thread: result.thread } : null;
    });
    assert.equal(finished.item.runCount, 1);
    assert.equal(finished.item.enabled, false);
    assert.equal(finished.item.task, undefined);
    assert.equal(finished.thread.lastReport, 'Legacy catch-up completed.');
    await new Promise(resolve => setTimeout(resolve, 11000));
    let list = await post(first.ctx, 'LLMAssistantGetSchedules', { session_id: first.sessionId });
    assert.equal(list.schedules.find(s => s.id === saved.id).runCount, 1);
    console.log('Two-user legacy schedules remained isolated after restart.');
    console.log('A legacy one-time schedule caught up once while its owner was disconnected.');
}
finally {
    try {
        for (let ctx of contexts) await ctx.dispose();
    }
    finally {
        try {
            if (stack) await stack.dispose();
        }
        finally {
            if (oldSwarmPort === undefined) delete process.env.E2E_SWARM_PORT; else process.env.E2E_SWARM_PORT = oldSwarmPort;
            if (oldMockPort === undefined) delete process.env.E2E_MOCK_PORT; else process.env.E2E_MOCK_PORT = oldMockPort;
        }
    }
}
}
