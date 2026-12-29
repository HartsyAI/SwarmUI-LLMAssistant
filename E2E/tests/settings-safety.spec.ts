import type { Page } from '@playwright/test';
import { test, expect, api, reopen, send, setScenarios, mockRequests } from './fixtures';

const savePath = '**/API/LLMAssistantSaveSettings';

async function openSettings(page: Page) {
    await page.locator('#llma-settings-btn').click();
    await expect(page.locator('#llma-settings-overlay')).toBeVisible();
    await page.locator('.llma-modal-tab[data-tab="general"]').click();
}

/** Record only the generic settings patch. Other tabs use separate save routes. */
function recordPatches(page: Page) {
    let patches: unknown[] = [];
    page.on('request', request => {
        if (request.url().endsWith('/API/LLMAssistantSaveSettings')) {
            let payload = request.postDataJSON();
            patches.push(typeof payload.settings == 'string' ? JSON.parse(payload.settings) : payload.settings);
        }
    });
    return patches;
}

test('a refused settings save keeps the draft open and retry sends the same changes', async ({ llm }) => {
    await openSettings(llm);
    let limit = llm.locator('#llma-s-max-tokens');
    let prior = Number(await limit.inputValue());
    let changed = prior == 1536 ? 1792 : 1536;
    let patches = recordPatches(llm);
    await llm.route(savePath, route => route.fulfill({ json: { success: false, error: 'Settings write refused' } }), { times: 1 });
    try {
        await limit.fill(String(changed));
        await llm.locator('#llma-settings-save').click();
        await expect(llm.locator('.llma-toast.error')).toContainText('Settings write refused');
        await expect(llm.locator('.llma-toast.success')).toHaveCount(0);
        await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
        await expect(limit).toHaveValue(String(changed));
        expect((await api(llm, 'LLMAssistantGetSettings')).settings.parameters.maxTokens).toBe(prior);
        await llm.locator('#llma-settings-save').click();
        await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
        expect(patches).toEqual(Array(2).fill({ parameters: { maxTokens: changed } }));
        expect((await api(llm, 'LLMAssistantGetSettings')).settings.parameters.maxTokens).toBe(changed);
    } finally {
        await llm.unroute(savePath);
        await api(llm, 'LLMAssistantSaveSettings', { settings: { parameters: { maxTokens: prior } } });
    }
});

for (let exit of ['Escape', 'Close']) {
    test(`dirty settings ask before ${exit} and discard only after confirmation`, async ({ llm }) => {
        await openSettings(llm);
        let field = llm.locator('#llma-s-temperature');
        let original = await field.inputValue();
        let changed = Number(original) == 0.75 ? '0.5' : '0.75';
        let patches = recordPatches(llm);
        await field.fill(changed);
        let prompts: string[] = [];
        llm.on('dialog', async dialog => {
            prompts.push(dialog.message());
            if (prompts.length == 1) await dialog.dismiss();
            else await dialog.accept();
        });
        let close = () => exit == 'Escape' ? llm.keyboard.press('Escape') : llm.locator('#llma-settings-close').click();
        await close();
        expect(prompts).toHaveLength(1);
        expect(prompts[0]).toMatch(/discard|unsaved/i);
        await expect(field).toHaveValue(changed);
        await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
        await close();
        await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
        expect(prompts).toHaveLength(2);
        await openSettings(llm);
        await expect(field).toHaveValue(original);
        expect(patches).toEqual([]);
    });
}

test('saving zero temperature sends only the edited leaf and survives reopening', async ({ llm }) => {
    let prior = (await api(llm, 'LLMAssistantGetSettings')).settings.parameters.temperature;
    try {
        if (prior == 0) {
            await api(llm, 'LLMAssistantSaveSettings', { settings: { parameters: { temperature: 0.8 } } });
            await reopen(llm);
        }
        await openSettings(llm);
        let patches = recordPatches(llm);
        await llm.locator('#llma-s-temperature').fill('0');
        await llm.locator('#llma-settings-save').click();
        await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
        expect(patches).toEqual([{ parameters: { temperature: 0 } }]);
        expect((await api(llm, 'LLMAssistantGetSettings')).settings.parameters.temperature).toBe(0);
        await reopen(llm);
        await openSettings(llm);
        await expect(llm.locator('#llma-s-temperature')).toHaveValue('0');
    } finally {
        await api(llm, 'LLMAssistantSaveSettings', { settings: { parameters: { temperature: prior } } });
    }
});

test('admins have distinct personal and shared reset controls on General', async ({ llm }) => {
    await openSettings(llm);
    await expect(llm.locator('#llma-settings-reset')).toBeVisible();
    let shared = llm.locator('#llma-settings-reset-shared');
    await expect(shared).toBeVisible();
    let resetPath = '**/API/LLMAssistantResetSettings';
    await llm.route(resetPath, route => route.fulfill({ json: { success: true } }));
    let confirmation = '';
    llm.once('dialog', async dialog => {
        confirmation = dialog.message();
        await dialog.accept();
    });
    let request = llm.waitForRequest(resetPath);
    await shared.click();
    expect((await request).postDataJSON().scope).toBe('shared');
    expect(confirmation).toMatch(/every user/i);
    await expect(llm.locator('.llma-toast.success')).toContainText('Shared defaults reset');
});

test('the model picker saves only currentModel without copying inherited preferences', async ({ llm }) => {
    let picker = llm.locator('#llma-model-select');
    await expect(picker).toHaveValue('mock-model');
    let patches = recordPatches(llm);
    let response = llm.waitForResponse(savePath);
    await picker.selectOption('mock-model-b');
    expect((await (await response).json()).success).toBe(true);
    await expect(picker).toBeEnabled();
    expect(patches).toEqual([{ currentModel: 'mock-model-b' }]);
    expect((await api(llm, 'LLMAssistantGetSettings')).settings.currentModel).toBe('mock-model-b');
});

test('a send during a slow model save follows the visible selection and a refusal restores the picker', async ({ llm }) => {
    let release!: () => void;
    let pending = new Promise<void>(resolve => release = resolve);
    await setScenarios([{ match: 'pending choice', rounds: [{ text: 'Received.' }] }]);
    await llm.route(savePath, async route => {
        await pending;
        await route.fulfill({ json: { success: false, error: 'Model preference refused' } });
    }, { times: 1 });
    let picker = llm.locator('#llma-model-select');
    try {
        await picker.selectOption('mock-model-b');
        await expect(picker).toBeDisabled();
        await send(llm, 'pending choice');
        await expect(llm.locator('#llma-messages')).toContainText('Received.');
        let turn = (await mockRequests()).find(r => r.messages?.some((m: any) => m.role == 'user' && m.content == 'pending choice'));
        expect(turn.model).toBe('mock-model-b');
    } finally {
        release();
    }
    await expect(picker).toBeEnabled();
    await expect(picker).toHaveValue('mock-model');
});
