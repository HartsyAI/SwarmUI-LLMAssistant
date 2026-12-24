import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeToolsGlobally, resetCodeTools } from './fixtures';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';

test.setTimeout(180_000);

test('old change history is bound only after reviewing the exact folder and confirming', async ({ llm }, testInfo) => {
    const name = `legacy-${Date.now().toString(36)}`;
    const made = await api(llm, 'LLMAssistantCreateWorkspace', { name });
    expect(made.success).toBe(true);
    const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Legacy history chat', mode: 'code', workspaceId: made.id });
    expect(created.success).toBe(true);
    const id = created.thread.id as string;
    await enableCodeToolsGlobally(llm);
    const output = path.resolve(process.cwd(), '.run', 'output');
    const candidates = [output, ...fs.readdirSync(output, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => path.join(output, e.name))];
    const userOutput = candidates.find(dir => fs.existsSync(path.join(dir, 'llm_assistant', 'workspaces', name)));
    expect(userOutput).toBeTruthy();
    const root = path.join(userOutput!, 'llm_assistant', 'workspaces', name);
    const folder = path.join(userOutput!, 'llm_assistant', 'changes', id);
    fs.mkdirSync(folder, { recursive: true });
    fs.writeFileSync(path.join(root, 'story.txt'), 'after\n');
    const baseline = '1-' + crypto.randomBytes(16).toString('hex') + '.bin';
    fs.writeFileSync(path.join(folder, baseline), 'before\n');
    const hash = (s: string) => crypto.createHash('sha256').update(s).digest('hex').toUpperCase();
    const journalPath = path.join(folder, 'journal.json');
    const original = JSON.stringify({ workspace: made.id, total: 7, files: { 'story.txt': { path: 'story.txt', existed: true,
        baseline, baselineHash: hash('before\n'), lastHash: hash('after\n') } } });
    fs.writeFileSync(journalPath, original);
    const inspected = await api(llm, 'LLMAssistantInspectLegacyJournal', { threadId: id, expectedWorkspace: made.id, expectedScope: created.thread.scopeToken });
    expect(inspected.available).toBe(true);
    const unconfirmed = await api(llm, 'LLMAssistantRecoverLegacyJournal', { threadId: id, expectedWorkspace: made.id, expectedScope: created.thread.scopeToken,
        candidate: inspected.journal.candidate, confirmed: false });
    expect(unconfirmed.success).not.toBe(true);
    const stale = await api(llm, 'LLMAssistantRecoverLegacyJournal', { threadId: id, expectedWorkspace: made.id, expectedScope: 'stale',
        candidate: inspected.journal.candidate, confirmed: true });
    expect(stale.success).not.toBe(true);
    expect(fs.readFileSync(journalPath, 'utf8')).toBe(original);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await llm.locator('[data-code-tab="changes"]').click();
    const review = llm.locator('.llma-review-legacy-journal');
    await expect(review).toBeVisible();
    await review.click();
    let dialog = llm.locator('.llma-legacy-journal-dialog');
    await expect(dialog).toContainText(root);
    await expect(dialog).toContainText(made.id);
    await expect(dialog).toContainText('story.txt');
    await llm.screenshot({ path: testInfo.outputPath('legacy-journal-confirmation.png') });
    await dialog.locator('.llma-legacy-cancel').click();
    expect(fs.readFileSync(journalPath, 'utf8')).toBe(original);
    expect(fs.readFileSync(path.join(root, 'story.txt'), 'utf8')).toBe('after\n');
    await review.click();
    dialog = llm.locator('.llma-legacy-journal-dialog');
    await dialog.getByRole('button', { name: 'Confirm and recover history' }).click();
    await expect(dialog).toBeVisible();
    expect(fs.readFileSync(journalPath, 'utf8')).toBe(original);
    await dialog.locator('input[type=checkbox]').check();
    await dialog.getByRole('button', { name: 'Confirm and recover history' }).click();
    await expect(dialog).toHaveCount(0);
    await expect(llm.locator('.llma-change-path')).toContainText('story.txt');
    expect(fs.readFileSync(path.join(root, 'story.txt'), 'utf8')).toBe('after\n');
    const backup = fs.readdirSync(folder).find(file => /^journal\.legacy-.*\.json$/.test(file));
    expect(backup).toBeTruthy();
    expect(fs.readFileSync(path.join(folder, backup!), 'utf8')).toBe(original);
    expect(fs.existsSync(path.join(folder, baseline))).toBe(true);
    await setMode(llm, 'ask');
    await setScenarios([turn('write after recovery', [{ name: 'code_write', arguments: { path: 'new.txt', content: 'new file' } }], 'New file written.')]);
    await send(llm, 'write after recovery');
    await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
    await llm.locator('.llma-tool-approval').last().locator('button[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('New file written.');
    expect(fs.readFileSync(path.join(root, 'new.txt'), 'utf8')).toBe('new file');
    expect(fs.readFileSync(path.join(root, 'story.txt'), 'utf8')).toBe('after\n');
    expect(fs.readFileSync(path.join(folder, backup!), 'utf8')).toBe(original);
    await resetCodeTools(llm);
});

test('older shared-root history with a path requires explicit incarnation confirmation', async ({ llm }, testInfo) => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-legacy-root-'));
    const rootId = `old-root-${Date.now().toString(36)}`, workspace = `root:${rootId}`;
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: folder, label: 'Old root' })).success).toBe(true);
        const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', workspaceId: workspace, title: 'Old shared history' });
        expect(created.success, JSON.stringify(created)).toBe(true);
        const id = created.thread.id;
        const bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId: id, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        const output = path.resolve(process.cwd(), '.run', 'output');
        const candidates = [output, ...fs.readdirSync(output, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => path.join(output, e.name))];
        const userOutput = candidates.find(dir => fs.existsSync(path.join(dir, 'llm_assistant', 'workspaces', 'default')));
        expect(userOutput).toBeTruthy();
        const journalFolder = path.join(userOutput!, 'llm_assistant', 'changes', id, 'workspaces', Buffer.from(workspace).toString('hex').toUpperCase());
        fs.mkdirSync(journalFolder, { recursive: true });
        fs.writeFileSync(path.join(folder, 'story.txt'), 'after\n');
        const baseline = '1-' + crypto.randomBytes(16).toString('hex') + '.bin';
        fs.writeFileSync(path.join(journalFolder, baseline), 'before\n');
        const hash = (s: string) => crypto.createHash('sha256').update(s).digest('hex').toUpperCase();
        const journalPath = path.join(journalFolder, 'journal.json');
        const original = JSON.stringify({ workspace, workspaceRoot: created.thread.scopeCandidateFolders[0].path, total: 7, files: { 'story.txt': { path: 'story.txt', existed: true,
            baseline, baselineHash: hash('before\n'), lastHash: hash('after\n') } } });
        fs.writeFileSync(journalPath, original);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
        await llm.locator('[data-code-tab="changes"]').click();
        const review = llm.locator('.llma-review-legacy-journal');
        await expect(review).toHaveText('Review older change history');
        await review.click();
        const dialog = llm.locator('.llma-legacy-journal-dialog');
        await expect(dialog).toContainText('story.txt');
        await expect(dialog).toContainText(path.basename(folder));
        await llm.screenshot({ path: testInfo.outputPath('path-only-history-confirmation.png') });
        await dialog.locator('input[type=checkbox]').check();
        await dialog.getByRole('button', { name: 'Confirm and recover history' }).click();
        await expect(dialog).toHaveCount(0);
        expect(fs.readFileSync(path.join(folder, 'story.txt'), 'utf8')).toBe('after\n');
        const saved = JSON.parse(fs.readFileSync(journalPath, 'utf8'));
        expect(saved.workspaceIncarnation).toBeTruthy();
        const backup = fs.readdirSync(journalFolder).find(file => /^journal\.legacy-.*\.json$/.test(file));
        expect(fs.readFileSync(path.join(journalFolder, backup!), 'utf8')).toBe(original);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId });
        fs.rmSync(folder, { recursive: true, force: true });
    }
});
