import { test, expect, api, enableCodeToolsGlobally, resetCodeTools, reopen, setMode, send, lastAssistant, setScenarios, turn, toolResults } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

test('git status identifies an ancestor repository in chat', async ({ llm }, testInfo) => {
    let permissions = await api(llm, 'LLMAssistantGetWorkspaces');
    test.skip(!permissions.canManageRoots || !permissions.canUseCode, 'Requires workspace admin and code permissions.');
    let repo = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-ancestor-'));
    let workspace = path.join(repo, 'project');
    let id = '';
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools as any[];
    let gitTool = tools.find(t => t.id === 'code_git');
    try {
        fs.mkdirSync(workspace);
        execFileSync('git', ['init', '-q'], { cwd: repo });
        await enableCodeToolsGlobally(llm);
        expect((await api(llm, 'LLMAssistantSaveTool', { tool: { ...gitTool, enabled: true }, scope: 'shared' })).success).toBe(true);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        let picker = llm.locator('#llma-workspace-select');
        await picker.selectOption('__open__');
        let dialog = llm.getByRole('dialog', { name: 'Open existing folder' });
        await dialog.locator('[name=path]').fill(workspace);
        await dialog.locator('[name=label]').fill('Nested project');
        await dialog.getByRole('checkbox').check();
        await dialog.getByRole('button', { name: 'Share and open' }).click();
        await expect(picker).toHaveValue(/^root:/);
        id = (await picker.inputValue()).slice(5);
        await setMode(llm, 'ask');
        await setScenarios([turn('inspect repository', [{ name: 'code_git', arguments: { action: 'status' } }], 'Inspected.')]);
        llm.once('dialog', async confirmation => {
            expect(confirmation.message()).toContain('Confirm the current workspace');
            expect(confirmation.message()).toContain('root:' + id);
            await confirmation.accept();
        });
        await send(llm, 'inspect repository');
        await expect(lastAssistant(llm)).toContainText('Inspected.');
        let [result] = await toolResults();
        let expectedRoot = execFileSync('git', ['rev-parse', '--show-toplevel'], { cwd: repo, encoding: 'utf8' }).trimEnd();
        expect(result.repositoryRoot).toBe(expectedRoot);
        expect(result.workspacePrefix).toBe('project');
        expect(result.warning).toContain('ancestor repository');
        let group = llm.locator('.llma-tool-group').last();
        await group.locator('.llma-tool-group-head').click();
        await expect(group.locator('.llma-tool-result-filecontent')).toContainText('ancestor repository');
        await llm.screenshot({ path: testInfo.outputPath('ancestor-warning.png') });
    }
    finally {
        if (id) await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        await api(llm, 'LLMAssistantSaveTool', { tool: gitTool, scope: 'shared' });
        await resetCodeTools(llm);
        fs.rmSync(repo, { recursive: true, force: true });
    }
});
