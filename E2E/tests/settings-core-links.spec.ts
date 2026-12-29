import { test, expect, openTab } from './fixtures';
import type { Page } from '@playwright/test';

async function openGeneral(page: Page) {
    await page.locator('#llma-settings-btn').click();
    await page.locator('.llma-modal-tab[data-tab="general"]').click();
    return page.locator('#llma-core-settings-links');
}

test('General opens native SwarmUI settings and honors the discard prompt', async ({ llm }) => {
    let links = await openGeneral(llm);
    let keys = links.locator('[data-destination="api-keys"]');
    await llm.locator('#llma-s-max-tokens').fill('1763');
    let confirmation = '';
    llm.once('dialog', async dialog => {
        confirmation = dialog.message();
        await dialog.dismiss();
    });
    await keys.click();
    expect(confirmation).toMatch(/discard unsaved changes/i);
    await expect(llm.locator('#llma-s-max-tokens')).toHaveValue('1763');
    await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
    await expect(llm.locator('#user_tab')).toBeHidden();
    llm.once('dialog', dialog => dialog.accept());
    await keys.click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    await expect(llm.locator('#user-info #api_keys_table')).toBeVisible();

    await openTab(llm);
    links = await openGeneral(llm);
    await links.locator('[data-destination="backends"]').click();
    await expect(llm.locator('#Settings-Backends')).toBeVisible();
    await openTab(llm);
    links = await openGeneral(llm);
    await links.locator('[data-destination="appearance"]').click();
    await expect(llm.locator('#Settings-User [id="usersettings_ui.theme"]')).toBeVisible();
});

test('native settings links respect core permissions when opened and again when clicked', async ({ llm }) => {
    await llm.evaluate(() => {
        let permissions = (window as any).permissions;
        let check = permissions.hasPermission.bind(permissions);
        permissions.hasPermission = (key: string) => key !== 'view_backends_list' && check(key);
    });
    let links = await openGeneral(llm);
    await expect(links.locator('[data-destination="backends"]')).toHaveCount(0);
    let keys = links.locator('[data-destination="api-keys"]');
    await expect(keys).toBeVisible();
    await llm.evaluate(() => {
        let permissions = (window as any).permissions;
        let check = permissions.hasPermission.bind(permissions);
        permissions.hasPermission = (key: string) => key !== 'edit_user_settings' && check(key);
    });
    await keys.click();
    await expect(links).toBeHidden();
    await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
    await expect(llm.locator('#user_tab')).toBeHidden();
});
