import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeToolsGlobally, resetCodeTools, enableSessionTools, resetSessionTools, CODE, toolResults, clearSchedules } from './fixtures';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

test.setTimeout(180_000);

function git(repo: string, ...args: string[]) {
    return execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
}

/** Git's loose object files can be read-only on Windows. Never follow links when clearing them. */
function removeFixtureDirectory(folder: string) {
    let resolved = path.resolve(folder);
    if (path.dirname(resolved) != path.resolve(os.tmpdir()) || !path.basename(resolved).startsWith('llma-worktree-ui-')) {
        throw new Error('Refusing to remove a path outside the test fixture');
    }
    if (!fs.existsSync(resolved)) return;
    function makeFilesWritable(directory: string) {
        for (let entry of fs.readdirSync(directory, { withFileTypes: true })) {
            let item = path.join(directory, entry.name);
            if (entry.isSymbolicLink()) continue;
            if (entry.isDirectory()) makeFilesWritable(item);
            else if (entry.isFile()) fs.chmodSync(item, 0o666);
        }
    }
    makeFilesWritable(resolved);
    fs.rmSync(resolved, { recursive: true, force: true });
}

/** Set up a real local repository whose roots and changes belong only to this test. */
async function createFixture(page: Page) {
    let folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-worktree-ui-'));
    let suffix = path.basename(folder).replace(/[^A-Za-z0-9-]/g, '');
    let id = '';
    try {
        git(folder, 'init', '-q', '-b', 'main');
        git(folder, 'config', 'user.name', 'LLMA test');
        git(folder, 'config', 'user.email', 'llma-test@example.invalid');
        git(folder, 'config', 'core.autocrlf', 'false');
        git(folder, 'config', 'commit.gpgsign', 'false');
        fs.writeFileSync(path.join(folder, 'sample.txt'), 'committed\n');
        git(folder, 'add', 'sample.txt');
        git(folder, 'commit', '-q', '-m', 'base');
        git(folder, 'remote', 'add', 'origin', 'https://github.com/example/isolated-test.git');
        let saved = await api(page, 'LLMAssistantSaveWorkspaceRoot', { id: `ui-${suffix}`, path: folder, label: `ui-${suffix}` });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
        id = saved.id;
        let workspaceId = `root:${id}`;
        let projectResult = await api(page, 'LLMAssistantChangeProject', { command: { action: 'create', name: `UI ${suffix}`,
            members: [{ workspaceId, alias: 'repo' }] } });
        expect(projectResult.success, JSON.stringify(projectResult)).toBe(true);
        return { folder, id, workspaceId, project: projectResult.project };
    }
    catch (error) {
        if (id) await api(page, 'LLMAssistantDeleteWorkspaceRoot', { id });
        removeFixtureDirectory(folder);
        throw error;
    }
}

async function createChat(page: Page, fixture: Awaited<ReturnType<typeof createFixture>>, title: string) {
    let result = await api(page, 'LLMAssistantCreateThread', { assistantId: 'default', title, mode: 'code', projectId: fixture.project.id,
        expectedProjectRevision: fixture.project.revision, workspaceId: fixture.workspaceId });
    expect(result.success, JSON.stringify(result)).toBe(true);
    if (!result.thread.scopeToken) {
        let current = (await api(page, 'LLMAssistantGetThread', { threadId: result.thread.id })).thread;
        expect(current.scopeCandidate).toBeTruthy();
        let bound = await api(page, 'LLMAssistantBindLegacyWorkspace', { threadId: result.thread.id,
            expectedWorkspace: fixture.workspaceId, expectedCandidateScope: current.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        expect(bound.thread.scopeToken).toBeTruthy();
    }
    return result.thread.id as string;
}

async function openChat(page: Page, threadId: string) {
    await reopen(page);
    if (!await page.locator('#llma-mode-code').isChecked()) await page.locator('label[for="llma-mode-code"]').click();
    await page.locator('#llma-thread-group-toggle').selectOption('projects');
    await page.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
}

/** Remove only worktrees created inside this freshly initialized test repository. */
function cleanFixture(fixture: Awaited<ReturnType<typeof createFixture>>) {
    let folder = path.resolve(fixture.folder);
    if (path.dirname(folder) != path.resolve(os.tmpdir()) || !path.basename(folder).startsWith('llma-worktree-ui-')
        || !fs.lstatSync(path.join(folder, '.git')).isDirectory()) throw new Error('Unexpected test repository; refusing cleanup');
    let canonical = (value: string) => {
        // The native Windows resolver expands 8.3 aliases from TEMP to the same path Git reports.
        let resolved = fs.realpathSync.native(value);
        return process.platform == 'win32' ? resolved.toLowerCase() : resolved;
    };
    if (canonical(git(folder, 'rev-parse', '--show-toplevel')) != canonical(folder)) throw new Error('Unexpected Git root; refusing cleanup');
    let gitDirectory = canonical(path.join(folder, '.git'));
    let entries = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/);
    // Git always lists the main worktree first. Comparing paths is insufficient on Windows,
    // where Git may return a long spelling for an OS-provided short temporary path.
    for (let entry of entries.slice(1)) {
        let lines = entry.split(/\r?\n/);
        let worktree = lines.find(line => line.startsWith('worktree '))?.slice('worktree '.length);
        let branch = lines.find(line => line.startsWith('branch refs/heads/'))?.slice('branch refs/heads/'.length);
        let match = /^llm\/([0-9a-f]{32})$/.exec(branch || '');
        if (!worktree || !match || path.basename(worktree).toLowerCase() != match[1]
            || !/^[0-9a-f]{32}$/i.test(path.basename(path.dirname(worktree)))
            || path.basename(path.dirname(path.dirname(worktree))) != 'project-worktrees'
            || path.basename(path.dirname(path.dirname(path.dirname(worktree)))) != 'LLMAssistant'
            || !fs.lstatSync(worktree).isDirectory()) {
            throw new Error('Unexpected worktree in test repository; refusing cleanup');
        }
        let common = git(folder, '-C', worktree, 'rev-parse', '--git-common-dir');
        if (canonical(path.resolve(worktree, common)) != gitDirectory) throw new Error('Worktree belongs to another repository; refusing cleanup');
        git(fixture.folder, 'worktree', 'remove', '--force', worktree);
    }
    removeFixtureDirectory(fixture.folder);
}

test('two project chats use separate worktrees and preserve the dirty source checkout', async ({ llm }, testInfo) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        await enableCodeToolsGlobally(llm);
        let one = await createChat(llm, fixture, 'Isolated agent one');
        let two = await createChat(llm, fixture, 'Isolated agent two');
        fs.writeFileSync(path.join(fixture.folder, 'sample.txt'), 'dirty source\n');
        let branches: string[] = [];
        for (let [index, id] of [one, two].entries()) {
            await openChat(llm, id);
            await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
            let dialog = llm.locator('dialog.llma-worktree-dialog');
            await expect(dialog).toContainText('uncommitted and untracked files are not copied');
            await expect(dialog).toContainText('Other project folders stay shared');
            await expect(dialog).toContainText('shell execution permission');
            if (!index) {
                await expect(dialog.locator('.llma-worktree-empty')).toBeVisible();
                await llm.screenshot({ path: testInfo.outputPath('worktree-dialog.png') });
            }
            await dialog.getByRole('button', { name: 'Create worktree' }).click();
            await expect(dialog.locator('.llma-worktree-card').filter({ hasText: 'This chat' })).toHaveCount(1);
            await dialog.getByRole('button', { name: 'Close', exact: true }).click();
            let thread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
            branches.push(thread.worktrees[fixture.workspaceId].branch);
            await expect(llm.locator('#llma-panel-inner')).toContainText(branches[index]);
            await reopen(llm);
            await expect(llm.locator('#llma-workspace-select')).toContainText(branches[index]);
        }
        expect(branches[0]).not.toBe(branches[1]);
        let entries = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/);
        let worktrees = branches.map(branch => {
            let entry = entries.find(item => item.includes(`branch refs/heads/${branch}`));
            expect(entry).toBeTruthy();
            return entry!.split(/\r?\n/)[0].slice('worktree '.length);
        });
        expect(fs.readFileSync(path.join(worktrees[0], 'sample.txt'), 'utf8')).toBe('committed\n');
        expect(fs.readFileSync(path.join(worktrees[1], 'sample.txt'), 'utf8')).toBe('committed\n');
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        let inspection = llm.locator('dialog.llma-worktree-dialog');
        await expect(inspection.getByRole('button', { name: 'Create worktree' })).toBeDisabled();
        await inspection.getByRole('button', { name: 'Refresh' }).click();
        await expect(inspection.locator('.llma-worktree-card')).toHaveCount(2);
        await expect(inspection.locator('.llma-worktree-path').first()).toBeHidden();
        let displayedBranches = await inspection.locator('.llma-worktree-branch').evaluateAll(nodes => nodes.map(node => node.getAttribute('title')));
        expect(displayedBranches).toEqual(expect.arrayContaining(branches));
        await llm.screenshot({ path: testInfo.outputPath('worktree-inspection.png') });
        await inspection.getByRole('button', { name: 'Close', exact: true }).click();
        for (let [index, id] of [one, two].entries()) {
            await openChat(llm, id);
            await setMode(llm, 'ask');
            let prompt = `write isolated marker ${index}`;
            await setScenarios([turn(prompt, [{ name: 'code_write', arguments: { path: `agent-${index}.txt`, content: `agent ${index}` } }], 'Marker written.')]);
            await send(llm, prompt);
            let approval = llm.locator('.llma-tool-approval').last();
            await expect(approval).toBeVisible();
            await approval.locator('button[data-decision="allow"]').click();
            await expect(lastAssistant(llm)).toContainText('Marker written.');
        }
        expect(fs.readFileSync(path.join(worktrees[0], 'agent-0.txt'), 'utf8')).toBe('agent 0');
        expect(fs.readFileSync(path.join(worktrees[1], 'agent-1.txt'), 'utf8')).toBe('agent 1');
        expect(fs.existsSync(path.join(worktrees[0], 'agent-1.txt'))).toBe(false);
        expect(fs.existsSync(path.join(worktrees[1], 'agent-0.txt'))).toBe(false);
        expect(fs.readFileSync(path.join(fixture.folder, 'sample.txt'), 'utf8')).toBe('dirty source\n');
    }
    finally {
        await resetCodeTools(llm);
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

test('release, reattach and safely remove an unused managed worktree', async ({ llm }, testInfo) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        let id = await createChat(llm, fixture, 'Worktree lifecycle');
        await openChat(llm, id);
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        let dialog = llm.locator('dialog.llma-worktree-dialog');
        await dialog.getByRole('button', { name: 'Create worktree' }).click();
        let row = dialog.locator('.llma-worktree-card');
        await expect(row).toContainText('This chat');
        let thread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
        let branch = thread.worktrees[fixture.workspaceId].branch;
        let entry = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/).find(item => item.includes(`branch refs/heads/${branch}`));
        expect(entry).toBeTruthy();
        let worktree = entry!.split(/\r?\n/)[0].slice('worktree '.length);
        await expect(row.locator('.llma-worktree-path')).toBeHidden();
        await row.locator('.llma-worktree-actions summary').click();
        llm.once('dialog', prompt => prompt.accept());
        await row.getByRole('button', { name: 'Release from chat' }).click();
        await expect(row).toContainText('Available');
        expect(fs.existsSync(worktree)).toBe(true);
        fs.writeFileSync(path.join(worktree, 'sample.txt'), 'unsaved changes\n');
        await dialog.getByRole('button', { name: 'Refresh' }).click();
        await expect(row).toContainText('Uncommitted changes');
        await row.locator('.llma-worktree-actions summary').click();
        await expect(row.getByRole('button', { name: 'Remove worktree' })).toHaveCount(0);
        llm.once('dialog', prompt => prompt.accept());
        await row.getByRole('button', { name: 'Use in this chat' }).click();
        await expect(row).toContainText('This chat');
        expect(fs.readFileSync(path.join(worktree, 'sample.txt'), 'utf8')).toBe('unsaved changes\n');
        await row.locator('.llma-worktree-actions summary').click();
        llm.once('dialog', prompt => prompt.accept());
        await row.getByRole('button', { name: 'Release from chat' }).click();
        await expect(row).toContainText('Available');
        fs.writeFileSync(path.join(worktree, 'sample.txt'), 'committed\n');
        await dialog.getByRole('button', { name: 'Refresh' }).click();
        await row.locator('.llma-worktree-actions summary').click();
        await expect(row.getByRole('button', { name: 'Remove worktree' })).toBeVisible();
        await llm.screenshot({ path: testInfo.outputPath('worktree-lifecycle.png') });
        llm.once('dialog', prompt => prompt.accept());
        await row.getByRole('button', { name: 'Remove worktree' }).click();
        await expect(dialog.locator('.llma-worktree-card')).toHaveCount(0);
        expect(fs.existsSync(worktree)).toBe(false);
        expect(git(fixture.folder, 'branch', '--list', branch)).toContain(branch);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

test('an unavailable worktree can be released after reviewing the original project folders', async ({ llm }) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        let id = await createChat(llm, fixture, 'Unavailable worktree');
        await openChat(llm, id);
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        let dialog = llm.locator('dialog.llma-worktree-dialog');
        await dialog.getByRole('button', { name: 'Create worktree' }).click();
        await expect(dialog.locator('.llma-worktree-card').filter({ hasText: 'This chat' })).toHaveCount(1);
        let before = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
        let branch = before.worktrees[fixture.workspaceId].branch;
        let entry = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/).find(item => item.includes(`branch refs/heads/${branch}`));
        expect(entry).toBeTruthy();
        let worktree = entry!.split(/\r?\n/)[0].slice('worktree '.length);
        // This repository and worktree were created by this test; simulate external loss of the clean worktree.
        git(fixture.folder, 'worktree', 'remove', worktree);
        await dialog.getByRole('button', { name: 'Refresh' }).click();
        let row = dialog.locator('.llma-worktree-card');
        await expect(row).toContainText('Unavailable');
        await row.locator('.llma-worktree-actions summary').click();
        let reviewed = '';
        llm.once('dialog', prompt => { reviewed = prompt.message(); return prompt.accept(); });
        await row.getByRole('button', { name: 'Release from chat' }).click();
        await expect(dialog.locator('.llma-worktree-card')).toHaveCount(0);
        expect(reviewed).toContain('Original folders may contain unrelated uncommitted changes');
        let after = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
        expect(after.worktrees?.[fixture.workspaceId]).toBeUndefined();
        expect(after.scopeToken).toBeTruthy();
        expect(after.scopeToken).not.toBe(before.scopeToken);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

for (let change of ['deleted', 'revised'] as const) {
    test(`reviewed standalone detach preserves worktree files when its project was ${change}`, async ({ llm }) => {
        test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
        let fixture = await createFixture(llm);
        try {
            let id = await createChat(llm, fixture, `Repair ${change} project`);
            await openChat(llm, id);
            await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
            let treeDialog = llm.locator('dialog.llma-worktree-dialog');
            await treeDialog.getByRole('button', { name: 'Create worktree' }).click();
            await expect(treeDialog.locator('.llma-worktree-card').filter({ hasText: 'This chat' })).toHaveCount(1);
            await treeDialog.getByRole('button', { name: 'Close', exact: true }).click();
            let before = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
            let branch = before.worktrees[fixture.workspaceId].branch;
            let entry = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/).find(item => item.includes(`branch refs/heads/${branch}`));
            expect(entry).toBeTruthy();
            let worktree = entry!.split(/\r?\n/)[0].slice('worktree '.length);
            fs.writeFileSync(path.join(worktree, 'keep.txt'), 'preserved worktree edits');
            let command = change == 'deleted'
                ? { action: 'delete', projectId: fixture.project.id, expectedRevision: fixture.project.revision }
                : { action: 'update', projectId: fixture.project.id, expectedRevision: fixture.project.revision, name: fixture.project.name, members: fixture.project.members };
            await expect.poll(async () => (await api(llm, 'LLMAssistantChangeProject', { command })).success).toBe(true);
            await openChat(llm, id);
            await llm.getByRole('button', { name: 'Detach project' }).click();
            let detach = llm.locator('.llma-detach-project-dialog');
            await expect(detach).toContainText('All worktree bindings in this chat will be released');
            await detach.locator('[name="workspace"]').selectOption(fixture.workspaceId);
            let reviewed = '';
            llm.once('dialog', prompt => { reviewed = prompt.message(); return prompt.accept(); });
            await detach.getByRole('button', { name: 'Review and detach' }).click();
            await expect(detach).toHaveCount(0);
            expect(reviewed).toContain(fixture.workspaceId);
            let after = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
            expect(after.projectId).toBeFalsy();
            expect(after.worktrees).toBeFalsy();
            expect(after.scopeToken).toBeTruthy();
            expect(after.scopeToken).not.toBe(before.scopeToken);
            expect(fs.readFileSync(path.join(worktree, 'keep.txt'), 'utf8')).toBe('preserved worktree edits');
            expect(git(fixture.folder, 'branch', '--list', branch)).toContain(branch);
        }
        finally {
            await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
            cleanFixture(fixture);
        }
    });
}

test('a scheduled task shares the linked chat worktree and keeps its binding while disabled', async ({ llm }, testInfo) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    let taskTool: any;
    try {
        await enableCodeToolsGlobally(llm);
        taskTool = ((await api(llm, 'LLMAssistantGetTools')).tools as any[]).find(t => t.id == 'task_create');
        expect(taskTool).toBeTruthy();
        expect((await api(llm, 'LLMAssistantSaveTool', { tool: { ...taskTool, enabled: true }, scope: 'shared' })).success).toBe(true);
        let assistant = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
        expect((await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...assistant, enabledToolIds: [...new Set([...(assistant.enabledToolIds || []), 'task_create', 'code_read', 'code_write'])] }, scope: 'personal' })).success).toBe(true);
        let id = await createChat(llm, fixture, 'Scheduled worktree');
        await openChat(llm, id);
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        let dialog = llm.locator('dialog.llma-worktree-dialog');
        await dialog.getByRole('button', { name: 'Create worktree' }).click();
        await expect(dialog.locator('.llma-worktree-card').filter({ hasText: 'This chat' })).toHaveCount(1);
        await dialog.getByRole('button', { name: 'Close', exact: true }).click();
        let sourceThread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
        let branch = sourceThread.worktrees[fixture.workspaceId].branch;
        let entry = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/).find(item => item.includes(`branch refs/heads/${branch}`));
        expect(entry).toBeTruthy();
        let worktree = entry!.split(/\r?\n/)[0].slice('worktree '.length);
        fs.writeFileSync(path.join(fixture.folder, 'sample.txt'), 'source only\n');
        fs.writeFileSync(path.join(worktree, 'sample.txt'), 'scheduled worktree\n');
        await setMode(llm, 'ask');
        await setScenarios([
            turn('schedule worktree check', [{ name: 'task_create', arguments: { title: 'Worktree check', prompt: 'read scheduled worktree', everyMinutes: 30, activate: true, tools: ['code_read'] } }], 'Worktree task saved.'),
            turn('hold shared worktree', [{ name: 'code_write', arguments: { path: 'held.txt', content: 'held' } }], 'Hold finished.'),
            turn('read scheduled worktree', [{ name: 'code_read', arguments: { path: 'sample.txt' } }], 'Worktree task completed.')
        ]);
        await send(llm, 'schedule worktree check');
        let approval = llm.locator('.llma-tool-approval').last();
        await expect(approval).toBeVisible();
        await approval.locator('button[data-decision="allow"]').click();
        await expect(lastAssistant(llm)).toContainText('Worktree task saved.');
        let list = async () => (await api(llm, 'LLMAssistantGetSchedules')).schedules as any[];
        let schedule = (await list()).find(item => item.title == 'Worktree check');
        expect(schedule).toBeTruthy();
        expect(schedule.workspaceWorktrees?.[fixture.workspaceId]?.id).toBe(sourceThread.worktrees[fixture.workspaceId].id);
        expect(schedule.scopeHasWorktrees).toBe(true);
        await reopen(llm);
        let reloaded = (await list()).find(item => item.id == schedule.id);
        expect(reloaded.workspaceWorktrees?.[fixture.workspaceId]?.id).toBe(sourceThread.worktrees[fixture.workspaceId].id);
        await send(llm, 'hold shared worktree');
        let hold = llm.locator('.llma-tool-approval').last();
        await expect(hold).toBeVisible();
        await llm.locator('#llma-tasks-btn').click();
        let row = llm.locator(`#llma-schedules-list li[data-schedule-id="${schedule.id}"]`);
        await expect(row).toContainText('Shared worktree');
        await llm.screenshot({ path: testInfo.outputPath('scheduled-worktree.png') });
        await row.getByRole('button', { name: 'Run now' }).click();
        await expect.poll(async () => (await list()).find(item => item.id == schedule.id)?.runCount, { timeout: 45_000 }).toBe(1);
        await expect.poll(async () => {
            let saved = (await list()).find(item => item.id == schedule.id);
            return saved?.lastThreadId && (await api(llm, 'LLMAssistantGetThread', { threadId: saved.lastThreadId })).thread?.workspaceWait;
        }, { timeout: 45_000 }).toBe(true);
        await expect(row.getByRole('button', { name: 'Stop run' })).toBeVisible({ timeout: 15_000 });
        await expect(row).toContainText('Waiting for chat: Scheduled worktree');
        await expect(row).toContainText(/Waiting for (less than a minute|\d+ minutes?)/);
        await llm.screenshot({ path: testInfo.outputPath('scheduled-worktree-waiting.png') });
        let more = row.locator('.llma-schedule-more');
        await more.locator('summary').focus();
        await llm.keyboard.press('Enter');
        await expect(more.getByRole('button', { name: 'Open latest run' })).toBeVisible();
        await expect(more.getByRole('button', { name: 'Delete' })).toBeVisible();
        await more.locator('summary').click();
        await row.getByRole('button', { name: 'Stop run' }).click();
        await expect.poll(async () => (await list()).find(item => item.id == schedule.id)?.runningSince, { timeout: 45_000 }).toBeFalsy();
        await llm.locator('#llma-settings-close').click();
        await hold.locator('button[data-decision="deny"]').click();
        await expect(lastAssistant(llm)).toContainText('Hold finished.');
        await llm.locator('#llma-tasks-btn').click();
        await row.getByRole('button', { name: 'Run now' }).click();
        await expect.poll(async () => (await list()).find(item => item.id == schedule.id)?.runCount, { timeout: 45_000 }).toBe(2);
        await expect.poll(async () => {
            let saved = (await list()).find(item => item.id == schedule.id);
            return saved?.lastThreadId && (await api(llm, 'LLMAssistantGetThread', { threadId: saved.lastThreadId })).thread?.sessionStatus;
        }, { timeout: 45_000 }).toBe('done');
        let reads = await toolResults();
        expect(reads.some(item => item.success && item.content == 'scheduled worktree\n')).toBe(true);
        await row.locator('.llma-schedule-switch').uncheck();
        await expect.poll(async () => (await list()).find(item => item.id == schedule.id)?.enabled).toBe(false);
        await llm.locator('#llma-settings-close').click();
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        dialog = llm.locator('dialog.llma-worktree-dialog');
        let tree = dialog.locator('.llma-worktree-card');
        await expect(tree).toContainText('This chat');
        await tree.locator('.llma-worktree-actions summary').click();
        await tree.getByRole('button', { name: 'Release from chat' }).click();
        await expect(dialog.locator('[role="alert"]')).toContainText('Unlink it in Tasks');
        expect(fs.existsSync(worktree)).toBe(true);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.worktrees[fixture.workspaceId].id).toBe(sourceThread.worktrees[fixture.workspaceId].id);
        await dialog.getByRole('button', { name: 'Close', exact: true }).click();
        await llm.locator('#llma-tasks-btn').click();
        let confirmation = '';
        llm.once('dialog', async prompt => { confirmation = prompt.message(); await prompt.dismiss(); });
        await row.getByRole('button', { name: 'Unlink chat' }).click();
        expect(confirmation).toContain('paused for review');
        expect((await list()).find(item => item.id == schedule.id).createdBy).toBe(id);
        llm.once('dialog', prompt => prompt.accept());
        await row.getByRole('button', { name: 'Unlink chat' }).click();
        await expect.poll(async () => (await list()).find(item => item.id == schedule.id)?.createdBy).not.toBe(id);
        let unlinked = (await list()).find(item => item.id == schedule.id);
        expect(unlinked.enabled).toBe(false);
        expect(unlinked.task.threadId).not.toBe(id);
        expect(unlinked.workspaceWorktrees?.[fixture.workspaceId]?.id).toBe(sourceThread.worktrees[fixture.workspaceId].id);
        await expect(row.getByRole('button', { name: 'Unlink chat' })).toHaveCount(0);
        await llm.screenshot({ path: testInfo.outputPath('scheduled-worktree-unlinked.png') });
        await llm.locator('#llma-settings-close').click();
        await llm.getByRole('button', { name: 'Worktrees', exact: true }).click();
        dialog = llm.locator('dialog.llma-worktree-dialog');
        tree = dialog.locator('.llma-worktree-card');
        await tree.locator('.llma-worktree-actions summary').click();
        llm.once('dialog', prompt => prompt.accept());
        await tree.getByRole('button', { name: 'Release from chat' }).click();
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.worktrees?.[fixture.workspaceId]).toBeFalsy();
        expect(fs.existsSync(worktree)).toBe(true);
    }
    finally {
        await clearSchedules(llm);
        if (taskTool) await api(llm, 'LLMAssistantSaveTool', { tool: taskTool, scope: 'shared' });
        await resetCodeTools(llm);
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

test('stack preview checks real local ancestry and provides GitHub comparison links', async ({ llm }, testInfo) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        git(fixture.folder, 'switch', '-q', '-c', 'feature/one');
        fs.writeFileSync(path.join(fixture.folder, 'one.txt'), 'one');
        git(fixture.folder, 'add', 'one.txt');
        git(fixture.folder, 'commit', '-q', '-m', 'first');
        git(fixture.folder, 'switch', '-q', '-c', 'feature/two');
        fs.writeFileSync(path.join(fixture.folder, 'two.txt'), 'two');
        git(fixture.folder, 'add', 'two.txt');
        git(fixture.folder, 'commit', '-q', '-m', 'second');
        git(fixture.folder, 'switch', '-q', 'main');
        let id = await createChat(llm, fixture, 'Stack preview');
        await openChat(llm, id);
        await llm.getByRole('button', { name: 'PR stack', exact: true }).click();
        let dialog = llm.locator('dialog.llma-folder-dialog');
        await expect(dialog).toContainText('Preview is local and read-only');
        await dialog.locator('[name="base"]').fill('main');
        await dialog.locator('[name="branches"]').fill('feature/one\nfeature/two');
        await dialog.getByRole('button', { name: 'Preview', exact: true }).click();
        await expect(dialog.locator('.llma-stack-results li')).toHaveCount(2);
        await expect(dialog.locator('.llma-stack-results li').first()).toContainText('main ← feature/one');
        await expect(dialog.locator('.llma-stack-results li').last()).toContainText('feature/one ← feature/two');
        await expect(dialog.locator('.llma-stack-results a').first()).toHaveAttribute('href', /github\.com\/example\/isolated-test\/compare\//);
        await llm.screenshot({ path: testInfo.outputPath('stack-preview.png') });
        let linkPayload: any = null;
        let confirmation = '';
        let requests = 0;
        let redirectedRequests = 0;
        await llm.route('https://example.invalid/**', async route => {
            redirectedRequests++;
            await route.fulfill({ status: 200, json: {} });
        });
        await llm.route('**/API/LLMAssistantLinkPullRequestStack', async route => {
            linkPayload = route.request().postDataJSON();
            requests++;
            if (requests == 2) await route.fulfill({ status: 307, headers: { location: 'https://example.invalid/credential-test' } });
            else await route.fulfill({ json: requests == 1 ? { success: false, error: 'fake-test-token' } : { success: true, stackNumber: 17 } });
        });
        try {
            let section = dialog.locator('.llma-stack-results section');
            await section.getByLabel('main ← feature/one PR number').fill('101');
            await section.getByLabel('feature/one ← feature/two PR number').fill('102');
            await section.getByLabel('GitHub token (used once)').fill('fake-test-token');
            llm.once('dialog', async prompt => { confirmation = prompt.message(); await prompt.accept(); });
            await section.getByRole('button', { name: 'Review and link PRs' }).click();
            await expect(section.getByRole('status')).toContainText('Check GitHub for an existing stack before retrying');
            await expect(section).not.toContainText('fake-test-token');
            await expect(section.getByLabel('GitHub token (used once)')).toHaveValue('');
            await section.getByLabel('GitHub token (used once)').fill('fake-test-token');
            llm.once('dialog', async prompt => { confirmation = prompt.message(); await prompt.accept(); });
            await section.getByRole('button', { name: 'Review and link PRs' }).click();
            await expect(section.getByRole('status')).toContainText('Check GitHub for an existing stack before retrying');
            expect(redirectedRequests).toBe(0);
            await expect(section.getByLabel('GitHub token (used once)')).toHaveValue('');
            await section.getByLabel('GitHub token (used once)').fill('fake-test-token');
            llm.once('dialog', async prompt => { confirmation = prompt.message(); await prompt.accept(); });
            await section.getByRole('button', { name: 'Review and link PRs' }).click();
            await expect(section.getByRole('status')).toContainText('Pull requests linked on GitHub.');
            expect(confirmation).toContain('github.com/example/isolated-test');
            expect(confirmation).toContain('#101: main');
            expect(confirmation).toContain('#102: feature/one');
            expect(confirmation).toContain(git(fixture.folder, 'rev-parse', 'main'));
            expect(linkPayload).toMatchObject({ baseBranch: 'main', branches: ['feature/one', 'feature/two'],
                pullRequests: ['101', '102'], token: 'fake-test-token', expectedRepositoryUrl: 'https://github.com/example/isolated-test' });
            expect(linkPayload.expectedCommits).toHaveLength(2);
            await expect(section.getByLabel('GitHub token (used once)')).toHaveValue('');
            await expect(section.getByRole('button', { name: 'Review and link PRs' })).toBeDisabled();
        }
        finally {
            await llm.unroute('**/API/LLMAssistantLinkPullRequestStack');
            await llm.unroute('https://example.invalid/**');
        }
        await dialog.locator('[name="branches"]').fill('feature/two\nfeature/one');
        await expect(dialog.locator('.llma-stack-results li')).toHaveCount(0);
        await dialog.getByRole('button', { name: 'Preview', exact: true }).click();
        await expect(dialog.locator('.llma-stack-results')).toContainText('does not descend');
        expect(git(fixture.folder, 'branch', '--show-current')).toBe('main');
        expect(git(fixture.folder, 'status', '--porcelain')).toBe('');
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

test('new project task defaults to a reviewed isolated worktree and stays off until enabled', async ({ llm }, testInfo) => {
    test.setTimeout(300_000);
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        await enableCodeToolsGlobally(llm);
        let id = await createChat(llm, fixture, 'Task isolation source');
        await openChat(llm, id);
        fs.writeFileSync(path.join(fixture.folder, 'sample.txt'), 'uncommitted source\n');
        await llm.locator('#llma-tasks-btn').click();
        await llm.locator('#llma-schedules-add').click();
        await llm.locator('#llma-sched-title').fill('Isolated task');
        await llm.locator('#llma-sched-prompt').fill('Review this repository.');
        await llm.locator('#llma-sched-kind').selectOption('advanced');
        await llm.locator('#llma-task-advanced').getByLabel('Chat', { exact: true }).selectOption(id);
        await llm.locator('#llma-task-advanced').getByLabel('Workspace', { exact: true }).selectOption(fixture.workspaceId);
        await expect(llm.locator('#llma-task-isolation')).toHaveValue('isolated');
        await expect(llm.locator('#llma-sched-enabled')).toBeDisabled();
        await expect(llm.locator('#llma-sched-enabled')).not.toBeChecked();
        await llm.locator('#llma-task-isolation').selectOption('shared');
        await expect(llm.locator('#llma-sched-enabled')).toBeEnabled();
        await llm.locator('#llma-task-isolation').selectOption('isolated');
        await expect(llm.locator('#llma-sched-enabled')).toBeDisabled();
        await llm.screenshot({ path: testInfo.outputPath('task-isolation-choice.png') });
        let reviewText = '';
        llm.once('dialog', async prompt => { reviewText = prompt.message(); await prompt.accept(); });
        await llm.locator('#llma-sched-save').click();
        let dialog = llm.locator('dialog.llma-task-isolate-dialog');
        await expect(dialog).toBeVisible();
        await expect(dialog).toContainText('Present — these changes will not be copied');
        await expect(dialog).toContainText('The task will be paused');
        expect(reviewText).toContain('Allow this task to use these current folders');
        await dialog.screenshot({ path: testInfo.outputPath('task-isolation-review.png') });
        await dialog.getByRole('button', { name: 'Cancel' }).click();
        let saved = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.title == 'Isolated task');
        expect(saved.enabled).toBe(false);
        expect(saved.taskWorktree).toBeFalsy();
        expect(saved.taskWorktreePending).toBe(true);
        let row = llm.locator(`#llma-schedules-list li[data-schedule-id="${saved.id}"]`);
        await expect(row.locator('.llma-schedule-switch')).toBeDisabled();
        await expect(row.getByRole('button', { name: 'Run now' })).toBeDisabled();
        expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: saved.id, enabled: true })).success).toBe(false);
        expect((await api(llm, 'LLMAssistantRunSchedule', { scheduleId: saved.id })).started).toBe(false);
        await row.getByRole('button', { name: 'Resume review' }).click();
        await expect(dialog).toContainText('Present — these changes will not be copied');
        await dialog.getByRole('button', { name: 'Create task worktree' }).click();
        await expect(dialog).toHaveCount(0);
        await expect(row).toContainText('Task worktree');
        saved = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.id == saved.id);
        expect(saved.enabled).toBe(false);
        expect(saved.taskWorktreePending).toBeFalsy();
        expect(saved.taskWorktree.branch).toBeTruthy();
        expect(fs.readFileSync(path.join(saved.taskWorktree.path, 'sample.txt'), 'utf8')).toBe('committed\n');
        expect(fs.readFileSync(path.join(fixture.folder, 'sample.txt'), 'utf8')).toBe('uncommitted source\n');
        await row.locator('.llma-schedule-more summary').click();
        await row.getByRole('button', { name: 'Inspect task worktree' }).click();
        await expect(dialog).toContainText(saved.taskWorktree.branch);
        await expect(dialog).toContainText('None detected');
        await dialog.screenshot({ path: testInfo.outputPath('task-isolation-created.png') });
        await dialog.getByRole('button', { name: 'Cancel' }).click();

        // A cancelled review can be resolved explicitly as shared; it never enables the task silently.
        await llm.locator('#llma-schedules-add').click();
        await llm.locator('#llma-sched-title').fill('Explicit shared task');
        await llm.locator('#llma-sched-prompt').fill('Review this repository.');
        await llm.locator('#llma-sched-kind').selectOption('advanced');
        await llm.locator('#llma-task-advanced').getByLabel('Chat', { exact: true }).selectOption(id);
        await llm.locator('#llma-task-advanced').getByLabel('Workspace', { exact: true }).selectOption(fixture.workspaceId);
        llm.once('dialog', prompt => prompt.accept());
        await llm.locator('#llma-sched-save').click();
        await expect(dialog).toBeVisible();
        await expect(dialog.getByRole('button', { name: 'Create task worktree' })).toBeEnabled();
        await dialog.getByRole('button', { name: 'Cancel' }).click();
        let shared = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.title == 'Explicit shared task');
        let sharedRow = llm.locator(`#llma-schedules-list li[data-schedule-id="${shared.id}"]`);
        expect(shared.taskWorktreePending).toBe(true);
        await sharedRow.locator('.llma-schedule-more summary').click();
        await sharedRow.getByRole('button', { name: 'Use shared repository' }).click();
        await expect(dialog).toContainText('including uncommitted changes');
        await dialog.getByRole('button', { name: 'Use shared repository' }).click();
        await expect(dialog).toHaveCount(0);
        shared = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.id == shared.id);
        expect(shared.taskWorktreePending).toBeFalsy();
        expect(shared.enabled).toBe(false);
        await expect(sharedRow.locator('.llma-schedule-switch')).toBeEnabled();

        // If the project disappears mid-review, the user can cancel setup without approving another workspace.
        await llm.locator('#llma-schedules-add').click();
        await llm.locator('#llma-sched-title').fill('Unavailable project task');
        await llm.locator('#llma-sched-prompt').fill('Review this repository.');
        await llm.locator('#llma-sched-kind').selectOption('advanced');
        await llm.locator('#llma-task-advanced').getByLabel('Chat', { exact: true }).selectOption(id);
        await llm.locator('#llma-task-advanced').getByLabel('Workspace', { exact: true }).selectOption(fixture.workspaceId);
        llm.once('dialog', prompt => prompt.accept());
        await llm.locator('#llma-sched-save').click();
        await expect(dialog).toBeVisible();
        await expect(dialog.getByRole('button', { name: 'Create task worktree' })).toBeEnabled();
        await dialog.getByRole('button', { name: 'Cancel' }).click();
        let missing = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.title == 'Unavailable project task');
        await expect.poll(async () => (await api(llm, 'LLMAssistantChangeProject', { command: { action: 'delete', projectId: fixture.project.id, expectedRevision: fixture.project.revision } })).success,
            { timeout: 30_000 }).toBe(true);
        await llm.locator('#llma-task-refresh').click();
        let missingRow = llm.locator(`#llma-schedules-list li[data-schedule-id="${missing.id}"]`);
        await missingRow.locator('.llma-schedule-more summary').click();
        llm.once('dialog', prompt => prompt.accept());
        await missingRow.getByRole('button', { name: 'Cancel isolation setup' }).click();
        await expect(missingRow).toContainText('Workspace review needed');
        missing = ((await api(llm, 'LLMAssistantGetSchedules')).schedules as any[]).find(s => s.id == missing.id);
        expect(missing.enabled).toBe(false);
        expect(missing.taskWorktreePending).toBeFalsy();
        expect(missing.taskScopeReviewRequired).toBe(true);
        await expect(missingRow.locator('.llma-schedule-switch')).toBeDisabled();
        await expect(missingRow.getByRole('button', { name: 'Run now' })).toBeDisabled();
        expect((await api(llm, 'LLMAssistantSaveSchedule', { scheduleId: missing.id, enabled: true })).success).toBe(false);
        expect((await api(llm, 'LLMAssistantRunSchedule', { scheduleId: missing.id })).started).toBe(false);
    }
    finally {
        await clearSchedules(llm);
        await resetCodeTools(llm);
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});

test('approved child sessions get separate worktrees and refused starts leave the parent unchanged', async ({ llm }, testInfo) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let fixture = await createFixture(llm);
    try {
        await enableSessionTools(llm);
        await enableCodeToolsGlobally(llm);
        let assistant = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
        let saved = await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...assistant,
            enabledToolIds: [...new Set([...(assistant.enabledToolIds || []), ...CODE])] }, scope: 'personal' });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
        let parent = await createChat(llm, fixture, 'Parent for isolated sessions');
        await openChat(llm, parent);
        await setMode(llm, 'ask');
        let childArgs = (title: string, prompt: string, workspaceId = fixture.workspaceId) => ({ title, prompt,
            model: 'mock-model', isolation: 'worktree', workspaceId, approvalMode: 'ask', tools: ['code_write'] });
        await setScenarios([
            turn('start isolated siblings', [
                // A single-folder project defaults to an isolated worktree even when the model omits the option.
                { name: 'session_start', arguments: { title: 'Agent one', prompt: 'child task one', model: 'mock-model', approvalMode: 'ask', tools: ['code_write'] } },
                { name: 'session_start', arguments: childArgs('Agent two', 'child task two') },
                { name: 'session_start', arguments: childArgs('Denied agent', 'must not start') },
                { name: 'session_start', arguments: childArgs('Invalid agent', 'must not start', 'root:not-a-project-member') }
            ], 'Finished checking sessions.'),
            turn('child task one', [{ name: 'code_write', arguments: { path: 'agent-one.txt', content: 'from one' } }], 'Agent one finished.'),
            turn('child task two', [{ name: 'code_write', arguments: { path: 'agent-two.txt', content: 'from two' } }], 'Agent two finished.')
        ]);
        await send(llm, 'start isolated siblings');
        let decisions = [['Agent one', 'allow'], ['Agent two', 'allow'], ['Denied agent', 'deny']];
        for (let [index, [title, decision]] of decisions.entries()) {
            let approval = llm.locator('.llma-tool-call-bubble').filter({ hasText: title }).locator('.llma-tool-approval');
            await expect(approval).toBeVisible();
            if (!index) {
                expect(git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/)).toHaveLength(1);
                await llm.screenshot({ path: testInfo.outputPath('child-worktree-approval.png') });
            }
            await approval.locator(`button[data-decision="${decision}"]`).click();
        }
        await expect(lastAssistant(llm)).toContainText('Finished checking sessions.');
        let denied = llm.locator('.llma-tool-call-bubble').filter({ hasText: 'Denied agent' });
        await expect(denied).toContainText('declined');
        let invalid = llm.locator('.llma-tool-call-bubble').filter({ hasText: 'Invalid agent' });
        await expect(invalid).toContainText('not part of this project');
        await expect(invalid.locator('.llma-tool-approval')).toHaveCount(0);
        let children = ((await api(llm, 'LLMAssistantGetThreads')).threads as any[]).filter(thread => thread.parentThreadId == parent);
        expect(children).toHaveLength(2);
        let childThreads = [];
        for (let child of children) {
            await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: child.id })).thread?.sessionStatus,
                { timeout: 30_000 }).toBe('awaiting_approval');
            childThreads.push((await api(llm, 'LLMAssistantGetThread', { threadId: child.id })).thread);
        }
        expect(childThreads[0].worktrees[fixture.workspaceId].branch).not.toBe(childThreads[1].worktrees[fixture.workspaceId].branch);
        let source = (await api(llm, 'LLMAssistantGetThread', { threadId: parent })).thread;
        expect(source.worktrees?.[fixture.workspaceId]).toBeUndefined();
        let entries = git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/);
        expect(entries).toHaveLength(3);
        for (let child of childThreads) {
            await openChat(llm, child.id);
            await expect(llm.locator('#llma-session-banner')).toContainText('Needs approval');
            await llm.locator('#llma-session-banner button[data-decision="allow"]').click();
            await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: child.id })).thread?.sessionStatus,
                { timeout: 30_000 }).toBe('done');
            let branch = child.worktrees[fixture.workspaceId].branch;
            let entry = entries.find(item => item.includes(`branch refs/heads/${branch}`));
            expect(entry).toBeTruthy();
            let folder = entry!.split(/\r?\n/)[0].slice('worktree '.length);
            let isOne = child.title == 'Agent one';
            expect(fs.readFileSync(path.join(folder, isOne ? 'agent-one.txt' : 'agent-two.txt'), 'utf8')).toBe(isOne ? 'from one' : 'from two');
            expect(fs.existsSync(path.join(folder, isOne ? 'agent-two.txt' : 'agent-one.txt'))).toBe(false);
        }
        expect(fs.readFileSync(path.join(fixture.folder, 'sample.txt'), 'utf8')).toBe('committed\n');
        expect(fs.existsSync(path.join(fixture.folder, 'agent-one.txt'))).toBe(false);
        expect(fs.existsSync(path.join(fixture.folder, 'agent-two.txt'))).toBe(false);
        await openChat(llm, parent);
        await setMode(llm, 'auto');
        await setScenarios([turn('cancel isolated request', [
            { name: 'session_start', arguments: childArgs('Cancelled agent', 'must not run') }
        ], 'This must not be reached.')]);
        await send(llm, 'cancel isolated request');
        let pending = llm.locator('.llma-tool-call-bubble').filter({ hasText: 'Cancelled agent' }).locator('.llma-tool-approval');
        await expect(pending).toBeVisible();
        await llm.locator('#llma-stop-btn').click();
        await expect(llm.locator('#llma-stop-btn')).toBeHidden();
        let afterCancel = ((await api(llm, 'LLMAssistantGetThreads')).threads as any[]).filter(thread => thread.parentThreadId == parent);
        expect(afterCancel).toHaveLength(2);
        expect(git(fixture.folder, 'worktree', 'list', '--porcelain').split(/\r?\n\r?\n/)).toHaveLength(3);
    }
    finally {
        await resetSessionTools(llm);
        await resetCodeTools(llm);
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: fixture.id });
        cleanFixture(fixture);
    }
});
