import { test, expect, api, reopen } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test('an unbound chat with a deleted project can explicitly detach without losing messages', async ({ llm }, testInfo) => {
    const suffix = Date.now().toString(36);
    const a = (await api(llm, 'LLMAssistantCreateWorkspace', { name: `unbound-${suffix}` })).id;
    const project = (await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Will disappear', members: [{ alias: 'main', workspaceId: a }] } })).project;
    const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', title: 'Unbound project chat', projectId: project.id, expectedProjectRevision: project.revision, workspaceId: a });
    expect(created.success, JSON.stringify(created)).toBe(true);
    const id = created.thread.id;
    const toChat = await api(llm, 'LLMAssistantSetThreadMode', { threadId: id, mode: 'chat', expectedMode: 'code', expectedWorkspace: a, expectedScope: created.thread.scopeToken });
    expect(toChat.success, JSON.stringify(toChat)).toBe(true);
    expect((await api(llm, 'LLMAssistantChangeProject', { command: { action: 'delete', projectId: project.id, expectedRevision: project.revision } })).success).toBe(true);
    const toCode = await api(llm, 'LLMAssistantSetThreadMode', { threadId: id, mode: 'code', expectedMode: 'chat', expectedWorkspace: a });
    expect(toCode.success, JSON.stringify(toCode)).toBe(true);
    const before = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    expect(before.scopeToken).toBeFalsy();
    expect(before.scopeCandidate).toBeFalsy();
    expect(before.detachSourceCandidate).toBeTruthy();
    const forged = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId: id, workspaceId: 'user:default', expectedWorkspace: a, expectedScope: '', detachProject: true, expectedUnboundSource: 'wrong' });
    expect(forged.success).toBe(false);
    const rootId = `unbound-target-${suffix}`, root = `root:${rootId}`;
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'unbound-target-a-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'unbound-target-b-'));
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: first, label: 'Target' })).success).toBe(true);
        const preview = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId: id, workspaceId: root, expectedWorkspace: a, expectedScope: '', detachProject: true, expectedUnboundSource: before.detachSourceCandidate });
        expect(preview.success, JSON.stringify(preview)).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: second, label: 'Retargeted' })).success).toBe(true);
        const stale = await api(llm, 'LLMAssistantDetachThreadProject', { threadId: id, expectedProjectId: project.id, workspaceId: root, expectedWorkspace: a, expectedScope: '', expectedTargetScope: preview.scopeCandidate, expectedUnboundSource: before.detachSourceCandidate });
        expect(stale.success).toBe(false);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.projectId).toBe(project.id);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await expect(llm.locator('.llma-detach-project')).toBeVisible();
    await llm.locator('.llma-detach-project').click();
    const dialog = llm.locator('.llma-detach-project-dialog');
    await dialog.locator('[name=workspace]').selectOption('user:default');
    let confirmation = '';
    llm.once('dialog', async modal => { confirmation = modal.message(); await modal.accept(); });
    await dialog.getByRole('button', { name: 'Review and detach' }).click();
    await expect.poll(() => confirmation).toContain('user:default');
    await expect(dialog).toHaveCount(0);
    const after = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    expect(after.projectId).toBeFalsy();
    expect(after.scopeToken).toBeTruthy();
    expect(after.workspace).toBe('user:default');
    expect(after.messages).toEqual(before.messages);
    await llm.screenshot({ path: testInfo.outputPath('unbound-project-detached.png') });
});
