import { test, expect, openTab, api } from './fixtures';

test('settings buttons wait for the saved preferences and open on the first click', async ({ llm }) => {
    // Finish any background preference requests from the fixture before holding the next page's startup.
    await llm.goto('about:blank');
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let path = '**/API/LLMAssistantGetSettings';
    await llm.route(path, async route => {
        await gate;
        await route.continue();
    });
    let gear = llm.locator('#llma-settings-btn');
    let quick = llm.locator('#llma-params-btn');
    try {
        let request = llm.waitForRequest(path);
        await llm.goto('/Text2Image');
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
    await llm.unroute(path);
    await quick.click();
    await expect(llm.locator('#llma-params-popover')).toBeVisible();
    await quick.click();
    await gear.click();
    await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
    await expect(llm.locator('#llma-s-max-tokens')).toBeVisible();
});

for (let restoreFirst of [true, false]) {
    test(`a second selection owns quick settings when startup finishes ${restoreFirst ? 'first' : 'last'}`, async ({ llm }) => {
        let assistantId = 'startup-limits';
        let saved = await api(llm, 'LLMAssistantSaveAssistant', {
            scope: 'personal', assistant: { id: assistantId, name: 'Short replies', parameters: { maxTokens: 731 } }
        });
        expect(saved.success).toBe(true);
        let path = '**/API/LLMAssistantGetThread';
        let releaseRestore!: () => void, releaseSelection!: () => void;
        let restore = new Promise<void>(resolve => { releaseRestore = resolve; });
        let selection = new Promise<void>(resolve => { releaseSelection = resolve; });
        try {
            let a = (await api(llm, 'LLMAssistantCreateThread', { title: 'Restoring', assistantId: 'default' })).thread.id;
            let b = (await api(llm, 'LLMAssistantCreateThread', { title: 'Selected', assistantId })).thread.id;
            expect((await api(llm, 'LLMAssistantSetSessionState', { state: { activeThreadId: a } })).success).toBe(true);
            await llm.route(path, async route => {
                let id = route.request().postDataJSON().threadId;
                if (id == a) await restore;
                if (id == b) await selection;
                await route.continue();
            });
            let pending = (id: string) => llm.waitForRequest(r => r.url().endsWith('/LLMAssistantGetThread') && r.postDataJSON().threadId == id);
            let loading = pending(a);
            await llm.reload();
            await openTab(llm);
            await loading;
            let quick = llm.locator('#llma-params-btn');
            await expect(llm.locator('#llma-settings-btn')).toBeEnabled();
            await expect(quick).toBeDisabled();
            let selecting = pending(b);
            await llm.locator(`.llma-thread-item[data-id="${b}"]`).click();
            await selecting;
            let finishRestore = async () => {
                let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == a);
                releaseRestore();
                await (await response).finished();
                await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
            };
            if (restoreFirst) {
                await finishRestore();
                await expect(quick).toBeDisabled();
            }
            releaseSelection();
            await expect(llm.locator('#llma-thread-title')).toHaveText('Selected');
            await expect(quick).toBeEnabled();
            await quick.click();
            if (!restoreFirst) await finishRestore();
            await expect(llm.locator('#llma-p-max-tokens')).toHaveValue('731');
        } finally {
            releaseRestore();
            releaseSelection();
            await llm.unroute(path);
            await api(llm, 'LLMAssistantDeleteAssistant', { assistantId, scope: 'personal' });
        }
    });
}
