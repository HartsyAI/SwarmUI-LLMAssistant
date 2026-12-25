import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeToolsGlobally, resetCodeTools, enableSessionTools, resetSessionTools, CODE } from './fixtures';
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
            await expect(dialog).toContainText('Other project folders remain shared');
            await expect(dialog).toContainText('shell execution permission');
            if (!index) await llm.screenshot({ path: testInfo.outputPath('worktree-dialog.png') });
            await dialog.getByRole('button', { name: 'Create worktree' }).click();
            await expect(dialog).toHaveCount(0);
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
        await inspection.getByRole('button', { name: 'Inspect managed worktrees' }).click();
        await expect(inspection.locator('.llma-worktree-results')).toContainText('may be in use or unbound');
        await expect(inspection.locator('.llma-worktree-results')).toContainText(branches[0]);
        await expect(inspection.locator('.llma-worktree-results')).toContainText(branches[1]);
        await llm.screenshot({ path: testInfo.outputPath('worktree-inspection.png') });
        await inspection.getByRole('button', { name: 'Close' }).click();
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
                { name: 'session_start', arguments: childArgs('Agent one', 'child task one') },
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
