import { test, expect, reopen } from './fixtures';

test('enabling compare discloses the automatically selected second model route before sending', async ({ llm }) => {
    await llm.evaluate(() => {
        let state = (0, eval)('LLMAState');
        (window as any).llmaToggleCompareMode(false, { silent: true });
        state.compareModelB = null;
        state.currentModel = 'local.gguf';
        state.availableModels = [
            { id: 'local.gguf', name: 'Local', provider: 'hartsy-local', backend_id: 1 },
            { id: 'remote', name: 'Remote', provider: 'openai', backend_id: 2, metadata: { endpoint: 'network' } }
        ];
        (window as any).llmaUpdateModelChip();
    });
    let toggle = llm.locator('#llma-compare-toggle');
    let destination = llm.locator('#llma-model-destination');
    await expect(destination).toHaveText('Local model');
    await toggle.click();
    await expect(llm.locator('#llma-model-select-b')).toHaveValue('remote');
    await expect(destination).toHaveText('Local model + Network API');
    await expect(llm.locator('#llma-model-chip-text')).toHaveText('local vs remote');
    await toggle.click();
    await expect(destination).toHaveText('Local model');
});

test('restoring a conversation maps both secondary GGUF shard ids to one local model', async ({ llm }) => {
    const part = (index: number) => 'tiny-0000' + index + '-of-00003.gguf';
    await llm.route('**/API/LLMAssistantGetModels', async route => {
        let args = route.request().postDataJSON();
        let models = args.localOnly ? [] : (await (await route.fetch()).json()).models;
        models.push({
            id: part(1), name: 'tiny', provider: 'hartsy-local', backend_id: 42,
            gguf_parts: [part(1), part(2), part(3)], metadata: { devices: 'cuda:0,cpu' }
        });
        await route.fulfill({ json: {
            success: true, models, warnings: [], scanning: false, nextLocalOffset: -1
        } });
    });
    await reopen(llm);
    await llm.evaluate(ids => {
        let state = (0, eval)('LLMAState');
        state.activeThreadId = null;
        state.messages = [{ id: 'question', role: 'user' }];
        state.allNodes = ids.map((model, lane) => ({
            id: 'reply-' + lane, role: 'assistant', content: 'test', groupId: 'question', lane,
            meta: { model, backendId: 42, device: lane ? 'cpu' : 'cuda:0' }
        }));
        (window as any).llmaRenderCompareGroupHistory('question');
        (window as any).llmaRestoreCompareFromThread();
    }, [part(2), part(3)]);
    for (let selector of ['#llma-model-select', '#llma-model-select-b']) {
        const picker = llm.locator(selector);
        await expect(picker).toHaveValue(part(1));
        await expect(picker.locator('option[value^="tiny-"]')).toHaveCount(1);
        await expect(picker.locator('option:checked')).toBeEnabled();
    }
    const lanes = llm.locator('#llma-messages .llma-compare-device-sel');
    await expect(lanes).toHaveCount(2);
    await expect(lanes.first()).toHaveValue('42|cuda:0');
    await expect(lanes.last()).toHaveValue('42|cpu');
    await expect(lanes.last()).toHaveAttribute('data-model', part(1));
    await llm.locator('[data-msg-id="reply-1"]').getByText('Keep this one', { exact: true }).dispatchEvent('click');
    await expect.poll(() => llm.evaluate(() => {
        const state = (0, eval)('LLMAState');
        return [state.compareMode, state.currentModel, state.allNodes[1].meta.model];
    })).toEqual([false, part(1), part(3)]);
    await expect(llm.locator('#llma-model-select')).toHaveValue(part(1));
    // An exact remote id still wins over a local alias.
    expect(await llm.evaluate(legacy => {
        const state = (0, eval)('LLMAState');
        const remote = { provider: 'openai', id: legacy };
        return (0, eval)('llmaCanonicalModelId')(legacy, [...state.availableModels, remote]);
    }, part(2))).toEqual(part(2));
});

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
        // First-page names only gain capabilities when explicitly requested as lane selections.
        for (let model of models) {
            if (model.id == args.selected || model.id == args.compare) {
                Object.assign(model, { metadata: { video: 'true' } });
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
    let b = llm.locator('#llma-model-select-b');
    let restore = (first: number) => llm.evaluate(first => {
        let state = (0, eval)('LLMAState');
        state.messages = [{ id: 'question', role: 'user' }];
        state.allNodes = [0, 1].map(lane => ({
            role: 'assistant', groupId: 'question', lane, meta: { model: 'local-' + (first + lane) + '.gguf' }
        }));
        (window as any).llmaRestoreCompareFromThread();
    }, first);
    // Both names are already visible. Their capabilities still need to be fetched.
    await restore(20);
    await expect(picker).toHaveValue('local-20.gguf');
    await expect(b).toHaveValue('local-21.gguf');
    await expect.poll(() => llm.evaluate(() => {
        let state = (0, eval)('LLMAState');
        return [state.currentModel, state.compareModelB].map(id => (window as any).llmaIsVideoModel(
            state.availableModels.find((m: {id: string}) => m.id == id)));
    })).toEqual([true, true]);
    // Now reopen a pair absent from both the first page and the session picks.
    await restore(800000);
    await expect(picker).toHaveValue('local-800000.gguf');
    await expect(b).toHaveValue('local-800001.gguf');
    await expect(picker.locator('option:checked')).toBeEnabled();
    await expect(b.locator('option:checked')).toBeEnabled();
    // Both ids must survive a partial scan and return as usable selections when it finishes.
    scanning = true;
    await llm.locator('#llma-model-refresh').click();
    await expect(llm.locator('#llma-model-refresh')).not.toHaveClass(/spinning/);
    await expect(picker).toHaveValue('local-800000.gguf');
    await expect(b).toHaveValue('local-800001.gguf');
    await expect(picker.locator('option:checked')).toBeDisabled();
    await expect(b.locator('option:checked')).toBeDisabled();
    scanning = false;
    await expect(picker.locator('option:checked')).toBeEnabled();
    await expect(b.locator('option:checked')).toBeEnabled();
    await expect(picker).toHaveValue('local-800000.gguf');
    await expect(b).toHaveValue('local-800001.gguf');
    await expect(picker.locator('option')).toHaveCount(104);
});
