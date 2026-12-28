import { test as base, expect, api, clearSchedules, lastAssistant, reopen, send, setMode, setScenarios, toolResults, turn } from './fixtures';
import type { Page } from '@playwright/test';

const ids = ['task_create', 'task_update', 'task_list', 'task_get', 'task_pause', 'task_resume', 'task_run', 'task_cancel', 'task_state', 'task_history'];
const test = base.extend<{ llm: Page }>({
    llm: async ({ llm }, use) => {
        const definitions = (await api(llm, 'LLMAssistantGetTools')).tools.filter((t: any) => ids.includes(t.id));
        expect(definitions).toHaveLength(ids.length);
        for (let tool of definitions) {
            expect(tool.enabled).toBe(false);
            expect((await api(llm, 'LLMAssistantSaveTool', { tool: { ...tool, enabled: true }, scope: 'shared' })).success).toBe(true);
        }
        const current = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
        expect((await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...current, enabledToolIds: ids }, scope: 'personal' })).success).toBe(true);
        try {
            await reopen(llm);
            await use(llm);
        }
        finally {
            await api(llm, 'LLMAssistantSaveSchedule', { autoActivate: false });
            await clearSchedules(llm);
            await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: 'default', scope: 'personal' });
            for (let tool of definitions) {
                await api(llm, 'LLMAssistantSaveTool', { tool, scope: 'shared' });
            }
        }
    }
});

const request = 'Check every 30 minutes for delivery updates.';
const check = { name: 'task_create', arguments: { title: 'Delivery updates', prompt: 'Check my delivery status', everyMinutes: 30, activate: true, tools: ['task_create', 'session_start'] } };

/** Saved records, so the mock assistant's text alone cannot make a test pass. */
async function records(page: Page) {
    return (await api(page, 'LLMAssistantGetSchedules')).schedules;
}

test('chat confirms a recurring task, then its receipt opens the saved editor', async ({ llm }) => {
    await setScenarios([turn(request, [check], 'The check is scheduled.')]);
    await send(llm, request);
    await expect(llm.locator('.llma-tool-approval')).toBeVisible();
    expect(await records(llm)).toHaveLength(0);
    await llm.locator('.llma-tool-approval button[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('The check is scheduled.');
    expect((await toolResults())[0]).toMatchObject({
        success: true, enabled: true, when: 'every 30 minutes', mode: 'independent',
        delivery: expect.stringContaining('separate chat for each run')
    });
    let [stored] = await records(llm);
    expect(stored).toMatchObject({ title: 'Delivery updates', enabled: true, source: 'assistant', assistantId: 'default', model: 'mock-model', approvalMode: 'ask', toolIds: [] });
    expect(stored.task).toMatchObject({ threadId: stored.createdBy, mode: 'independent' });
    expect(stored.nextRunAt).toBeTruthy();
    let card = llm.locator('.llma-task-card');
    await expect(card).toContainText('Delivery updates');
    await card.getByRole('button', { name: 'Open' }).click();
    await expect(llm.locator('#llma-sched-title')).toHaveValue('Delivery updates');
    await expect(llm.locator('#llma-sched-enabled')).toBeChecked();
    // A switch changes only the enabled state, not the chat's control of the task.
    for (let enabled of [false, true]) {
        expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: stored.id, enabled })).success).toBe(true);
        let [current] = await records(llm);
        expect(current.enabled).toBe(enabled);
        expect(current.managedByUser).not.toBe(true);
    }
});

test('opted-in Auto starts directly but requests confirmation after earlier tool results', async ({ llm }) => {
    expect((await api(llm, 'LLMAssistantSaveSchedule', { autoActivate: true })).success).toBe(true);
    const linked = { ...check, arguments: { ...check.arguments, task: { mode: 'linked' } } };
    await setScenarios([turn(request, [linked], 'Started.'), turn('More updates', [check], 'No changes.')]);
    await setMode(llm, 'auto');
    await send(llm, request + ' Reply in this chat.');
    await expect(lastAssistant(llm)).toContainText('Started.');
    expect((await toolResults())[0]).toMatchObject({ mode: 'linked', delivery: expect.stringContaining('final reply to this chat') });
    expect(await records(llm)).toMatchObject([{ enabled: true, task: { mode: 'linked' } }]);
    await send(llm, 'More updates');
    await llm.locator('.llma-tool-approval button[data-decision="deny"]').click();
    await expect(lastAssistant(llm)).toContainText('No changes.');
    expect(await records(llm)).toHaveLength(1);
});

test('authenticated external signals honor source filters, cannot spoof internal events and respect pause', async ({ llm }) => {
    const schedule = {
        title: 'New delivery', enabled: true,
        task: {
            mode: 'silent', triggers: [{ kind: 'event', event: 'external', sourceId: 'delivery' }],
            branches: [{ when: { field: 'event.kind', op: 'eq', value: 'external' }, actions: [{ kind: 'increment', key: 'received' }] }]
        }
    };
    const saved = await api(llm, 'LLMAssistantSaveSchedule', { schedule });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    const signal = (sourceId: string) => api(llm, 'LLMAssistantRunSchedule', {
        scheduleId: saved.id,
        event: { kind: 'manual', sourceId, path: [saved.id], count: 1, text: 'Update' }
    });
    expect((await signal('wrong')).started).toBe(false);
    expect((await signal('delivery')).started).toBe(true);
    await expect.poll(async () => (await records(llm))[0].state?.received).toBe(1);
    await expect.poll(async () => (await records(llm))[0].history?.[0]?.status).toBe('done');
    expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: saved.id, enabled: false })).success).toBe(true);
    expect((await signal('delivery')).started).toBe(false);
    expect((await records(llm))[0].runCount).toBe(1);
});

test('Plan refuses activation even with the personal switch on', async ({ llm }) => {
    expect((await api(llm, 'LLMAssistantSaveSchedule', { autoActivate: true })).success).toBe(true);
    await setScenarios([turn(request, [check], 'Only a plan.')]);
    await setMode(llm, 'plan');
    await send(llm, request);
    await expect(lastAssistant(llm)).toContainText('Only a plan.');
    expect((await toolResults())[0]).toMatchObject({ success: false, denied: true });
    expect(await records(llm)).toHaveLength(0);
});

test('task operations are scoped to the creating chat and stop after takeover in the editor', async ({ llm }) => {
    let chat = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default' })).thread.id;
    let other = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default' })).thread.id;
    let run = async (toolId: string, args: Record<string, unknown>, threadId = chat) =>
        (await api(llm, 'LLMAssistantExecuteTool', { toolId, threadId, arguments: args })).result;
    const task = {
        mode: 'silent', triggers: [{ kind: 'manual' }],
        branches: [{ actions: [{ kind: 'increment', key: 'visits' }] }]
    };
    let made = await run('task_create', { title: 'Count visits', task });
    expect(made).toMatchObject({ success: true, enabled: false, mode: 'silent', delivery: expect.stringContaining('No assistant replies') });
    let id = made.id;
    expect((await run('task_list', {}, other)).tasks).toEqual([]);
    for (let tool of ids.filter(t => !['task_list', 'task_create'].includes(t))) {
        expect((await run(tool, { id }, other)).success).toBe(false);
    }
    expect((await run('task_get', { id })).task.mode).toBe('silent');
    expect(await run('task_resume', { id })).toMatchObject({ enabled: true, mode: 'silent', delivery: made.delivery });
    expect((await run('task_update', { id, title: 'Renamed' })).title).toBe('Renamed');
    expect((await run('task_state', { id, key: 'visits', value: 7 })).state.visits).toBe(7);
    expect((await run('task_run', { id })).success).toBe(true);
    await expect.poll(async () => (await run('task_state', { id })).state.visits).toBe(8);
    await expect.poll(async () => (await run('task_history', { id })).history.length).toBeGreaterThan(0);
    expect((await run('task_pause', { id })).enabled).toBe(false);
    const edited = await run('task_update', { id, prompt: 'Continue the scene', task: { mode: 'persistent' } });
    expect(edited).toMatchObject({ enabled: false, mode: 'persistent', delivery: expect.stringContaining('dedicated chat') });
    expect((await run('task_get', { id })).delivery).toBe(edited.delivery);
    let [record] = await records(llm);
    expect((await api(llm, 'LLMAssistantSaveSchedule', { schedule: { ...record, title: 'Owned by user' } })).success).toBe(true);
    expect((await run('task_cancel', { id })).success).toBe(false);
    expect((await run('task_list', {})).tasks).toEqual([]);
    expect(await records(llm)).toHaveLength(1);
});
