import { test, expect, api, send, lastAssistant, setScenarios, toolResults, enableCodeTools, reopen, setMode, resetCodeTools, turn } from './fixtures';

test.afterEach(async ({ llm }) => {
    await resetCodeTools(llm);
});

test('manual tool execution rejects invalid arguments instead of running with empty arguments', async ({ llm }) => {
    await enableCodeTools(llm);
    let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Argument parsing', mode: 'code' });
    expect(created.success).toBe(true);
    let scope = { threadId: created.thread.id, expectedWorkspace: 'user:default', expectedScope: created.thread.scopeToken };
    for (let args of ['{"path":".",}', '[]', [], 42]) {
        let result = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_map', ...scope, args });
        expect(result).toMatchObject({ success: false, error: 'Tool arguments must be one valid JSON object.' });
    }
    expect((await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_map', ...scope, args: {} })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_map', ...scope, args: null })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_map', ...scope })).success).toBe(true);
});

test('malformed tool arguments fail before approval and a valid write still asks', async ({ llm }, testInfo) => {
    await enableCodeTools(llm);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await setMode(llm, 'ask');
    let raw = '{"path":"bad.js","content":"x",}';
    await setScenarios([turn('check malformed', [
        { name: 'code_write', arguments: raw },
        { name: 'code_write', arguments: { path: 'good.js', content: 'ok' } },
    ], 'Finished.')]);
    await send(llm, 'check malformed');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval).toHaveCount(1);
    await expect(lastAssistant(llm)).toContainText('good.js');
    let results = await toolResults();
    expect(results[0].success).toBe(false);
    expect(results[0].error).toContain('not valid JSON');
    await expect(lastAssistant(llm)).toContainText('bad.js');
    await llm.screenshot({ path: testInfo.outputPath('malformed-before-approval.png') });
    await approval.locator('button[data-decision="deny"]').click();
    await expect(lastAssistant(llm)).toContainText('Finished.');
    expect((await toolResults())[1].denied).toBe(true);
});
