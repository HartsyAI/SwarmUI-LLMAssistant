import { test, expect, api, reopen } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test('a non-project chat can explicitly review and rebind a recreated shared root', async ({ llm }, testInfo) => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-repair-root-'));
    const rootId = `repair-${Date.now().toString(36)}`, workspace = `root:${rootId}`;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: folder, label: 'Repair root' })).success).toBe(true);
        const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', workspaceId: workspace, title: 'Repair root chat' });
        expect(created.success, JSON.stringify(created)).toBe(true);
        const id = created.thread.id;
        const bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId: id, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        const oldScope = bound.thread.scopeToken;
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
        expect((await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: folder, label: 'Replacement' })).success).toBe(true);
        const preview = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId: id, workspaceId: workspace, expectedWorkspace: workspace, expectedScope: oldScope });
        expect(preview.success, JSON.stringify(preview)).toBe(true);
        expect((await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: folder, label: 'Replacement again' })).success).toBe(true);
        const refused = await api(llm, 'LLMAssistantSetThreadWorkspace', { threadId: id, workspaceId: workspace, expectedWorkspace: workspace, expectedScope: oldScope, expectedTargetScope: preview.scopeCandidate });
        expect(refused.success).toBe(false);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.scopeToken).toBe(oldScope);
        let shown = '';
        llm.once('dialog', async dialog => { shown = dialog.message(); await dialog.accept(); });
        await llm.locator('.llma-review-workspace').click();
        await expect.poll(() => shown).toContain(path.basename(folder));
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.scopeToken).not.toBe(oldScope);
        const scope = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.scopeToken;
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId: id, expectedWorkspace: workspace, expectedScope: scope })).success).toBe(true);
        await llm.screenshot({ path: testInfo.outputPath('repaired-workspace.png') });
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId });
        fs.rmSync(folder, { recursive: true, force: true });
    }
});
