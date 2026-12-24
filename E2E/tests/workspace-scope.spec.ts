import { test, expect, api } from './fixtures';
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
        const oldScope = created.thread.scopeToken;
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
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});
