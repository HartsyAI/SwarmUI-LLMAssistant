import { test, expect, send, setScenarios, api, openTab } from './fixtures';

for (let compare of [false, true]) {
    test(`tool round limit stays visible ${compare ? 'in compare lanes' : 'on the reply'}`, async ({ llm }) => {
        await setScenarios([{ match: 'repeat tool forever', rounds: [{ toolCalls: [{ name: 'memory_read', arguments: {} }] }] }]);
        if (compare) {
            await llm.locator('#llma-compare-toggle').click();
            await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
        }
        await send(llm, 'repeat tool forever');
        let replies = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        let expected = compare ? 2 : 1;
        await expect(replies).toHaveCount(expected);
        await expect.poll(async () => (await replies.allTextContents()).filter(t => t.includes('Stopped at the tool round limit; the last tool call was not run')).length, { timeout: 60000 }).toBe(expected);
        let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
        let thread = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        let nodes = thread.messages.filter((m: any) => m.role === 'assistant' && m.meta?.reason === 'max_iterations');
        expect(nodes).toHaveLength(expected);
        expect(nodes.every((m: any) => m.toolCalls.some((c: any) => String(c.result?.error).includes('round limit')))).toBe(true);
        await llm.reload();
        await openTab(llm);
        await llm.locator(`.llma-thread-item[data-id="${threadId}"]`).click();
        replies = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        await expect.poll(async () => (await replies.allTextContents()).filter(t => t.includes('Stopped at the tool round limit; the last tool call was not run')).length).toBe(expected);
        await expect(replies.locator('.llma-typing')).toHaveCount(0);
    });
}
