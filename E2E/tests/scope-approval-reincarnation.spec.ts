import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeToolsGlobally, resetCodeTools } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test.setTimeout(180_000);

test('a standing code approval does not survive removing and re-adding the same shared root', async ({ llm }, testInfo) => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-approval-root-'));
    const id = 'approval-' + Date.now().toString(36), workspace = 'root:' + id;
    let project: any;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: folder, label: 'Approval folder' })).success).toBe(true);
        const made = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: 'Approval project', members: [{ alias: 'main', workspaceId: workspace }] } });
        expect(made.success, JSON.stringify(made)).toBe(true);
        project = made.project;
        const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Scoped approval', mode: 'code',
            projectId: project.id, expectedProjectRevision: project.revision, workspaceId: workspace });
        expect(created.success, JSON.stringify(created)).toBe(true);
        const threadId = created.thread.id;
        const bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        const oldScope = bound.thread.scopeToken;
        await enableCodeToolsGlobally(llm);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await llm.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
        await setMode(llm, 'ask');
        await setScenarios([
            turn('first scoped write', [{ name: 'code_write', arguments: { path: 'first.txt', content: 'first' } }], 'First done.'),
            turn('second scoped write', [{ name: 'code_write', arguments: { path: 'second.txt', content: 'second' } }], 'Second done.'),
            turn('third scoped write', [{ name: 'code_write', arguments: { path: 'third.txt', content: 'third' } }], 'Third done.')
        ]);
        await send(llm, 'first scoped write');
        await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
        await llm.locator('.llma-tool-approval').last().locator('[data-decision="allow_chat"]').click();
        await expect(lastAssistant(llm)).toContainText('First done.');
        await send(llm, 'second scoped write');
        await expect(lastAssistant(llm)).toContainText('Second done.');
        await expect(llm.locator('.llma-tool-approval')).toHaveCount(0);
        expect(fs.readFileSync(path.join(folder, 'second.txt'), 'utf8')).toBe('second');
        await expect.poll(async () => (await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: folder, label: 'Approval folder' })).success).toBe(true);
        const preview = await api(llm, 'LLMAssistantPreviewWorkspaceBinding', { threadId, workspaceId: workspace, expectedWorkspace: workspace,
            expectedScope: oldScope, expectedProjectRevision: project.revision });
        expect(preview.success, JSON.stringify(preview)).toBe(true);
        const rebound = await api(llm, 'LLMAssistantRefreshThreadProject', { threadId, projectId: project.id, expectedProjectRevision: project.revision,
            workspaceId: workspace, expectedWorkspace: workspace, expectedScope: oldScope, expectedTargetScope: preview.scopeCandidate });
        expect(rebound.success, JSON.stringify(rebound)).toBe(true);
        expect(rebound.thread.scopeToken).not.toBe(oldScope);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await llm.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
        await llm.locator('[data-code-tab="changes"]').click();
        const review = llm.locator('.llma-review-legacy-journal');
        await expect(review).toHaveText('Review and start new history');
        await review.click();
        let history = llm.locator('.llma-legacy-journal-dialog');
        await expect(history).toContainText('different registration');
        await expect(history).toContainText(path.basename(folder));
        await llm.screenshot({ path: testInfo.outputPath('new-history-confirmation.png') });
        await history.locator('.llma-legacy-cancel').click();
        expect(fs.readFileSync(path.join(folder, 'first.txt'), 'utf8')).toBe('first');
        await review.click();
        history = llm.locator('.llma-legacy-journal-dialog');
        await history.locator('input[type=checkbox]').check();
        await history.getByRole('button', { name: 'Start new history' }).click();
        await expect(history).toHaveCount(0);
        await expect(llm.locator('.llma-change-path')).toHaveCount(0);
        expect(fs.readFileSync(path.join(folder, 'second.txt'), 'utf8')).toBe('second');
        await setMode(llm, 'ask');
        await send(llm, 'third scoped write');
        const approval = llm.locator('.llma-tool-approval').last();
        await expect(approval).toBeVisible();
        expect(fs.existsSync(path.join(folder, 'third.txt'))).toBe(false);
        await approval.locator('[data-decision="allow"]').click();
        await expect(lastAssistant(llm)).toContainText('Third done.');
        expect(fs.readFileSync(path.join(folder, 'third.txt'), 'utf8')).toBe('third');
    } finally {
        if (project) await api(llm, 'LLMAssistantChangeProject', { command: { action: 'delete', projectId: project.id, expectedRevision: project.revision } });
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        await resetCodeTools(llm);
        fs.rmSync(folder, { recursive: true, force: true });
    }
});
