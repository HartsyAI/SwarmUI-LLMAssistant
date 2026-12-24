import { test, expect, api, reopen, send, lastAssistant, setScenarios } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test('a chat can detach from a deleted project after reviewing an authorized workspace', async ({ llm }, testInfo) => {
    const suffix = Date.now().toString(36);
    const made = await api(llm, 'LLMAssistantCreateWorkspace', { name: `detach-${suffix}` });
    expect(made.success).toBe(true);
    const project = (await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Temporary project', members: [{ alias: 'main', workspaceId: made.id }] } })).project;
    const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', title: 'Keep this chat', projectId: project.id, expectedProjectRevision: project.revision, workspaceId: made.id });
    expect(created.success, JSON.stringify(created)).toBe(true);
    const id = created.thread.id, oldScope = created.thread.scopeToken;
    const output = path.resolve(process.cwd(), '.run', 'output');
    const candidates = [output, ...fs.readdirSync(output, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => path.join(output, e.name))];
    const userOutput = candidates.find(dir => fs.existsSync(path.join(dir, 'llm_assistant', 'workspaces', `detach-${suffix}`)));
    expect(userOutput).toBeTruthy();
    const originalFile = path.join(userOutput!, 'llm_assistant', 'workspaces', `detach-${suffix}`, 'keep.txt');
    fs.writeFileSync(originalFile, 'preserve project files');
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await setScenarios([{ match: 'keep conversation', rounds: [{ text: 'Saved reply.' }] }]);
    await send(llm, 'keep conversation');
    await expect(lastAssistant(llm)).toContainText('Saved reply.');
    await expect.poll(async () => (await api(llm, 'LLMAssistantChangeProject', { command: { action: 'delete', projectId: project.id, expectedRevision: project.revision } })).success).toBe(true);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await expect(llm.locator('.llma-detach-project')).toBeVisible();
    await llm.locator('.llma-detach-project').click();
    const dialog = llm.locator('.llma-detach-project-dialog');
    await expect(dialog).toContainText('conversation and files stay');
    await dialog.locator('[name=workspace]').selectOption('user:default');
    let confirmation = '';
    llm.once('dialog', async modal => { confirmation = modal.message(); await modal.accept(); });
    await dialog.getByRole('button', { name: 'Review and detach' }).click();
    await expect.poll(() => confirmation).toContain('user:default');
    await expect(dialog).toHaveCount(0);
    const saved = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    expect(saved.projectId).toBeFalsy();
    expect(saved.workspace).toBe('user:default');
    expect(saved.scopeToken).not.toBe(oldScope);
    expect(JSON.stringify(saved.messages)).toContain('keep conversation');
    expect(JSON.stringify(saved.messages)).toContain('Saved reply.');
    expect(fs.readFileSync(originalFile, 'utf8')).toBe('preserve project files');
    await llm.screenshot({ path: testInfo.outputPath('detached-project.png') });
});

test('a project chat with a removed member can detach only to a reviewed unchanged target', async ({ llm }) => {
    const suffix = Date.now().toString(36), rootId = `detach-root-${suffix}`, workspace = `root:${rootId}`;
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'detach-target-a-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'detach-target-b-'));
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: first, label: 'Target root' })).success).toBe(true);
        const a = (await api(llm, 'LLMAssistantCreateWorkspace', { name: `detach-a-${suffix}` })).id;
        const b = (await api(llm, 'LLMAssistantCreateWorkspace', { name: `detach-b-${suffix}` })).id;
        const project = (await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Changed project', members: [{ alias: 'a', workspaceId: a }, { alias: 'b', workspaceId: b }] } })).project;
        const chat = (await api(llm, 'LLMAssistantCreateThread', { mode: 'code', projectId: project.id, expectedProjectRevision: project.revision, workspaceId: a })).thread;
        const id = chat.id, oldScope = chat.scopeToken;
        expect((await api(llm, 'LLMAssistantChangeProject', { command: { action: 'update', projectId: project.id, expectedRevision: project.revision, name: project.name, members: [{ alias: 'b', workspaceId: b }] } })).success).toBe(true);
        const preview = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId: id, workspaceId: workspace, expectedWorkspace: a, expectedScope: oldScope, detachProject: true });
        expect(preview.success, JSON.stringify(preview)).toBe(true);
        expect(preview.requiresConfirmation).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: second, label: 'Target changed' })).success).toBe(true);
        const stale = await api(llm, 'LLMAssistantDetachThreadProject', { threadId: id, expectedProjectId: project.id, workspaceId: workspace, expectedWorkspace: a, expectedScope: oldScope, expectedTargetScope: preview.scopeCandidate });
        expect(stale.success).toBe(false);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.projectId).toBe(project.id);
        const fresh = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId: id, workspaceId: workspace, expectedWorkspace: a, expectedScope: oldScope, detachProject: true });
        const detached = await api(llm, 'LLMAssistantDetachThreadProject', { threadId: id, expectedProjectId: project.id, workspaceId: workspace, expectedWorkspace: a, expectedScope: oldScope, expectedTargetScope: fresh.scopeCandidate });
        expect(detached.success, JSON.stringify(detached)).toBe(true);
        expect(detached.thread.projectId).toBeFalsy();
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});
