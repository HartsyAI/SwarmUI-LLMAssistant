import { test, expect, api, clearMemory } from './fixtures';

const original = 'Sketching a blue mountain.';

test.beforeEach(async ({ llm }) => {
    let added = await api(llm, 'LLMAssistantAddMemoryNote', { text: original, kind: 'fact' });
    expect(added.success).toBe(true);
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="memory"]').click();
    await llm.locator('.llma-memory-edit').click();
});

test.afterEach(async ({ llm }) => {
    await clearMemory(llm);
});

test('a changed note survives a list refresh and cancelled navigation, and only confirmed edits are discarded', async ({ llm }) => {
    let text = llm.locator('.llma-memory-edit-text');
    let kind = llm.locator('.llma-memory-edit-kind');
    let close = llm.locator('#llma-settings-close');
    let general = llm.locator('.llma-modal-tab[data-tab="general"]');
    let prompts: string[] = [];
    llm.on('dialog', async dialog => {
        prompts.push(dialog.message());
        if (prompts.length < 3) await dialog.dismiss();
        else await dialog.accept();
    });
    await kind.selectOption('project');
    await general.click();
    expect(prompts).toHaveLength(1);
    await expect(kind).toHaveValue('project');
    await text.fill('Sketching an orange mountain.');
    await llm.locator('#llma-memory-add-text').fill('Collecting charcoal pencils.');
    await llm.locator('#llma-memory-add').click();
    await expect(llm.locator('.llma-memory-note')).toHaveCount(2);
    await close.click();
    expect(prompts).toHaveLength(2);
    await expect(text).toHaveValue('Sketching an orange mountain.');
    await expect(kind).toHaveValue('project');
    await close.click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    expect(prompts).toHaveLength(3);
    await llm.locator('#llma-settings-btn').click();
    await expect(llm.locator('.llma-memory-editing')).toHaveCount(0);
    await expect(llm.locator('.llma-memory-note', { hasText: original })).toContainText('fact');
});

test('a delayed save protects edits back to the original text and kind', async ({ llm }) => {
    let path = '**/API/LLMAssistantUpdateMemoryNote';
    let release!: () => void;
    let pending = new Promise<void>(resolve => { release = resolve; });
    await llm.route(path, async route => {
        await pending;
        await route.continue();
    }, { times: 1 });
    let text = llm.locator('.llma-memory-edit-text');
    let kind = llm.locator('.llma-memory-edit-kind');
    let saved = 'Sketching a golden mountain.';
    let save = llm.locator('.llma-memory-edit-save');
    await text.fill(saved);
    await kind.selectOption('project');
    let started = llm.waitForRequest(path);
    try {
        await save.click();
        await started;
        await text.fill(original);
        await kind.selectOption('fact');
        await expect(save).toBeDisabled();
    } finally {
        release();
    }
    await expect(text).toHaveJSProperty('defaultValue', saved);
    await expect(save).toBeEnabled();
    await expect(text).toHaveValue(original);
    await expect(kind).toHaveValue('fact');
    let close = llm.locator('#llma-settings-close');
    let prompts = 0;
    llm.on('dialog', async dialog => {
        prompts++;
        await dialog.dismiss();
    });
    await kind.selectOption('project');
    await close.click();
    expect(prompts).toBe(1);
    await text.fill(saved);
    await kind.selectOption('fact');
    await close.click();
    expect(prompts).toBe(2);
    await kind.selectOption('project');
    await close.click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    expect(prompts).toBe(2);
});

test('reopening a saving note waits for its new value', async ({ llm }) => {
    let path = '**/API/LLMAssistantUpdateMemoryNote';
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    await llm.route(path, async route => {
        await gate;
        await route.continue();
    }, { times: 1 });
    let field = llm.locator('.llma-memory-edit-text');
    let text = 'Sketching a green mountain.';
    let started = llm.waitForRequest(path);
    try {
        await field.fill(text);
        await llm.locator('.llma-memory-edit-save').click();
        await started;
        await llm.locator('.llma-memory-edit-cancel').click();
        await llm.locator('.llma-memory-edit').click();
        await expect(field).toBeHidden();
    }
    finally {
        release();
    }
    await expect(llm.locator('#llma-memory-list')).toContainText(text);
    await llm.locator('.llma-memory-edit').click();
    await expect(field).toHaveValue(text);
});

test('Escape stays in Saved memories and a reverted or pristine note never prompts on exit', async ({ llm }) => {
    let prompts: string[] = [];
    llm.on('dialog', async dialog => {
        prompts.push(dialog.message());
        await dialog.dismiss();
    });
    let text = llm.locator('.llma-memory-edit-text');
    await text.fill('Unsaved text');
    await text.press('Escape');
    expect(prompts).toHaveLength(1);
    await expect(text).toHaveValue('Unsaved text');
    await text.fill(original);
    await text.press('Escape');
    await expect(llm.locator('#llma-settings-memory')).toBeVisible();
    await expect(text).toHaveCount(0);
    await llm.locator('.llma-memory-edit').click();
    await llm.locator('#llma-settings-close').click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    expect(prompts).toHaveLength(1);
});
