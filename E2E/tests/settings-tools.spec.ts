import { test, expect } from './fixtures';

test.beforeEach(async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="tools"]').click();
    await expect(llm.locator('#llma-tool-list [data-tool-id="file_read"].llma-tool-list-item')).toBeVisible();
});

test('search and status filters leave tool access and full descriptions intact', async ({ llm }) => {
    let search = llm.locator('#llma-tool-search');
    let status = llm.locator('#llma-tool-status');
    let rows = llm.locator('.llma-tool-list-item:visible');
    let count = await rows.count();
    await search.fill('HTTP_REQUEST');
    await expect(rows).toHaveCount(1);
    await expect(rows).toContainText('External access');
    await expect(rows.locator('.llma-scope-badge')).toBeVisible();
    let description = rows.locator('.llma-tool-list-desc');
    await expect(description).toBeHidden();
    await rows.locator('summary').press('Enter');
    await expect(description).toBeVisible();
    let enabled = await rows.locator('.llma-tool-enable').isChecked();
    await status.selectOption(enabled ? 'disabled' : 'enabled');
    await expect(rows).toHaveCount(0);
    await expect(llm.locator('#llma-tool-results')).toContainText('No matching tools');
    await status.selectOption(enabled ? 'enabled' : 'disabled');
    await expect(rows.locator('.llma-tool-enable')).toBeChecked({ checked: enabled });
    await status.selectOption('');
    await search.clear();
    await expect(rows).toHaveCount(count);
});

test('switching tools prompts only for an edited draft and lets the user keep it', async ({ llm }) => {
    let edit = llm.locator('.llma-tool-list-item[data-tool-id="file_read"] .llma-tool-edit');
    let create = llm.locator('#llma-create-tool-btn');
    await edit.click();
    await create.click();
    let name = llm.locator('#llma-tool-name');
    await expect(name).toBeEnabled();
    await name.fill('Draft tool');
    llm.once('dialog', dialog => dialog.dismiss());
    await edit.click();
    await expect(name).toHaveValue('Draft tool');
    llm.once('dialog', dialog => dialog.accept());
    await edit.click();
    await expect(llm.locator('#llma-tool-id')).toHaveValue('file_read');
    await llm.locator('#llma-tool-cancel').click();
    await expect(llm.locator('#llma-tool-editor')).toBeHidden();
});
