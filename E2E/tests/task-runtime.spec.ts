import { test, expect, api, lastAssistant, mockRequests, reopen, send, setScenarios } from './fixtures';
import type { Page } from '@playwright/test';

// Exercise the authenticated browser session against a real scheduler and the scripted model.
async function save(page: Page, task: Record<string, unknown>, extra: Record<string, unknown> = {}): Promise<string> {
    let schedule = {
        title: 'Task test', prompt: 'runtime-test', assistantId: 'default', model: 'mock-model', enabled: true, toolIds: [],
        task: { mode: 'silent', triggers: [{ kind: 'manual' }], ...task }, ...extra
    };
    let reply = await api(page, 'LLMAssistantSaveSchedule', { schedule });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
    return reply.id;
}

async function get(page: Page, id: string) {
    let reply = await api(page, 'LLMAssistantGetSchedules');
    return reply.schedules.find((s: any) => s.id === id);
}

async function run(page: Page, scheduleId: string) {
    let reply = await api(page, 'LLMAssistantRunSchedule', { scheduleId });
    expect(reply.started, JSON.stringify(reply)).toBe(true);
}

async function done(page: Page, id: string, count = 1) {
    await expect.poll(async () => {
        let task = await get(page, id);
        return { runs: task.runCount, status: task.history?.[0]?.status, error: task.history?.[0]?.status === 'failed' ? task.history[0].reason : '' };
    }, { timeout: 30_000 }).toEqual({ runs: count, status: 'done', error: '' });
    return await get(page, id);
}

async function thread(page: Page, threadId: string) {
    return (await api(page, 'LLMAssistantGetThread', { threadId })).thread;
}

test('task state controls drive ordered silent actions and the daily limit also applies to Run now', async ({ llm }) => {
    let id = await save(llm, {
        policy: { maxRunsPerDay: 1 },
        branches: [
            { when: { field: 'state.count', op: 'gte', value: 3 }, actions: [
                { kind: 'increment', key: 'count', value: 2 }, { kind: 'set', key: 'checked', value: true }
            ] },
            { actions: [{ kind: 'set', key: 'wrong', value: true }] }
        ]
    }, { prompt: '' });
    await llm.locator('#llma-tasks-btn').click();
    let row = llm.locator('[data-schedule-id="' + id + '"]');
    await row.locator('.llma-task-history > summary').click();
    await row.getByLabel('Task state key').fill('count');
    await row.getByLabel('Task state value').fill('3');
    await row.getByRole('button', { name: 'Set variable' }).click();
    await expect.poll(async () => (await get(llm, id)).state?.count).toBe(3);
    await row.locator('.llma-schedule-run').click();
    let saved = await done(llm, id);
    expect(saved.state).toEqual({ count: 5, checked: true });
    expect(saved.history[0].branch).toBe(0);
    let repeat = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: id });
    expect(repeat.started).toBe(false);
    expect((await get(llm, id)).state).toEqual(saved.state);
    expect(await mockRequests()).toHaveLength(0);
});

test('history explains start and finish events for one run', async ({ llm }, testInfo) => {
    await setScenarios([{ match: 'runtime-test', rounds: [{ delayMs: 10000, text: 'Finished once.' }] }]);
    let id = await save(llm, { mode: 'persistent', policy: { maxRuns: 1 } });
    await run(llm, id);
    await llm.locator('#llma-tasks-btn').click();
    let row = llm.locator('[data-schedule-id="' + id + '"]');
    await expect(row.locator('.llma-task-history > summary')).toContainText('running');
    await row.locator('.llma-task-history > summary').click();
    await expect(row.locator('.llma-task-history')).toContainText('A run can have several history entries.');
    await expect(row.locator('.llma-task-history')).toContainText('Started');
    await llm.screenshot({ path: testInfo.outputPath('history-started.png') });
    let finished = await done(llm, id);
    expect(finished.enabled).toBe(false);
    expect(finished.history.map((entry: any) => entry.status)).toEqual(['done', 'running']);
    await llm.locator('#llma-task-refresh').click();
    row = llm.locator('[data-schedule-id="' + id + '"]');
    await expect(row.locator('.llma-task-history > summary')).toContainText('Run limit reached');
    await row.locator('.llma-task-history > summary').click();
    await expect(row.locator('.llma-task-history')).toContainText('Started');
    await expect(row.locator('.llma-task-history')).toContainText('done');
    await expect(row.locator('.llma-task-history')).toContainText('Run limit reached');
    await llm.screenshot({ path: testInfo.outputPath('history-finished.png') });
});

test('a task completion event reaches only the task subscribed to that source', async ({ llm }) => {
    let parent = await save(llm, { branches: [{ actions: [{ kind: 'set', key: 'finished', value: true }] }] });
    let child = await save(llm, {
        triggers: [{ kind: 'event', event: 'task', sourceId: parent }],
        branches: [{ when: { field: 'event.kind', op: 'eq', value: 'task' }, actions: [{ kind: 'set', key: 'received', value: true }] }]
    });
    let unrelated = await save(llm, {
        triggers: [{ kind: 'event', event: 'task', sourceId: 'unrelated' }],
        branches: [{ actions: [{ kind: 'set', key: 'wrong', value: true }] }]
    });
    await run(llm, parent);
    expect((await done(llm, child)).state?.received).toBe(true);
    expect((await get(llm, parent)).runCount).toBe(1);
    expect((await get(llm, unrelated)).runCount).toBe(0);
});

test('a task approval blocks later actions until approved once in the Tasks panel', async ({ llm }) => {
    let id = await save(llm, { branches: [{ actions: [
        { kind: 'approval', text: 'Continue this task?' }, { kind: 'set', key: 'approved', value: true }
    ] }] });
    await run(llm, id);
    await expect.poll(async () => (await get(llm, id)).pendingAction?.id).toBeTruthy();
    let pending = await get(llm, id);
    expect(pending.state?.approved).toBeUndefined();
    await llm.locator('#llma-tasks-btn').click();
    let row = llm.locator('[data-schedule-id="' + id + '"]');
    await expect(row).toContainText('Continue this task?');
    await row.locator('.llma-task-approve').click();
    expect((await done(llm, id)).state?.approved).toBe(true);
    let replay = await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: id, approvalId: pending.pendingAction.id, approve: true });
    expect(replay.success).not.toBe(true);
});

test('a persistent task uses its dedicated chat again and retains earlier turns', async ({ llm }) => {
    await setScenarios([{ match: 'runtime-test', rounds: [{ text: 'PERSISTED-REPLY' }] }]);
    let id = await save(llm, { mode: 'persistent' });
    await run(llm, id);
    let first = await done(llm, id);
    expect(first.lastThreadId).toBeTruthy();
    await run(llm, id);
    let second = await done(llm, id, 2);
    expect(second.lastThreadId).toBe(first.lastThreadId);
    let chat = await thread(llm, second.lastThreadId);
    expect(chat.messages.filter((m: any) => m.content === 'PERSISTED-REPLY')).toHaveLength(2);
    expect((await mockRequests()).some(r => r.messages.some((m: any) => m.content === 'PERSISTED-REPLY'))).toBeTruthy();
});

test('an in-character run uses the selected conversation and adds only its reply', async ({ llm }) => {
    await setScenarios([
        { match: 'runtime-test', rounds: [{ text: 'The lantern flickers.' }] },
        { match: 'Walk into the inn', rounds: [{ text: 'The innkeeper smiles.' }] }
    ]);
    await send(llm, 'Walk into the inn');
    await expect(lastAssistant(llm)).toContainText('The innkeeper smiles.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let original = await thread(llm, threadId);
    let id = await save(llm, { mode: 'linked', threadId, inCharacter: true });
    await run(llm, id);
    await done(llm, id);
    let updated = await thread(llm, threadId);
    expect(updated.messages).toHaveLength(original.messages.length + 1);
    expect(updated.messages.at(-1)).toMatchObject({ role: 'assistant', content: 'The lantern flickers.', parentId: original.activeLeafId });
    expect((await mockRequests()).some(r => {
        let messages = JSON.stringify(r.messages);
        return messages.includes('runtime-test') && messages.includes('The innkeeper smiles.');
    })).toBeTruthy();
    // A user's draft arriving while another turn is in flight must win, including at the last write.
    await setScenarios([{ match: 'runtime-test', rounds: [{ delayMs: 2000, text: 'Obsolete response.' }] }]);
    await run(llm, id);
    await expect.poll(async () => (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('runtime-test')).length).toBe(2);
    let summary = await api(llm, 'LLMAssistantGetSchedules', { summaryOnly: true, typingThreadId: threadId });
    expect(summary.linkedThreadIds).toContain(threadId);
    await expect.poll(async () => (await get(llm, id)).history?.[0]?.status).toBe('cancelled');
    expect((await thread(llm, threadId)).activeLeafId).toBe(updated.activeLeafId);
});

test('an AI judgment chooses the correct branch, and malformed output never runs ELSE', async ({ llm }) => {
    await setScenarios([
        { match: 'LOOK-CLOSER', rounds: [{ text: 'true' }] },
        { match: 'UNCERTAIN', rounds: [{ text: 'maybe' }] }
    ]);
    for (let ai of ['LOOK-CLOSER', 'UNCERTAIN']) {
        let id = await save(llm, { mode: 'independent', branches: [
            { when: { ai }, actions: [{ kind: 'set', key: 'decision', value: 'yes' }] },
            { actions: [{ kind: 'set', key: 'decision', value: 'no' }] }
        ] });
        await run(llm, id);
        if (ai === 'LOOK-CLOSER') {
            expect((await done(llm, id)).state?.decision).toBe('yes');
        }
        else {
            await expect.poll(async () => (await get(llm, id)).history?.[0]?.status).toBe('failed');
            expect((await get(llm, id)).state?.decision).toBeUndefined();
        }
    }
});

test('a direct read-only tool action must be on the saved tool list', async ({ llm }) => {
    let task = { mode: 'independent', triggers: [{ kind: 'manual' }], branches: [{ actions: [
        { kind: 'tool', toolId: 'memory_read', args: {} }, { kind: 'set', key: 'afterRead', value: true }
    ] }] };
    let denied = await api(llm, 'LLMAssistantSaveSchedule', { schedule: { title: 'No tools', assistantId: 'default', task, toolIds: [] } });
    expect(denied.success).not.toBe(true);
    let id = await save(llm, task, { toolIds: ['memory_read'], approvalMode: 'plan' });
    await run(llm, id);
    expect((await done(llm, id)).state?.afterRead).toBe(true);
});

test('concurrent starts claim only one turn and Stop cancels it', async ({ llm }) => {
    await setScenarios([{ match: 'runtime-test', rounds: [{ delayMs: 15_000, text: 'Should never arrive' }] }]);
    let id = await save(llm, { mode: 'independent' });
    let start = () => api(llm, 'LLMAssistantRunSchedule', { scheduleId: id });
    let attempts = await Promise.all([start(), start()]);
    expect(attempts.filter(a => a.started)).toHaveLength(1);
    let threadId = attempts.find(a => a.started).threadId;
    await expect.poll(async () => (await thread(llm, threadId)).sessionStatus).toBe('running');
    let stopped = await api(llm, 'LLMAssistantStopGeneration', { threadId });
    expect(stopped.cancelled).toBe(true);
    await expect.poll(async () => (await thread(llm, threadId)).sessionStatus).toBe('idle');
    expect((await get(llm, id)).runCount).toBe(1);
    expect(JSON.stringify((await thread(llm, threadId)).messages)).not.toContain('Should never arrive');
});

test('pausing or deleting a queued task frees its persistent chat before any slot opens', async ({ llm }) => {
    await setScenarios([{ match: 'occupy-slot', rounds: [{ delayMs: 30_000, text: 'Busy' }] }]);
    let blockers: string[] = [];
    try {
        // Hold the three default background slots until the queued task has been removed twice.
        for (let i = 0; i < 3; i++) {
            let id = await save(llm, { mode: 'independent' }, { prompt: 'occupy-slot ' + i });
            let active = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: id });
            expect(active.status).toBe('running');
            blockers.push(active.threadId);
        }
        let scheduleId = await save(llm, { mode: 'persistent' });
        let first = await api(llm, 'LLMAssistantRunSchedule', { scheduleId });
        expect(first.status).toBe('queued');
        expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId, enabled: false })).success).toBe(true);
        await expect.poll(async () => (await get(llm, scheduleId)).history?.[0]?.status).toBe('cancelled');
        expect((await thread(llm, first.threadId)).sessionStatus).toBe('idle');

        expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId, enabled: true })).success).toBe(true);
        let second = await api(llm, 'LLMAssistantRunSchedule', { scheduleId });
        expect(second).toMatchObject({ status: 'queued', threadId: first.threadId });
        expect((await api(llm, 'LLMAssistantDeleteSchedule', { scheduleId })).success).toBe(true);
        await expect.poll(async () => (await thread(llm, first.threadId)).sessionStatus).toBe('idle');
        expect((await thread(llm, first.threadId)).messages).toHaveLength(0);
        for (let threadId of blockers) {
            expect((await thread(llm, threadId)).sessionStatus).toBe('running');
        }
    }
    finally {
        await Promise.all(blockers.map(threadId => api(llm, 'LLMAssistantStopGeneration', { threadId })));
    }
});

test('manual deferral cannot rearm a disabled timer and a paused approval cannot resume it', async ({ llm }) => {
    let timer = { kind: 'every', everyMinutes: 30 };
    let off = await save(llm, {
        triggers: [timer], branches: [{ actions: [{ kind: 'defer', minutes: 10 }] }]
    }, { enabled: false });
    await run(llm, off);
    await expect.poll(async () => (await get(llm, off)).history?.[0]?.status).toBe('skipped');
    expect((await get(llm, off)).enabled).toBe(false);
    expect((await get(llm, off)).deferUntil).toBeUndefined();
    let id = await save(llm, { triggers: [timer], branches: [{ actions: [
        { kind: 'approval', text: 'Wait here' }, { kind: 'defer', minutes: 10 }
    ] }] });
    await run(llm, id);
    await expect.poll(async () => (await get(llm, id)).pendingAction?.id).toBeTruthy();
    let approvalId = (await get(llm, id)).pendingAction.id;
    expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: id, enabled: false })).success).toBe(true);
    await expect.poll(async () => (await get(llm, id)).history?.[0]?.status).toBe('cancelled');
    expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: id, approvalId, approve: true })).success).not.toBe(true);
    expect((await get(llm, id)).enabled).toBe(false);
    expect((await get(llm, id)).deferUntil).toBeUndefined();
});

test('a timeout counts as a failure and stops future runs at the configured limit', async ({ llm }) => {
    await setScenarios([{ match: 'runtime-test', rounds: [{ delayMs: 15000, text: 'too late' }] }]);
    let id = await save(llm, { mode: 'independent', policy: { timeoutSeconds: 1, maxFailures: 1 } });
    await run(llm, id);
    await expect.poll(async () => (await get(llm, id)).history?.[0]?.status).toBe('failed');
    expect(await get(llm, id)).toMatchObject({ enabled: false, failures: 1 });
});

test('message events dispatch a rule without sending paused messages to the task after resume', async ({ llm }) => {
    let id = await save(llm, {
        triggers: [{ kind: 'event', event: 'message' }],
        branches: [{ when: { field: 'event.text', op: 'contains', value: 'ping' }, actions: [{ kind: 'increment', key: 'seen' }] }]
    });
    try {
        expect((await api(llm, 'LLMAssistantSaveSchedule', { paused: true })).success).toBe(true);
        await send(llm, 'ping while paused');
        await expect(lastAssistant(llm)).toContainText('ping while paused');
    }
    finally {
        await api(llm, 'LLMAssistantSaveSchedule', { paused: false });
    }
    await send(llm, 'ping while active');
    await expect(lastAssistant(llm)).toContainText('ping while active');
    expect((await done(llm, id)).state).toEqual({ seen: 1 });
});

test('switching assistants and New Chat both leave a completed run and its controls behind', async ({ llm }, testInfo) => {
    let assistant = { id: 'e2e-session-switch', name: 'Nell', enabledToolIds: [] };
    expect((await api(llm, 'LLMAssistantSaveAssistant', { assistant, scope: 'personal' })).success).toBe(true);
    try {
        await reopen(llm);
        await setScenarios([
            { match: 'runtime-test', rounds: [{ text: 'Finished the check.' }] },
            { match: 'new conversation', rounds: [{ text: 'Fresh start.' }] }
        ]);
        let id = await save(llm, { mode: 'independent' });
        await run(llm, id);
        let finished = await done(llm, id);
        let banner = llm.locator('#llma-session-banner');
        let openRun = async () => {
            await llm.locator('#llma-tasks-btn').click();
            let history = llm.locator('[data-schedule-id="' + id + '"] .llma-task-history');
            await history.locator('summary').click();
            await history.getByRole('button', { name: 'Open' }).first().click();
            await expect(banner).toContainText('Done');
            await expect(banner.getByRole('button', { name: 'Archive' })).toBeVisible();
            await expect(lastAssistant(llm)).toContainText('Finished the check.');
        };
        await openRun();
        let switchAssistant = llm.locator('#llma-panel-inner [data-action="switch"]');
        if (!await switchAssistant.isVisible()) {
            await llm.locator('#llma-asst-toggle').click();
        }
        await switchAssistant.click();
        await expect(banner).toHaveCount(0);
        await llm.locator('.llma-asst-card[data-assistant-id="e2e-session-switch"]').click();
        await expect(llm.locator('#llma-thread-title')).toContainText('Nell');
        await expect(banner).toHaveCount(0);
        await llm.screenshot({ path: testInfo.outputPath('fresh-assistant.png') });
        await send(llm, 'new conversation');
        await expect(lastAssistant(llm)).toContainText('Fresh start.');
        await expect(banner).toHaveCount(0);
        await openRun();
        await llm.locator('#llma-new-thread-btn').click();
        await expect(banner).toHaveCount(0);
        await openRun();
        expect((await thread(llm, finished.lastThreadId)).sessionStatus).toBe('done');
    }
    finally {
        await api(llm, 'LLMAssistantSetActiveAssistant', { assistantId: 'default' });
        await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: assistant.id, scope: 'personal' });
    }
});
