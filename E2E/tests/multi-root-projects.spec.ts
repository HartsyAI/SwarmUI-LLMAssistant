import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn } from './fixtures';

test.setTimeout(180_000);

test('a project links two existing folders and creates a chat with its selected scope', async ({ llm }, testInfo) => {
    let suffix = Date.now().toString(36);
    let one = await api(llm, 'LLMAssistantCreateWorkspace', { name: `source-${suffix}` });
    let two = await api(llm, 'LLMAssistantCreateWorkspace', { name: `docs-${suffix}` });
    expect(one.success).toBe(true);
    expect(two.success).toBe(true);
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
});
