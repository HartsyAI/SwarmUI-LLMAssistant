import { test, expect, reopen } from './fixtures';

// Generate only requested rows of a million-entry library, with the real remote fixture alongside it.
test('local model search keeps the picker bounded and restores off-page selections', async ({ llm }) => {
    let row = (i: number) => ({ id: 'local-' + i + '.gguf', name: 'local-' + i, provider: 'hartsy-local', backend_id: 42 });
    let offsets: number[] = [];
    let scanning = false;
    await llm.route('**/API/LLMAssistantGetModels', async route => {
        let args = route.request().postDataJSON();
        let offset = args.localOffset || 0;
        let models = args.search ? [row(999999)] : Array.from({ length: args.localLimit }, (_, i) => row(offset + i));
        if (!args.localOnly) {
            let response = await route.fetch();
            models.push(...(await response.json()).models);
        }
        for (let id of [args.selected, args.compare]) {
            if (!scanning && id?.startsWith('local-') && !models.some(m => m.id == id)) {
                models.push(row(parseInt(id.slice(6))));
            }
        }
        if (args.localOnly && !args.search) {
            offsets.push(offset);
        }
        await route.fulfill({ json: { success: true, models, warnings: [], scanning, nextLocalOffset: args.search || offset >= 999900 ? -1 : offset + args.localLimit } });
    });
    await reopen(llm);
    let picker = llm.locator('#llma-model-select');
    await expect(picker.locator('option')).toHaveCount(102);
    await llm.locator('#llma-model-select-wrap .select2-selection').first().click();
    let results = llm.locator('.llma-select2-dropdown .select2-results__options').first();
    await expect(results).toContainText('mock-model');
    await results.evaluate(el => { el.scrollTop = el.scrollHeight; });
    await expect(results).toContainText('local-150');
    expect(offsets.slice(0, 2)).toEqual([0, 100]);
    await llm.locator('.llma-select2-dropdown .select2-search__field').fill('999999');
    await results.getByText('local-999999', { exact: true }).click();
    await expect(picker).toHaveValue('local-999999.gguf');
    // A saved selection beyond the scanned prefix must not silently change to the first result.
    scanning = true;
    await llm.locator('#llma-model-refresh').click();
    await expect(llm.locator('#llma-model-refresh')).not.toHaveClass(/spinning/);
    await expect(picker).toHaveValue('local-999999.gguf');
    await expect(picker.locator('option:checked')).toBeDisabled();
    scanning = false;
    await expect(picker.locator('option:checked')).toBeEnabled();
    await expect(picker).toHaveValue('local-999999.gguf');
    await expect(picker.locator('option')).toHaveCount(103);
});
