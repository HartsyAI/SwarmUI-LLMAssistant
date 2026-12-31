import { test, expect, api, reopen, enableSessionTools, resetSessionTools } from './fixtures';

test('a project chat with sessions cannot silently change its workspace', async ({ llm }, testInfo) => {
    await enableSessionTools(llm);
    try {
        const suffix = Date.now().toString(36);
        const first = (await api(llm, 'LLMAssistantCreateWorkspace', { name: `scope-a-${suffix}` })).id;
        const second = (await api(llm, 'LLMAssistantCreateWorkspace', { name: `scope-b-${suffix}` })).id;
        const projectResult = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Dependent project', members: [
            { alias: 'a', workspaceId: first }, { alias: 'b', workspaceId: second }
        ] } });
        expect(projectResult.success, JSON.stringify(projectResult)).toBe(true);
        const project = projectResult.project;
        const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', title: 'Project parent', projectId: project.id, expectedProjectRevision: project.revision, workspaceId: first });
        expect(created.success, JSON.stringify(created)).toBe(true);
        const parent = created.thread;
        const started = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'session_start', threadId: parent.id, expectedWorkspace: first,
            expectedScope: parent.scopeToken, arguments: { isolation: 'shared', title: 'Dependent session', prompt: 'work in the original folder', model: 'mock-model' } });
        expect(started.success && started.result.success, JSON.stringify(started)).toBe(true);
        const childId = started.result.id;
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: childId })).thread?.sessionStatus).toBe('done');
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator(`.llma-thread-item[data-id="${parent.id}"] .llma-thread-name`).click();
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect(llm.locator('.llma-toast.error')).toContainText('sessions');
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
        const current = (await api(llm, 'LLMAssistantGetThread', { threadId: parent.id })).thread;
        const child = (await api(llm, 'LLMAssistantGetThread', { threadId: childId })).thread;
        expect(current.workspace).toBe(first);
        expect(child.workspace).toBe(first);
        expect(child.projectId).toBe(project.id);
        await llm.screenshot({ path: testInfo.outputPath('dependent-scope-guard.png') });
        const standalone = (await api(llm, 'LLMAssistantCreateThread', { mode: 'code', title: 'Standalone', workspaceId: first })).thread;
        const standaloneStarted = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'session_start', threadId: standalone.id, expectedWorkspace: first,
            expectedScope: standalone.scopeToken, arguments: { title: 'Standalone session', prompt: 'work here', model: 'mock-model' } });
        expect(standaloneStarted.success && standaloneStarted.result.success, JSON.stringify(standaloneStarted)).toBe(true);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: standaloneStarted.result.id })).thread?.sessionStatus).toBe('done');
        const rejected = await api(llm, 'LLMAssistantSetThreadWorkspace', { threadId: standalone.id, workspaceId: second,
            expectedWorkspace: first, expectedScope: standalone.scopeToken });
        expect(rejected.success).toBe(false);
        expect(rejected.error).toContain('sessions');
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: standalone.id })).thread.workspace).toBe(first);
    }
    finally { await resetSessionTools(llm); }
});
