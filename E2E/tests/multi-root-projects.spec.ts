import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, toolResults, setMode, enableCodeToolsGlobally, resetCodeTools } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

test.setTimeout(180_000);

test('a project links two existing folders and creates a chat with its selected scope', async ({ llm }, testInfo) => {
    let suffix = Date.now().toString(36);
    let one = await api(llm, 'LLMAssistantCreateWorkspace', { name: `source-${suffix}` });
    let two = await api(llm, 'LLMAssistantCreateWorkspace', { name: `docs-${suffix}` });
    expect(one.success).toBe(true);
    expect(two.success).toBe(true);
    await enableCodeToolsGlobally(llm);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await llm.locator('#llma-thread-group-toggle').selectOption('projects');
    await llm.locator('.llma-project-create').click();
    let dialog = llm.locator('dialog.llma-folder-dialog');
    await dialog.locator('input[name="name"]').fill(`Multi ${suffix}`);
    await dialog.locator('label').filter({ hasText: `source-${suffix}` }).locator('input[type=checkbox]').check();
    await dialog.locator('label').filter({ hasText: `docs-${suffix}` }).locator('input[type=checkbox]').check();
    await llm.screenshot({ path: testInfo.outputPath('project-editor.png') });
    await dialog.getByRole('button', { name: 'Save project' }).click();
    await expect(dialog).toHaveCount(0);
    let projects = await api(llm, 'LLMAssistantGetProjects');
    let project = projects.projects.find((item: any) => item.name == `Multi ${suffix}`);
    expect(project.members.map((member: any) => member.workspaceId)).toEqual(expect.arrayContaining([one.id, two.id]));
    let section = llm.locator(`.llma-project-section[data-project-key="project:${project.id}"]`);
    await expect(section).toBeVisible();
    await section.locator('.llma-project-new').click();
    let selected = await llm.locator('#llma-workspace-select').inputValue();
    expect([one.id, two.id]).toContain(selected);
    await setScenarios([turn('project scope check', [], 'Project scope ready.')]);
    await send(llm, 'project scope check');
    await expect(lastAssistant(llm)).toContainText('Project scope ready.');
    let threads = await api(llm, 'LLMAssistantGetThreads');
    let created = threads.threads.find((thread: any) => thread.projectId == project.id);
    expect(created.workspace).toBe(selected);
    expect(created.projectRevision).toBe(project.revision);
    await expect(section.locator(`.llma-thread-item[data-id="${created.id}"]`)).toBeVisible();
    await llm.screenshot({ path: testInfo.outputPath('multi-root-sidebar.png') });
    await setMode(llm, 'ask');
    await setScenarios([turn('write to both folders', [
        { name: 'code_write', arguments: { workspaceId: one.id, path: 'source.txt', content: 'source content' } },
        { name: 'code_write', arguments: { workspaceId: two.id, path: 'docs.txt', content: 'docs content' } }
    ], 'Both folders updated.')]);
    await send(llm, 'write to both folders');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval.last()).toContainText(`source-${suffix}`);
    await llm.screenshot({ path: testInfo.outputPath('first-folder-approval.png') });
    await approval.last().locator('button[data-decision="allow"]').click();
    await expect(approval.last()).toContainText(`docs-${suffix}`);
    await approval.last().locator('button[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('Both folders updated.');
    let results = await toolResults();
    expect(results[0]).toMatchObject({ success: true, workspaceId: one.id, path: 'source.txt' });
    expect(results[1]).toMatchObject({ success: true, workspaceId: two.id, path: 'docs.txt' });
    await resetCodeTools(llm);
});

test('a project can inspect two existing GitHub checkouts independently', async ({ llm }) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'Requires shared workspace management.');
    let temp = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-git-project-'));
    let suffix = Date.now().toString(36);
    let ids = [`repo-a-${suffix}`, `repo-b-${suffix}`];
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools as any[];
    let gitTool = tools.find(item => item.id == 'code_git');
    try {
        for (let [index, id] of ids.entries()) {
            let folder = path.join(temp, id);
            fs.mkdirSync(folder);
            execFileSync('git', ['init', '-q'], { cwd: folder });
            execFileSync('git', ['remote', 'add', 'origin', `https://github.com/example/repository-${index}.git`], { cwd: folder });
            fs.writeFileSync(path.join(folder, `repository-${index}.txt`), `Repository ${index}`);
            expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: folder, label: id })).success).toBe(true);
        }
        expect((await api(llm, 'LLMAssistantSaveTool', { tool: { ...gitTool, enabled: true }, scope: 'shared' })).success).toBe(true);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await llm.locator('.llma-project-create').click();
        let dialog = llm.locator('dialog.llma-folder-dialog');
        await dialog.locator('input[name="name"]').fill(`Git ${suffix}`);
        for (let id of ids) await dialog.locator('label').filter({ hasText: id }).locator('input[type=checkbox]').check();
        await dialog.getByRole('button', { name: 'Save project' }).click();
        await expect(dialog).toHaveCount(0);
        let project = (await api(llm, 'LLMAssistantGetProjects')).projects.find((item: any) => item.name == `Git ${suffix}`);
        await llm.locator(`.llma-project-section[data-project-key="project:${project.id}"] .llma-project-new`).click();
        await setMode(llm, 'ask');
        await setScenarios([turn('inspect both repositories', ids.map(id => ({ name: 'code_git', arguments: { workspaceId: `root:${id}`, action: 'status' } })), 'Repositories inspected.')]);
        llm.once('dialog', async confirmation => {
            expect(confirmation.message()).toContain('Authorized folders');
            await confirmation.accept();
        });
        await send(llm, 'inspect both repositories');
        await expect(lastAssistant(llm)).toContainText('Repositories inspected.');
        let results = await toolResults();
        expect(results[0]).toMatchObject({ success: true, workspaceId: `root:${ids[0]}` });
        expect(results[1]).toMatchObject({ success: true, workspaceId: `root:${ids[1]}` });
        expect(JSON.stringify(results[0])).toContain('repository-0.txt');
        expect(JSON.stringify(results[1])).toContain('repository-1.txt');
    }
    finally {
        if (gitTool) await api(llm, 'LLMAssistantSaveTool', { tool: gitTool, scope: 'shared' });
        for (let id of ids) await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(temp, { recursive: true, force: true });
    }
});
