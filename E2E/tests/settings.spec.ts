import { test, expect, send, setScenarios, mockRequests, api, reopen } from './fixtures';

// The settings dialog and the per-chat parameters popover are built from SwarmUI's own input helpers and groups.

async function openSettings(page: any, tab = 'general') {
    await page.locator('#llma-settings-btn').click();
    await expect(page.locator('#llma-settings-overlay')).toBeVisible();
    await page.locator(`.llma-modal-tab[data-tab="${tab}"]`).click();
}

test('the general settings are core input groups made of core inputs', async ({ llm }) => {
    await openSettings(llm);
    let form = llm.locator('#llma-settings-general-form');
    await expect(form.locator('.input-group')).toHaveCount(2);
    await expect(form.locator('.auto-slider-box')).toHaveCount(2);
    await expect(form.locator('.auto-checkbox')).toHaveCount(3);
    await expect(form.locator('#llma-s-stream')).toHaveCount(0);
    await expect(form.locator('#llma-s-max-tokens')).toBeVisible();
    await expect(form.locator('#llma-s-temperature')).toBeVisible();
    await expect(form.locator('#llma-s-seed')).toBeHidden();
    await expect(llm.locator('.llma-modal-tabs.nav .nav-link').first()).toBeVisible();
});

test('history, attachments and generated images have separate settings', async ({ llm }) => {
    await openSettings(llm, 'models');
    await llm.locator('#llma-context-defaults > summary').click();
    let context = llm.locator('#llma-settings-context-form');
    await expect(context.locator('#llma-s-context')).toBeVisible();
    await expect(context.locator('#llma-s-context-window')).toBeVisible();
    let shorten = context.locator('#llma-s-auto-compact');
    let threshold = context.locator('#llma-s-compact-threshold');
    await shorten.check();
    await threshold.fill('0.7');
    await shorten.uncheck();
    await expect(threshold).toBeHidden();
    await shorten.check();
    await expect(threshold).toBeVisible();
    await expect(threshold).toHaveValue('0.7');
    await llm.locator('.llma-modal-tab[data-tab="attachments"]').click();
    await expect(llm.locator('#llma-s-image-max')).toBeVisible();
    await expect(llm.locator('#llma-s-doc-max-mb')).toBeVisible();
    await llm.locator('.llma-modal-tab[data-tab="images"]').click();
    await expect(llm.locator('#llma-s-image-default-model')).toBeVisible();
    await expect(llm.locator('#llma-s-image-batch-max')).toBeVisible();
    await expect(llm.locator('#llma-settings-images-form')).toContainText('server limit');
});

test('a slider and its number box stay in step', async ({ llm }) => {
    await openSettings(llm);
    await llm.locator('#llma-s-temperature').fill('1.3');
    await llm.locator('#llma-s-temperature').dispatchEvent('input');
    await expect(llm.locator('#llma-s-temperature_rangeslider')).toHaveValue('1.3');
    await expect(llm.locator('#llma-s-top-p')).toBeHidden();
    await llm.locator('#llma-advanced-reply > summary').click();
    await expect(llm.locator('#llma-s-seed')).toBeVisible();
    await expect(llm.locator('#llma-s-loops')).toBeVisible();
    await llm.locator('#llma-s-top-p_rangeslider').fill('0.5');
    await expect(llm.locator('#llma-s-top-p')).toHaveValue('0.5');
});

test('the ? button explains a setting', async ({ llm }) => {
    await openSettings(llm);
    await llm.locator('#llma-s-max-tokens').locator('xpath=ancestor::div[contains(@class,"auto-input")]').locator('.info-popover-button').click();
    await expect(llm.locator('#popover_llma-s-max-tokens')).toBeVisible();
    await expect(llm.locator('#popover_llma-s-max-tokens')).toContainText('longest a reply may be');
});

test('a group collapses and opens again from its header', async ({ llm }) => {
    await openSettings(llm);
    let content = llm.locator('#input_group_content_llma_general_interface');
    await expect(content).toBeVisible();
    await llm.locator('#input_group_llma_general_interface .header-label').click();
    await expect(content).toBeHidden();
    await llm.locator('#input_group_llma_general_interface .header-label').click();
    await expect(content).toBeVisible();
});

test('changed settings save, persist and show again when the dialog reopens', async ({ llm }) => {
    let before = (await api(llm, 'LLMAssistantGetSettings')).settings;
    await openSettings(llm);
    await llm.locator('#llma-s-max-tokens').fill('2048');
    await llm.locator('#llma-s-markdown').uncheck();
    await llm.locator('#llma-s-temperature').fill('1.1');
    await llm.locator('#llma-settings-save').click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    let saved = await api(llm, 'LLMAssistantGetSettings');
    expect(saved.settings.parameters.maxTokens).toBe(2048);
    expect(saved.settings.parameters.temperature).toBeCloseTo(1.1);
    expect(saved.settings.ui.markdownEnabled).toBe(false);
    await llm.reload();
    await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
    // The Settings button works once the tab has finished starting (its models are listed); a click before that does nothing, which made this test flaky.
    await expect(llm.locator('#llma-model-select option[value="mock-model"]')).toHaveCount(1, { timeout: 30_000 });
    await openSettings(llm);
    await expect(llm.locator('#llma-s-max-tokens')).toHaveValue('2048');
    await expect(llm.locator('#llma-s-markdown')).not.toBeChecked();
    await expect(llm.locator('#llma-s-temperature_rangeslider')).toHaveValue('1.1');
    // Restore the three edited values so a later chat does not inherit this test's reply limit.
    let restored = await api(llm, 'LLMAssistantSaveSettings', { settings: {
        ui: { markdownEnabled: before.ui?.markdownEnabled ?? true },
        parameters: { temperature: before.parameters.temperature, maxTokens: before.parameters.maxTokens }
    } });
    expect(restored.success).toBe(true);
});

test('companion settings: toggles and the persona and corner dropdowns', async ({ llm }) => {
    await openSettings(llm, 'companion');
    let form = llm.locator('#llma-settings-companion-form');
    let enabled = form.locator('#llma-s-companion-enabled');
    await enabled.uncheck();
    await expect(form.locator('.input-group:visible')).toHaveCount(1);
    await enabled.check();
    await expect(form.locator('.input-group:visible')).toHaveCount(4);
    await expect(llm.locator('#llma-s-companion-persona option').first()).toContainText('active assistant');
    await expect(llm.locator('#llma-s-companion-corner option')).toHaveCount(4);
    await llm.locator('#llma-s-companion-corner').selectOption('top-left');
    let quiet = form.locator('#llma-s-companion-chat-quiet');
    await quiet.uncheck();
    let idle = form.locator('#llma-s-companion-chat-idle');
    await idle.uncheck();
    await expect(form.locator('#llma-s-companion-chat-idle-min')).toBeHidden();
    await idle.check();
    await llm.locator('#llma-s-companion-chat-idle-min').fill('12');
    let hours = form.locator('#llma-s-companion-chat-qh');
    await hours.uncheck();
    await expect(form.locator('#llma-s-companion-chat-qh-start')).toBeHidden();
    await hours.check();
    await expect(form.locator('#llma-s-companion-chat-qh-end')).toBeVisible();
    await quiet.check();
    await expect(hours).toBeHidden();
    await expect(form.locator('#llma-s-companion-chat-qh-end')).toBeHidden();
    await expect(form.locator('#llma-s-companion-chat-idle-min')).toBeHidden();
    await quiet.uncheck();
    await expect(form.locator('#llma-s-companion-chat-idle-min')).toHaveValue('12');
    await hours.uncheck();
    await idle.uncheck();
    await enabled.uncheck();
    await llm.locator('#llma-settings-save').click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    let saved = await api(llm, 'LLMAssistantGetSettings');
    expect(saved.settings.companion.corner).toBe('top-left');
    expect(saved.settings.companion.chatter.idleMinutes).toBe(12);
    await openSettings(llm);
    // Even admins can reset only their own settings. Intercept the reset to keep unrelated fixtures intact.
    let resetPath = '**/API/LLMAssistantResetSettings';
    await llm.route(resetPath, route => route.fulfill({ json: { success: true } }));
    llm.once('dialog', dialog => dialog.accept());
    let request = llm.waitForRequest(resetPath);
    await llm.locator('details.llma-reset-area > summary').click();
    await llm.locator('#llma-settings-reset').click();
    expect((await request).postDataJSON().scope).toBe('personal');
    await expect(llm.locator('.llma-toast.success')).toContainText('Personal settings reset');
});

test('the per-chat parameters popover applies to the next request', async ({ llm }) => {
    await setScenarios([{ match: 'first', rounds: [{ text: 'one' }] }, { match: 'second', rounds: [{ text: 'two' }] }]);
    await send(llm, 'first');
    await expect(llm.locator('.llma-msg-row.assistant').last()).toContainText('one');
    await llm.locator('#llma-params-btn').click();
    await expect(llm.locator('#llma-params-form .auto-input')).toHaveCount(5);
    await expect(llm.locator('#llma-params-form .auto-input:visible')).toHaveCount(2);
    await llm.locator('#llma-quick-more > summary').click();
    await expect(llm.locator('#llma-p-loops')).toBeVisible();
    await expect(llm.locator('#llma-params-form')).toContainText('Message limit');
    await expect(llm.locator('#popover_llma-p-context')).toContainText('not a token limit');
    await expect(llm.locator('#popover_llma-p-context')).toContainText('including the current message');
    await expect(llm.locator('#popover_llma-p-context')).toContainText('0 uses the Message limit');
    await expect(llm.locator('#popover_llma-p-context')).toContainText('Settings > Context by model > My defaults for all models');
    await expect(llm.locator('#llma-p-context')).toHaveAttribute('max', '200');
    await llm.locator('#llma-p-temperature').fill('0.3');
    await llm.locator('#llma-p-temperature').dispatchEvent('input');
    await llm.locator('#llma-p-max-tokens').fill('777');
    await llm.locator('#llma-params-apply').click();
    await send(llm, 'second');
    await expect(llm.locator('.llma-msg-row.assistant').last()).toContainText('two');
    let requests = await mockRequests();
    let last = requests.filter(r => r.messages?.some((m: any) => m.role === 'user' && String(m.content).includes('second'))).pop();
    expect(last.temperature).toBeCloseTo(0.3);
    expect(last.max_tokens ?? last.max_completion_tokens).toBe(777);
});

test('parameters applied in a draft follow its first message and stay with that chat', async ({ llm }, testInfo) => {
    await setScenarios([{ match: 'draft parameters', rounds: [{ text: 'Draft ready.' }] }]);
    await llm.locator('#llma-params-btn').click();
    let limit = llm.locator('#llma-p-max-tokens');
    let inherited = await limit.inputValue();
    let override = inherited == '2048' ? '1792' : '2048';
    await limit.fill(override);
    await llm.locator('#llma-p-temperature').fill('0');
    await llm.locator('#llma-p-temperature').dispatchEvent('input');
    await llm.locator('#llma-params-apply').click();
    await llm.locator('#llma-params-btn').click();
    await expect(limit).toHaveValue(override);
    await llm.screenshot({ path: testInfo.outputPath('draft-parameters.png') });
    await llm.locator('#llma-params-btn').click();
    await send(llm, 'draft parameters');
    await expect(llm.locator('.llma-msg-row.assistant').last()).toContainText('Draft ready.');
    let requests = await mockRequests();
    let request = requests.find(r => r.messages?.some((m: any) => m.role === 'user' && String(m.content).includes('draft parameters')));
    expect(request.max_tokens ?? request.max_completion_tokens).toBe(Number(override));
    expect(request.temperature).toBe(0);
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-params-btn').click();
    await expect(limit).toHaveValue(override);
    await llm.locator('#llma-params-btn').click();
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('#llma-params-btn').click();
    await expect(limit).toHaveValue(inherited);
    await llm.locator('#llma-params-btn').click();
    await llm.locator(`.llma-thread-item[data-id="${id}"]`).click();
    await llm.locator('#llma-params-btn').click();
    await expect(limit).toHaveValue(override);
});

for (let compare of [false, true]) {
    test(`per-chat Top P reaches ${compare ? 'both comparison models' : 'the model'}`, async ({ llm }) => {
        await setScenarios([{ match: 'sampling check', rounds: [{ text: 'Sampling done.' }] }]);
        await llm.locator('#llma-params-btn').click();
        await llm.locator('#llma-quick-more > summary').click();
        await llm.locator('#llma-p-top-p').fill('0.4');
        await llm.locator('#llma-p-top-p').dispatchEvent('input');
        await llm.locator('#llma-params-apply').click();
        await llm.locator('#llma-params-btn').click();
        await expect(llm.locator('#llma-p-top-p')).toHaveValue('0.4');
        await llm.locator('#llma-p-max-tokens').fill('777');
        await llm.locator('#llma-params-apply').click();
        if (compare) {
            await llm.locator('#llma-compare-toggle').click();
            await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
        }
        await send(llm, 'sampling check');
        await expect(llm.locator('#llma-messages')).toContainText('Sampling done.');
        let isTurn = (r: any) => r.stream === true && r.messages?.some((m: any) => m.role === 'user' && m.content === 'sampling check');
        await expect.poll(async () => (await mockRequests()).filter(isTurn).length).toBe(compare ? 2 : 1);
        let requests = (await mockRequests()).filter(isTurn);
        expect(requests.map(r => r.top_p)).toEqual(compare ? [0.4, 0.4] : [0.4]);
    });
}

test('applying another parameter keeps the assistant Top P', async ({ llm }) => {
    let current = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    try {
        let saved = await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...current, parameters: { ...current.parameters, topP: 0.35 } }, scope: 'personal' });
        expect(saved.success).toBe(true);
        await reopen(llm);
        await setScenarios([{ match: 'inherit sampling', rounds: [{ text: 'Inherited.' }] }]);
        await llm.locator('#llma-params-btn').click();
        await expect(llm.locator('#llma-p-top-p')).toHaveValue('0.35');
        await llm.locator('#llma-p-max-tokens').fill('777');
        await llm.locator('#llma-params-apply').click();
        await send(llm, 'inherit sampling');
        await expect(llm.locator('#llma-messages')).toContainText('Inherited.');
        let requests = await mockRequests();
        let request = requests.find(r => r.stream === true && r.messages?.some((m: any) => m.role === 'user' && m.content === 'inherit sampling'));
        expect(request.top_p).toBe(0.35);
        // Legacy threads without an assistant ID use the selected assistant on the server.
        await llm.evaluate(() => { (0, eval)('LLMAState').activeThreadAssistantId = null; });
        await llm.locator('#llma-params-btn').click();
        await expect(llm.locator('#llma-p-top-p')).toHaveValue('0.35');
    }
    finally {
        await api(llm, 'LLMAssistantSaveAssistant', { assistant: current, scope: 'personal' });
    }
});
