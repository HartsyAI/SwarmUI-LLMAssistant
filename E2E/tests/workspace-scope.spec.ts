import { test, expect, api, reopen, send, setScenarios, lastAssistant } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test('scope rejects a changed project revision, stale tab, and a retargeted root', async ({ llm }) => {
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'scope-first-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'scope-second-'));
    const id = 'scope-' + Date.now().toString(36);
    const workspace = 'root:' + id;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: first, label: 'Scope root' })).success).toBe(true);
        const made = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Scope project', members: [{ alias: 'main', workspaceId: workspace }] } });
        expect(made.success, JSON.stringify(made)).toBe(true);
        const project = made.project;
        const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', projectId: project.id, expectedProjectRevision: project.revision, workspaceId: workspace });
        expect(created.success, JSON.stringify(created)).toBe(true);
        const threadId = created.thread.id;
        expect(created.thread.scopeToken).toBeFalsy();
        const approved = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate });
        expect(approved.success, JSON.stringify(approved)).toBe(true);
        const oldScope = approved.thread.scopeToken;
        expect(oldScope).toBeTruthy();
        const changed = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'update', projectId: project.id, expectedRevision: project.revision, name: 'Scope renamed', members: project.members } });
        expect(changed.success, JSON.stringify(changed)).toBe(true);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: oldScope })).success).toBe(false);
        const refreshed = await api(llm, 'LLMAssistantRefreshThreadProject', { threadId, projectId: project.id, expectedProjectRevision: changed.project.revision, workspaceId: workspace, expectedWorkspace: workspace, expectedScope: oldScope });
        expect(refreshed.success, JSON.stringify(refreshed)).toBe(true);
        const newScope = refreshed.thread.scopeToken;
        expect(newScope).not.toBe(oldScope);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: oldScope })).success).toBe(false);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: newScope })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: second, label: 'Retargeted' })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: newScope })).success).toBe(false);
        const rebound = await api(llm, 'LLMAssistantRefreshThreadProject', { threadId, projectId: project.id, expectedProjectRevision: changed.project.revision, workspaceId: workspace, expectedWorkspace: workspace, expectedScope: newScope });
        expect(rebound.success, JSON.stringify(rebound)).toBe(true);
        expect((await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: second, label: 'Re-added' })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: rebound.thread.scopeToken })).success).toBe(false);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});

test('a new shared-root chat does not send before the user confirms its current folder', async ({ llm }) => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'draft-shared-'));
    const id = 'draft-' + Date.now().toString(36);
    const workspace = 'root:' + id;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: folder, label: 'Draft root' })).success).toBe(true);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-workspace-select').selectOption(workspace);
        await setScenarios([{ match: 'confirm draft', rounds: [{ text: 'Confirmed.' }] }]);
        let confirmation = '';
        llm.once('dialog', async dialog => { confirmation = dialog.message(); await dialog.dismiss(); });
        await send(llm, 'confirm draft');
        await expect.poll(() => confirmation).toContain(path.basename(folder));
        const threads = (await api(llm, 'LLMAssistantGetThreads')).threads;
        const thread = (await api(llm, 'LLMAssistantGetThread', { threadId: threads[0].id })).thread;
        expect(thread.scopeToken).toBeFalsy();
        expect(thread.messages).toHaveLength(0);
        llm.once('dialog', dialog => dialog.accept());
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator(`.llma-thread-item[data-id="${thread.id}"] .llma-thread-name`).click();
        await send(llm, 'confirm draft');
        await expect(lastAssistant(llm)).toContainText('Confirmed.');
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(folder, { recursive: true, force: true });
    }
});

test('legacy confirmation binds the shown root and rejects a retarget during confirmation', async ({ llm }) => {
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'legacy-first-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'legacy-second-'));
    const id = 'legacy-' + Date.now().toString(36);
    const workspace = 'root:' + id;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: first, label: 'Legacy root' })).success).toBe(true);
        const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'chat' });
        const threadId = created.thread.id;
        expect((await api(llm, 'LLMAssistantSetThreadWorkspace', { threadId, workspaceId: workspace, expectedWorkspace: 'user:default' })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSetThreadMode', { threadId, mode: 'code', expectedMode: 'chat', expectedWorkspace: workspace })).success).toBe(true);
        const before = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        expect(before.scopeUpgradeRequired).toBe(true);
        expect(path.basename(before.scopeCandidateFolders[0].path).toLowerCase()).toBe(path.basename(first).toLowerCase());
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: second, label: 'Changed root' })).success).toBe(true);
        const stale = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: before.scopeCandidate });
        expect(stale.success).toBe(false);
        const after = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        const bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: after.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, expectedWorkspace: workspace, expectedScope: bound.thread.scopeToken })).success).toBe(true);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});
