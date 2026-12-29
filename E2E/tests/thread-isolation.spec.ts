import { test, expect, api, mockRequests, setScenarios, switchOffBuiltInTools, restoreTools } from './fixtures';

let toolsWereOn: any[] = [];
test.afterEach(async ({ llm }) => {
    await api(llm, 'LLMAssistantResetSettings', { scope: 'shared' });
    await api(llm, 'LLMAssistantResetSettings');
    await restoreTools(llm, toolsWereOn);
});

// Synthetic sentinels only: the mock captures exactly what each thread sent to the model.
test('separate chat histories and working memories stay in their own model requests', async ({ llm }) => {
    toolsWereOn = await switchOffBuiltInTools(llm);
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    await llm.locator('#llma-context-defaults > summary').click();
    await llm.locator('#llma-s-context-window').fill('16000');
    await llm.locator('#llma-settings-save').click();
    let tag = Date.now().toString();
    let secretA = `synthetic-history-a-${tag}`;
    let secretB = `synthetic-history-b-${tag}`;
    let memoryA = `synthetic-memory-a-${tag}`;
    let memoryB = `synthetic-memory-b-${tag}`;
    let continueA = `continue-a-${tag}`;
    let continueB = `continue-b-${tag}`;
    await setScenarios([{ regex: 'synthetic-history-|continue-', rounds: [{ text: 'synthetic reply' }] }]);
    let firstA = await api(llm, 'LLMAssistantRunTurn', { message: secretA });
    let firstB = await api(llm, 'LLMAssistantRunTurn', { message: secretB });
    expect(firstA.success).toBe(true);
    expect(firstB.success).toBe(true);
    expect(firstA.threadId).not.toBe(firstB.threadId);
    expect((await api(llm, 'LLMAssistantSetWorkingMemory', { threadId: firstA.threadId, workingMemory: { goal: memoryA } })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantSetWorkingMemory', { threadId: firstB.threadId, workingMemory: { goal: memoryB } })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantRunTurn', { threadId: firstB.threadId, message: continueB })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantRunTurn', { threadId: firstA.threadId, message: continueA })).success).toBe(true);
    let requests = await mockRequests();
    for (let [current, ownHistory, ownMemory, otherHistory, otherMemory] of [
        [continueA, secretA, memoryA, secretB, memoryB],
        [continueB, secretB, memoryB, secretA, memoryA],
    ]) {
        let request = requests.find(r => (r.messages ?? []).some((m: any) => m.role === 'user' && String(m.content ?? '').includes(current)));
        expect(request).toBeTruthy();
        let sent = JSON.stringify(request.messages);
        expect(sent).toContain(ownHistory);
        expect(sent).toContain(ownMemory);
        expect(sent).not.toContain(otherHistory);
        expect(sent).not.toContain(otherMemory);
    }
});
