import { test, expect, api, reopen } from './fixtures';

test('personal settings do not offer shared edits when shared write permission is absent', async ({ llm }) => {
    for (let routeName of ['GetAssistants', 'GetTools', 'GetImageDefaults', 'GetContextProfile']) {
        await llm.route('**/API/LLMAssistant' + routeName, async route => {
            let response = await route.fetch();
            await route.fulfill({ response, json: { ...await response.json(), canWriteShared: false } });
        });
    }
    await reopen(llm);
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-reset-area > summary').click();
    await expect(llm.locator('#llma-settings-reset')).toBeVisible();
    await expect(llm.locator('#llma-settings-reset-shared')).toBeHidden();
    await llm.locator('.llma-modal-tab[data-tab="images"]').click();
    await expect(llm.locator('#llma-s-image-default-model')).toBeEnabled();
    await expect(llm.locator('#llma-s-image-batch-max')).toBeDisabled();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.locator('#llma-create-asst-btn').click();
    await expect(llm.locator('#llma-asst-scope-shared')).toBeHidden();
});

test('personal reset waits for the last submitted cost change', async ({ llm }) => {
    let routeName = '**/API/LLMAssistantSaveUsageSettings';
    let release!: () => void;
    let blocked = new Promise<void>(resolve => release = resolve);
    let finished: string[] = [];
    await llm.route(routeName, async route => {
        await blocked;
        finished.push('costs');
        let { prices, currency, budget } = route.request().postDataJSON();
        await route.fulfill({ json: { success: true, usage: { prices, currency, budget } } });
    });
    await llm.route('**/API/LLMAssistantResetSettings', async route => {
        finished.push('reset');
        await route.fulfill({ json: { success: true } });
    });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="usage"]').click();
    await llm.locator('#llma-usage-costs summary').click();
    let sent = llm.waitForRequest(routeName);
    try {
        await llm.locator('#llma-usage-budget-daily').fill('18');
        await llm.locator('#llma-usage-save').click();
        await sent;
        await llm.locator('.llma-modal-tab[data-tab="general"]').click();
        await llm.locator('.llma-reset-area > summary').click();
        llm.once('dialog', dialog => dialog.accept());
        await llm.locator('#llma-settings-reset').click();
    }
    finally {
        release();
    }
    await expect.poll(() => finished).toEqual(['costs', 'reset']);
});

test('refresh keeps image drafts, and retry only submits the settings that failed', async ({ llm }) => {
    let before = await api(llm, 'LLMAssistantGetImageDefaults');
    await llm.locator('#llma-settings-btn').click();
    let tokens = llm.locator('#llma-s-max-tokens');
    let original = Number(await tokens.inputValue());
    let target = original == 1876 ? 1899 : 1876;
    let model = before.personalDefaultModel == 'e2e-mystery.safetensors' ? '' : 'e2e-mystery.safetensors';
    let count = before.maxImages == 7 ? 8 : 7;
    let writes = 0;
    llm.on('request', request => {
        if (request.url().endsWith('/API/LLMAssistantSaveSettings')) writes++;
    });
    try {
        await tokens.fill(String(target));
        await llm.locator('.llma-modal-tab[data-tab="images"]').click();
        let select = llm.locator('#llma-s-image-default-model');
        await select.selectOption(model);
        await llm.locator('#llma-s-image-batch-max').fill(String(count));
        let status = llm.locator('#llma-preferences-status');
        await expect(status).toContainText('server limit');
        let refresh = llm.waitForResponse('**/API/LLMAssistantListImageModels');
        await llm.locator('#llma-reload-image-models').click();
        await refresh;
        await expect(llm.locator('#llma-reload-image-models')).toBeEnabled();
        await expect(select).toHaveValue(model);
        await llm.route('**/API/LLMAssistantSetImageDefaults', route => route.fulfill({
            json: { success: false, error: 'Image default refused' }
        }), { times: 1 });
        let save = llm.locator('#llma-settings-save');
        await save.click();
        await expect(status).toHaveText('Saved preferences. Could not save Image generation.');
        await expect(select).toHaveValue(model);
        expect((await api(llm, 'LLMAssistantGetSettings')).settings.parameters.maxTokens).toBe(target);
        expect((await api(llm, 'LLMAssistantGetImageDefaults')).maxImages).toBe(before.maxImages);
        await save.click();
        await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
        expect(writes).toBe(1);
        expect(await api(llm, 'LLMAssistantGetImageDefaults')).toMatchObject({
            maxImages: count, personalDefaultModel: model
        });
    }
    finally {
        await api(llm, 'LLMAssistantSetImageDefaults', {
            defaultModel: before.personalDefaultModel || '', maxImages: before.maxImages
        });
        await api(llm, 'LLMAssistantSaveSettings', { settings: { parameters: { maxTokens: original } } });
    }
});

test('a failed refresh of defaults clears the previous visit and can be retried', async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="images"]').click();
    let model = llm.locator('#llma-s-image-default-model');
    let max = llm.locator('#llma-s-image-batch-max');
    await expect(model).toBeEnabled();
    let count = await max.inputValue();
    await llm.locator('#llma-settings-close').click();
    await llm.route('**/API/LLMAssistantGetImageDefaults', route => route.fulfill({
        json: { success: false, error: 'Could not get defaults' }
    }), { times: 1 });
    await llm.locator('#llma-settings-btn').click();
    await expect(llm.locator('.llma-toast').filter({ hasText: 'Select Refresh model list' })).toBeVisible();
    await expect(model).toBeDisabled();
    await expect(model.locator('option')).toHaveCount(0);
    await expect(max).toHaveValue('');
    await llm.locator('#llma-reload-image-models').click();
    await expect(model).toBeEnabled();
    await expect(max).toHaveValue(count);
});
