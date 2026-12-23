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
let { startStack, SWARM_URL } = await import('./stack.mjs');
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
async function verify(account, title) {
    let result = await post(account.ctx, 'LLMAssistantGetSchedules', { session_id: account.sessionId });
    assert.equal(result.success, true, JSON.stringify(result));
    assert.equal(result.schedules.length, 1);
    assert.equal(result.schedules[0].title, title);
    assert.equal(result.schedules[0].trigger.everyMinutes, 45);
    assert.equal(result.schedules[0].task, undefined);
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
    await stack.restart();
    first.sessionId = await session(first.ctx);
    second.sessionId = await session(second.ctx);
    await verify(first, 'Alpha legacy');
    await verify(second, 'Beta legacy');
    console.log('Two-user legacy schedules remained isolated after restart.');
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
