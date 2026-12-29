import { test, expect, openTab } from './fixtures';

test('settings buttons wait for the saved preferences and open on the first click', async ({ llm }) => {
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let path = '**/API/LLMAssistantGetSettings';
    await llm.route(path, async route => {
        await gate;
        await route.continue();
    }, { times: 1 });
    let gear = llm.locator('#llma-settings-btn');
    let quick = llm.locator('#llma-params-btn');
    try {
        let request = llm.waitForRequest(path);
        await llm.reload();
        await openTab(llm);
        await request;
        for (let button of [gear, quick]) {
            await expect(button).toBeVisible();
            await expect(button).toBeDisabled();
        }
    } finally {
        release();
    }
    await expect(quick).toBeEnabled({ timeout: 30_000 });
    await quick.click();
    await expect(llm.locator('#llma-params-popover')).toBeVisible();
    await quick.click();
    await gear.click();
    await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
    await expect(llm.locator('#llma-s-max-tokens')).toBeVisible();
});
