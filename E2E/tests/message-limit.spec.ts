import { test, expect, send, lastAssistant, setScenarios, mockRequests, api, openTab } from './fixtures';

for (let compare of [false, true]) {
    test(`message limit omissions remain visible ${compare ? 'on both compare lanes' : 'on the reply'}`, async ({ llm }, testInfo) => {
        await setScenarios([
            { match: 'first memory', rounds: [{ text: 'First reply.' }] },
            { match: 'new question', rounds: [{ text: 'Second reply.' }] },
        ]);
        await send(llm, 'first memory');
        await expect(lastAssistant(llm)).toContainText('First reply.');
        let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
        await llm.locator('#llma-params-btn').click();
        await llm.locator('#llma-quick-more > summary').click();
        await llm.locator('#llma-p-context').fill('2');
        await llm.locator('#llma-params-apply').click();
        if (compare) {
            await llm.locator('#llma-compare-toggle').click();
            await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
        }
        await send(llm, 'new question');
        let replies = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        await expect(replies).toHaveCount(compare ? 2 : 1);
        await expect.poll(async () => (await replies.allTextContents()).filter(t => t.includes('omitted by message limit')).length).toBe(compare ? 2 : 1);
        await llm.screenshot({ path: testInfo.outputPath('message-limit-notice.png') });
        let requests = (await mockRequests()).filter(r => r.stream === true && r.messages?.some((m: any) => m.role === 'user' && String(m.content).includes('new question')));
        expect(requests).toHaveLength(compare ? 2 : 1);
        expect(requests.every(r => !JSON.stringify(r.messages).includes('first memory'))).toBe(true);
        let saved = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        let nodes = saved.messages.filter((m: any) => m.role === 'assistant' && m.content === 'Second reply.');
        expect(nodes).toHaveLength(compare ? 2 : 1);
        expect(nodes.every((m: any) => m.meta.messageLimitOmitted === 1)).toBe(true);
        await llm.locator('#llma-ctx-open').click();
        await expect(llm.locator('#llma-context-body')).toContainText('omitted by the message limit');
        await llm.locator('.llma-context-overlay .llma-modal-close').click();
        await llm.reload();
        await openTab(llm);
        await llm.locator(`.llma-thread-item[data-id="${threadId}"]`).click();
        let persisted = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        await expect.poll(async () => (await persisted.allTextContents()).filter(t => t.includes('omitted by message limit')).length).toBe(compare ? 2 : 1);
    });
}

test('headless turns report and persist message-limit omissions', async ({ llm }) => {
    await setScenarios([{ match: 'headless first', rounds: [{ text: 'First.' }] }, { match: 'headless second', rounds: [{ text: 'Second.' }] }]);
    let first = await api(llm, 'LLMAssistantRunTurn', { message: 'headless first', model: 'mock-model' });
    expect(first.success, JSON.stringify(first)).toBe(true);
    let second = await api(llm, 'LLMAssistantRunTurn', { threadId: first.threadId, message: 'headless second', model: 'mock-model', maxContextMessages: 1 });
    expect(second.success, JSON.stringify(second)).toBe(true);
    expect(second.notices).toContainEqual({ contextMessageLimit: 2 });
    let saved = (await api(llm, 'LLMAssistantGetThread', { threadId: first.threadId })).thread;
    expect(saved.messages.at(-1).meta.messageLimitOmitted).toBe(2);
});

test('linked task replies retain message-limit omissions', async ({ llm }) => {
    try {
        expect((await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ parameters: { maxContextMessages: 1 } }) })).success).toBe(true);
        await setScenarios([{ match: 'roleplay start', rounds: [{ text: 'The innkeeper smiles.' }] }, { match: 'task prompt', rounds: [{ text: 'The lantern flickers.' }] }]);
        await send(llm, 'roleplay start');
        await expect(lastAssistant(llm)).toContainText('The innkeeper smiles.');
        let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
        let saved = await api(llm, 'LLMAssistantSaveSchedule', { schedule: {
            title: 'Linked notice', prompt: 'task prompt', assistantId: 'default', model: 'mock-model', enabled: true, toolIds: [],
            task: { mode: 'linked', threadId, inCharacter: true, triggers: [{ kind: 'manual' }] }
        } });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
        expect((await api(llm, 'LLMAssistantRunSchedule', { scheduleId: saved.id })).started).toBe(true);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.messages.some((m: any) => m.kind === 'task_reply'), { timeout: 30000 }).toBe(true);
        let reply = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.messages.find((m: any) => m.kind === 'task_reply');
        expect(reply.meta.messageLimitOmitted).toBeGreaterThan(0);
    }
    finally {
        await api(llm, 'LLMAssistantResetSettings');
    }
});
