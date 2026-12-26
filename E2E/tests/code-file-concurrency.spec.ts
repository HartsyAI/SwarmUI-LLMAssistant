import { test, expect, api, reopen, openTab, send, lastAssistant, setScenarios, setMode, enableCodeToolsGlobally, resetCodeTools, mockRequests } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
test('a second chat is told the workspace is busy and can retry after the first finishes', async ({ llm }, testInfo) => {
    test.setTimeout(180_000);
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-chat-race-'));
    const rootId = 'race-' + Date.now().toString(36), workspace = 'root:' + rootId;
    const other = await llm.context().newPage();
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: root, label: 'Concurrent test' })).success).toBe(true);
        const ids: string[] = [];
        for (const title of ['First chat', 'Second chat']) {
            const r = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', workspaceId: workspace, title });
            expect(r.success).toBe(true); ids.push(r.thread.id);
            expect((await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId: r.thread.id, expectedWorkspace: workspace, expectedCandidateScope: r.thread.scopeCandidate })).success).toBe(true);
        }
        await enableCodeToolsGlobally(llm); await reopen(llm);
        await other.goto('/Text2Image'); await openTab(other);
        await expect(other.locator('#llma-model-select option[value="mock-model"]')).toHaveCount(1, { timeout: 30_000 });
        for (const [page, id] of [[llm, ids[0]], [other, ids[1]]] as const) {
            await page.locator('label[for="llma-mode-code"]').click();
            await page.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
            await setMode(page, 'ask');
        }
        await setScenarios(['first', 'second'].map(name => ({ match: `race ${name}`, rounds: [
            { toolCalls: [{ name: 'code_write', arguments: { path: 'same.txt', content: name } }] }, { text: `Completed ${name}.` }
        ] })));
        await send(llm, 'race first');
        await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
        await llm.screenshot({ path: testInfo.outputPath('first-chat-approval.png') });
        await send(other, 'race second');
        await expect(other.locator('body')).toContainText('Another chat or task is using this workspace');
        await expect(other.locator('.llma-tool-approval')).toHaveCount(0);
        await expect(other.locator('#llma-input')).toHaveValue('race second');
        await expect(other.getByRole('status').filter({ hasText: 'Workspace in use by' })).toContainText('First chat');
        await other.screenshot({ path: testInfo.outputPath('second-chat-workspace-busy.png') });
        await llm.locator('.llma-tool-approval').last().locator('[data-decision="allow"]').click();
        await expect(lastAssistant(llm)).toContainText('Completed first.');
        await other.locator('#llma-workspace-retry').getByRole('button', { name: 'Retry send' }).click();
        await expect(other.locator('.llma-tool-approval').last()).toBeVisible();
        await other.locator('.llma-tool-approval').last().locator('[data-decision="allow"]').click();
        await expect(lastAssistant(other)).toContainText('Completed second.');
        const results = (await mockRequests()).flatMap((r: any) => (r.messages ?? []).filter((m: any) => m.role === 'tool').map((m: any) => JSON.parse(m.content))).filter((r: any) => r.path === 'same.txt' || /already exists/i.test(r.error || ''));
        expect(results.filter((r: any) => r.success)).toHaveLength(1);
        expect(results.filter((r: any) => r.success === false)).toHaveLength(1);
        expect(['first', 'second']).toContain(fs.readFileSync(path.join(root, 'same.txt'), 'utf8'));
    } finally {
        if (await llm.locator('#llma-stop-btn').isVisible()) await llm.locator('#llma-stop-btn').click();
        await other.close();
        await expect.poll(async () => (await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId })).success, { timeout: 30_000 }).toBe(true);
        await resetCodeTools(llm);
        fs.rmSync(root, { recursive: true, force: true });
    }
});
