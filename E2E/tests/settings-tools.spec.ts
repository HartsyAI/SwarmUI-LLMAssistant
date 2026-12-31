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

const GET_CONFIG = '**/API/LLMAssistantGetToolConfig';
const SAVE_CONFIG = '**/API/LLMAssistantSetToolConfig';
const SAVE_TOOL = '**/API/LLMAssistantSaveTool';
const editHttp = '.llma-tool-list-item[data-tool-id="http_request"] .llma-tool-edit';

test('unavailable configuration is read-only and never cleared by a tool save', async ({ llm }) => {
    let release!: () => void;
    let hold = new Promise<void>(resolve => { release = resolve; });
    let writes = 0;
    await llm.route(GET_CONFIG, async route => {
        await hold;
        await route.fulfill({ json: { success: false } });
    });
    await llm.route(SAVE_TOOL, route => route.fulfill({ json: { success: true } }));
    await llm.route(SAVE_CONFIG, route => {
        writes++;
        return route.fulfill({ json: { success: true } });
    });
    let limit = llm.locator('#llma-config-rate-limit');
    try {
        await llm.locator(editHttp).click();
        await expect(limit).toBeDisabled();
    }
    finally {
        release();
    }
    await expect(llm.locator('.llma-toast.error')).toContainText('Could not load tool configuration');
    await expect(limit).toBeDisabled();
    await llm.locator('#llma-tool-description').fill('Updated description');
    await llm.locator('#llma-tool-save').click();
    await expect(llm.locator('#llma-tool-editor')).toBeHidden();
    expect(writes).toBe(0);
});

test('a delayed save preserves submission order and later edits across editor sessions', async ({ llm }) => {
    let edit = llm.locator('.llma-tool-list-item[data-tool-id="generate_image"] .llma-tool-edit');
    let preset = llm.locator('#llma-config-default-preset');
    let limit = llm.locator('#llma-config-rate-limit');
    let release!: () => void;
    let hold = new Promise<void>(resolve => { release = resolve; });
    let finish!: () => void;
    let secondSave = new Promise<void>(resolve => { finish = resolve; });
    let persisted = { defaultPreset: 'Original', rateLimitPerHour: 7 };
    let definitions: boolean[] = [];
    await llm.route('**/API/LLMAssistantGetTools', async route => {
        let response = await route.fetch();
        let catalog = await response.json();
        if (definitions.length) catalog.tools.find((tool: any) => tool.id == 'generate_image').enabled = definitions.at(-1);
        await route.fulfill({ response, json: catalog });
    });
    let writes: (typeof persisted)[] = [];
    await llm.route('**/API/LLMAssistantGetImagePresets', route => route.fulfill({
        json: { success: true, presets: [{ title: 'Original' }, { title: 'Updated' }] }
    }));
    await llm.route(GET_CONFIG, route => route.fulfill({ json: { success: true, config: persisted } }));
    await llm.route(SAVE_TOOL, async route => {
        await hold;
        definitions.push(JSON.parse(route.request().postDataJSON().tool).enabled);
        await route.fulfill({ json: { success: true } });
    });
    await llm.route(SAVE_CONFIG, async route => {
        persisted = JSON.parse(route.request().postDataJSON().config);
        writes.push(persisted);
        if (writes.length == 2) await secondSave;
        return route.fulfill({ json: { success: true } });
    });
    try {
        await edit.click();
        await llm.locator('#llma-tool-description').fill('Updated description');
        await llm.locator('#llma-tool-enabled').uncheck();
        await preset.selectOption('Updated');
        await limit.fill('15');
        let started = llm.waitForRequest(SAVE_TOOL);
        await llm.locator('#llma-tool-save').click();
        await started;
        await expect(edit).toBeDisabled();
        expect(writes).toEqual([]);
    }
    finally {
        release();
    }
    try {
        await expect(edit).toBeEnabled();
        await edit.click();
        await expect(llm.locator('#llma-tool-enabled')).not.toBeChecked();
        await llm.locator('#llma-tool-description').fill('Second description');
        await expect(preset).toHaveValue('Updated');
        await expect(limit).toHaveValue('15');
        await limit.fill('28');
        await llm.locator('#llma-tool-save').click();
        await expect.poll(() => writes).toEqual([
            { defaultPreset: 'Updated', rateLimitPerHour: 15 },
            { defaultPreset: 'Updated', rateLimitPerHour: 28 }
        ]);
        await expect(llm.locator('#llma-tool-save')).toBeDisabled();
        expect(definitions).toEqual([false, false]);
        await limit.fill('32');
    }
    finally {
        finish();
    }
    await expect(llm.locator('#llma-tool-save')).toBeEnabled();
    await expect(llm.locator('#llma-tool-editor')).toBeVisible();
    await expect(limit).toHaveValue('32');
    llm.once('dialog', dialog => dialog.accept());
    await edit.click();
    await expect(preset).toHaveValue('Updated');
    await expect(limit).toHaveValue('28');
});

test('failed account config remains editable and retry skips the saved tool definition', async ({ llm }) => {
    let definitions = 0;
    let attempts = 0;
    await llm.route(GET_CONFIG, route => route.fulfill({ json: { success: true, config: {} } }));
    await llm.route(SAVE_TOOL, route => {
        definitions++;
        return route.fulfill({ json: { success: true } });
    });
    await llm.route(SAVE_CONFIG, route => route.fulfill({ json: { success: ++attempts > 1 } }));
    await llm.locator(editHttp).click();
    await llm.locator('#llma-tool-description').fill('Updated description');
    await llm.locator('#llma-config-rate-limit').fill('0');
    await llm.locator('#llma-tool-save').click();
    await expect(llm.locator('.llma-toast.error')).toContainText('configuration was not saved');
    await expect(llm.locator('#llma-config-rate-limit')).toHaveValue('0');
    await llm.locator('#llma-tool-save').click();
    await expect(llm.locator('#llma-tool-editor')).toBeHidden();
    expect(definitions).toBe(1);
    expect(attempts).toBe(2);
});

test('a saved assistant preset stays selected while its catalog loads or fails', async ({ llm }) => {
    let available = true;
    await llm.route('**/API/LLMAssistantGetImagePresets', route => route.fulfill({
        json: available ? { success: true, presets: [{ title: 'Saved' }, { title: 'Other' }] } : { success: false }
    }));
    for (available of [true, false]) {
        let values = await llm.evaluate(`(async () => {
            let select = document.createElement('select');
            let loading = llmaPopulateAssistantPresetSelect(select, 'Saved');
            let initial = select.value;
            await loading;
            return [initial, select.value, [...select.options].filter(o => o.value == 'Saved').length];
        })()`);
        expect(values).toEqual(['Saved', 'Saved', 1]);
    }
});
