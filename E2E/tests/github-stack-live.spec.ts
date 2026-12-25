import { test, expect, api, reopen } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

// Opt-in only: this creates a private GitHub repository and leaves it for the owner to review.
// Never run with a reporter or instrumentation that records page inputs or HTTP request bodies.
test.use({ trace: 'off', video: 'off', screenshot: 'off' });
test.setTimeout(240_000);

test('links existing PRs in a disposable private GitHub repository', async ({ llm }) => {
    test.skip(process.env.LLMA_GITHUB_LIVE_TEST != '1', 'Set LLMA_GITHUB_LIVE_TEST=1 for this explicit live test.');
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let token: string;
    try { token = execFileSync('gh', ['auth', 'token'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim(); }
    catch { throw new Error('Could not obtain a GitHub token for this test; details withheld.'); }
    if (!token) throw new Error('No GitHub token is available for this test.');
    let folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-live-stack-'));
    let suffix = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
    let name = `llma-stack-ui-test-${suffix}`;
    let rootId = '';
    // GH_TOKEN is inherited only by these short-lived processes; it never appears in command arguments.
    let childEnv: NodeJS.ProcessEnv = { ...process.env, GH_TOKEN: token, GIT_TERMINAL_PROMPT: '0', GIT_CONFIG_NOSYSTEM: '1',
        GIT_CONFIG_GLOBAL: path.join(folder, 'empty-git-config') };
    fs.writeFileSync(childEnv.GIT_CONFIG_GLOBAL!, '');
    function command(binary: string, args: string[]) {
        try {
            return execFileSync(binary, args, { cwd: folder, env: childEnv, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
        }
        catch {
            // GitHub and Git error output is untrusted and may contain authorization material.
            throw new Error(`${binary} operation failed; details withheld.`);
        }
    }
    function git(...args: string[]) { return command('git', args); }
    function gh(...args: string[]) { return command('gh', args); }
    try {
        let owner = gh('api', 'user', '--jq', '.login');
        if (!/^[A-Za-z0-9-]+$/.test(owner)) throw new Error('Invalid GitHub account name.');
        let repo = `${owner}/${name}`;
        git('init', '-q', '-b', 'main');
        git('config', 'user.name', 'LLMA test');
        git('config', 'user.email', 'llma-test@example.invalid');
        git('config', 'core.autocrlf', 'false');
        git('config', 'commit.gpgsign', 'false');
        let hooks = path.join(folder, '.git', 'disabled-test-hooks');
        fs.mkdirSync(hooks);
        git('config', 'core.hooksPath', hooks);
        fs.writeFileSync(path.join(folder, 'README.md'), 'Disposable LLMAssistant stack test.\n');
        git('add', 'README.md');
        git('commit', '-q', '-m', 'Base');
        gh('repo', 'create', name, '--private');
        // Report only the repository name. The private repository is deliberately not deleted automatically.
        console.log(`Private test repository retained: https://github.com/${repo}`);
        if (gh('api', `repos/${repo}`, '--jq', '.private') != 'true') throw new Error('The test repository was not private.');
        git('remote', 'add', 'origin', `https://github.com/${repo}.git`);
        let push = (...branches: string[]) => git('-c', 'credential.helper=', '-c', 'credential.helper=!gh auth git-credential', 'push', 'origin', ...branches);
        push('main');
        git('switch', '-q', '-c', 'feature/one');
        fs.writeFileSync(path.join(folder, 'one.txt'), 'First layer.\n');
        git('add', 'one.txt');
        git('commit', '-q', '-m', 'First layer');
        git('switch', '-q', '-c', 'feature/two');
        fs.writeFileSync(path.join(folder, 'two.txt'), 'Second layer.\n');
        git('add', 'two.txt');
        git('commit', '-q', '-m', 'Second layer');
        push('feature/one', 'feature/two');
        git('switch', '-q', 'main');
        gh('pr', 'create', '--repo', repo, '--base', 'main', '--head', 'feature/one', '--title', 'First test layer', '--body', 'Disposable test.');
        gh('pr', 'create', '--repo', repo, '--base', 'feature/one', '--head', 'feature/two', '--title', 'Second test layer', '--body', 'Disposable test.');
        let one = gh('pr', 'view', 'feature/one', '--repo', repo, '--json', 'number', '--jq', '.number');
        let two = gh('pr', 'view', 'feature/two', '--repo', repo, '--json', 'number', '--jq', '.number');
        if (!/^[1-9][0-9]*$/.test(one) || !/^[1-9][0-9]*$/.test(two)) throw new Error('Could not identify the test pull requests.');
        let saved = await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: `live-stack-${suffix}`, path: folder, label: 'GitHub stack test' });
        expect(saved.success).toBe(true);
        rootId = saved.id;
        let workspaceId = `root:${rootId}`;
        let project = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: `GitHub stack ${suffix}`,
            members: [{ workspaceId, alias: 'repo' }] } });
        expect(project.success).toBe(true);
        let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'GitHub stack test', mode: 'code',
            projectId: project.project.id, expectedProjectRevision: project.project.revision, workspaceId });
        expect(created.success).toBe(true);
        let threadId = created.thread.id;
        if (!created.thread.scopeToken) {
            let current = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
            let bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspaceId, expectedCandidateScope: current.scopeCandidate });
            expect(bound.success).toBe(true);
        }
        await reopen(llm);
        if (!await llm.locator('#llma-mode-code').isChecked()) await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await llm.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
        await llm.getByRole('button', { name: 'PR stack', exact: true }).click();
        let dialog = llm.locator('dialog.llma-folder-dialog');
        await dialog.locator('[name="base"]').fill('main');
        await dialog.locator('[name="branches"]').fill('feature/one\nfeature/two');
        await dialog.getByRole('button', { name: 'Preview', exact: true }).click();
        let section = dialog.locator('.llma-stack-results section');
        await section.getByLabel('main ← feature/one PR number').fill(one);
        await section.getByLabel('feature/one ← feature/two PR number').fill(two);
        try { await section.getByLabel('GitHub token (used once)').fill(token); }
        catch { throw new Error('Could not enter the one-time token; details withheld.'); }
        let responsePromise = llm.waitForResponse(response => response.url().endsWith('/API/LLMAssistantLinkPullRequestStack'));
        let confirmation = '';
        llm.once('dialog', async prompt => { confirmation = prompt.message(); await prompt.accept(); });
        await section.getByRole('button', { name: 'Review and link PRs' }).click();
        let result: any;
        try { result = await (await responsePromise).json(); }
        catch { throw new Error('Could not read the GitHub linking result; details withheld.'); }
        await expect(section.getByRole('status')).toContainText('Pull requests linked on GitHub.');
        let tokenCleared = await section.getByLabel('GitHub token (used once)').evaluate(element => !(element as HTMLInputElement).value);
        expect(tokenCleared).toBe(true);
        expect(confirmation).toContain(`github.com/${repo}`);
        expect(confirmation).toContain(`#${one}: main`);
        expect(confirmation).toContain(`#${two}: feature/one`);
        if (!result.success || !Number.isInteger(result.stackNumber)) throw new Error('The UI could not confirm the stack.');
        let details = JSON.parse(gh('api', `repos/${repo}/stacks/${result.stackNumber}`, '-H', 'X-GitHub-Api-Version: 2026-03-10'));
        expect(details.pull_requests.map((pr: any) => String(pr.number))).toEqual([one, two]);
    }
    finally {
        token = '';
        delete childEnv.GH_TOKEN;
        try {
            let input = llm.locator('dialog .llma-stack-results input[type="password"]');
            if (await input.count()) await input.fill('');
        }
        catch { /* Never report page state that might contain a credential. */ }
        if (rootId) await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId });
        // Only remove the test-owned local directory, without following links; leave the private remote untouched.
        if (path.dirname(path.resolve(folder)) != path.resolve(os.tmpdir()) || !path.basename(folder).startsWith('llma-live-stack-')) throw new Error('Invalid test cleanup path.');
        function writable(directory: string) {
            for (let entry of fs.readdirSync(directory, { withFileTypes: true })) {
                let item = path.join(directory, entry.name);
                if (entry.isSymbolicLink()) continue;
                if (entry.isDirectory()) writable(item);
                else if (entry.isFile()) fs.chmodSync(item, 0o666);
            }
        }
        if (fs.existsSync(folder)) { writable(folder); fs.rmSync(folder, { recursive: true, force: true }); }
    }
});
