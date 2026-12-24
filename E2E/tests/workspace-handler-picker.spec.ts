import { test, expect, api, reopen } from './fixtures';

test('manual extension workspace handler uses server scope classification', async ({ llm }) => {
    const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Extension handler', mode: 'chat' });
    expect(created.success).toBe(true);
    const id = created.thread.id;
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    let executed: any = null, previews = 0;
    await llm.route('**/API/LLMAssistantPreviewChatCodeScope', route => {
        previews++;
        return route.fulfill({ json: { success: true, hasCodeTools: true, needsConfirmation: true, scopeCandidate: 'scope-1',
            folders: [{ workspaceId: 'user:default', path: 'C:/example-confirmed-folder' }] } });
    });
    await llm.route('**/API/LLMAssistantBindChatCodeScope', route => route.fulfill({ json: { success: true, scopeToken: 'scope-1' } }));
    await llm.route('**/API/LLMAssistantInspectLegacyJournal', route => route.fulfill({ json: { success: true, available: false } }));
    await llm.route('**/API/LLMAssistantExecuteTool', async route => {
        executed = route.request().postDataJSON();
        await route.fulfill({ json: { success: true, result: { success: true } } });
    });
    try {
        let confirmation = '';
        llm.once('dialog', dialog => { confirmation = dialog.message(); return dialog.accept(); });
        await llm.evaluate(async () => {
            await (0, eval)('llmaRunToolDirect')({ id: 'ext_alias', handlerId: 'external_workspace_handler', workspaceScopeRequired: true, name: 'Extension workspace' }, {});
        });
        expect(previews).toBe(1);
        expect(confirmation).toContain('C:/example-confirmed-folder');
        expect(executed.expectedScope).toBe('scope-1');
        expect(executed.expectedWorkspace).toBe('user:default');
        expect(await llm.evaluate(() => (0, eval)('llmaToolNeedsWorkspaceScope')({ handlerId: 'code_todo', workspaceScopeRequired: false }))).toBe(false);
    } finally {
        await llm.unroute('**/API/LLMAssistantPreviewChatCodeScope');
        await llm.unroute('**/API/LLMAssistantBindChatCodeScope');
        await llm.unroute('**/API/LLMAssistantInspectLegacyJournal');
        await llm.unroute('**/API/LLMAssistantExecuteTool');
    }
});


test('failed workspace aliases never offer standalone retry', async ({ llm }) => {
    const result = await llm.evaluate(() => {
        const state = (0, eval)('LLMAState');
        const previous = state.tools;
        state.tools = [
            { id: 'workspace_alias', handlerId: 'external_workspace_handler', workspaceScopeRequired: true },
            { id: 'safe_tool', handlerId: 'safe_handler', workspaceScopeRequired: false },
        ];
        try {
            return ['workspace_alias', 'unknown_tool', 'safe_tool'].map((name, index) => {
                const bubble = document.createElement('div');
                document.body.appendChild(bubble);
                (window as any).llmaRenderToolCall(bubble, { id: `retry-${index}`, name, arguments: {} });
                (window as any).llmaRenderToolResult(bubble, { id: `retry-${index}`, name, result: { success: false, error: 'failed' } });
                const retry = !!bubble.querySelector('.llma-tool-retry-btn');
                bubble.remove();
                return retry;
            });
        } finally { state.tools = previous; }
    });
    expect(result).toEqual([false, false, true]);
});
