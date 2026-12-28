import { test, confirmChatWorkspace, expect, api, send, setScenarios, enableCodeTools, resetCodeTools, reopen, setMode, openTab, mockRequests } from './fixtures';

test.afterEach(async ({ llm }) => { await resetCodeTools(llm); });

for (let compare of [false, true]) {
    test(`declined write remains visibly not run ${compare ? 'in compare' : 'in chat'}`, async ({ llm }, testInfo) => {
        confirmChatWorkspace(llm);
        await enableCodeTools(llm);
        await reopen(llm);
        await setMode(llm, 'ask');
        await setScenarios([{ match: 'declined write', rounds: [
            { toolCalls: [{ name: 'code_write', arguments: { path: 'denied-example.txt', content: 'not created' } }] },
            { text: 'I created the file.' }
        ] }]);
        if (compare) {
            await llm.locator('#llma-compare-toggle').click();
            await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
        }
        await send(llm, 'declined write');
        let expected = compare ? 2 : 1;
        for (let i = 0; i < expected; i++) {
            let deny = llm.locator('.llma-tool-approval button[data-decision="deny"]').first();
            await expect(deny).toBeVisible();
            await deny.click();
        }
        let replies = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        await expect(replies).toHaveCount(expected);
        await expect.poll(async () => (await replies.allTextContents()).filter(t => t.includes('A tool call was declined and was not run.') && t.includes('I created the file.')).length, { timeout: 30000 }).toBe(expected);
        await llm.screenshot({ path: testInfo.outputPath('denied-tool-notice.png') });
        let requests = (await mockRequests()).filter(r => (r.messages ?? []).some((m: any) => m.role === 'tool' && String(m.content).includes('The tool handler was not run and made no changes.')));
        expect(requests.length).toBeGreaterThanOrEqual(expected);
        let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
        await llm.reload();
        await openTab(llm);
        await llm.locator(`.llma-thread-item[data-id="${threadId}"]`).click();
        replies = compare ? llm.locator('.llma-compare-col') : llm.locator('.llma-msg-row.assistant').last();
        await expect.poll(async () => (await replies.allTextContents()).filter(t => t.includes('A tool call was declined and was not run.')).length).toBe(expected);
        let saved = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        let read = await api(llm, 'LLMAssistantExecuteTool', { threadId, expectedScope: saved.scopeToken, expectedWorkspace: saved.workspace || 'user:default', toolId: 'code_read', arguments: { path: 'denied-example.txt' } });
        expect(read.result.success).toBe(false);
        expect(read.result.error).toMatch(/not found|does not exist/i);
    });
}
