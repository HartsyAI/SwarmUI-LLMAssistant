import { test, expect } from './fixtures';

test('shared output paths are disclosed in the workspace picker and project editor', async ({ llm }) => {
    await llm.route('**/API/LLMAssistantGetWorkspaces', async route => {
        const response = await route.fetch();
        const body = await response.json();
        body.sharedOutputWorkspaces = true;
        body.workspaces = (body.workspaces || []).map((workspace: any) => ({ ...workspace, userOwned: false, shared: true }));
        await route.fulfill({ response, json: body });
    });
    try {
        await llm.reload();
        await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
        await llm.locator('label[for="llma-mode-code"]').click();
        await expect(llm.locator('#llma-workspace-select option[value="user:default"]')).toContainText('shared folder');
        await expect(llm.locator('.llma-code-tabs').locator('..').locator('.llma-shared-output-warning')).toContainText('shared between Code users');
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await expect(llm.locator('.llma-project-actions + .llma-shared-output-warning')).toContainText('Do not treat their files as private');
        await llm.locator('.llma-project-create').click();
        await expect(llm.locator('dialog.llma-folder-dialog .llma-shared-output-warning')).toBeVisible();
        await expect(llm.locator('dialog.llma-folder-dialog').getByText('default (shared folder)')).toBeVisible();
    } finally { await llm.unroute('**/API/LLMAssistantGetWorkspaces'); }
});
