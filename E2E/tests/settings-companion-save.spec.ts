import { test, expect } from './fixtures';

const SAVE = '**/API/LLMAssistantSaveSettings';
const PORTRAIT = '#llma-companion-portrait-wrap';

// Keep the server's real user settings untouched while exercising the rendered overlay.
test.beforeEach(async ({ llm }) => {
    await llm.evaluate(`
        LLMAState.settings.companion = { ...LLMAState.settings.companion,
            enabled: true, expanded: false, corner: 'bottom-right', offsetX: 24, offsetY: 24 };
        llmaCompanionApplySettings();
    `);
    await expect(llm.locator(PORTRAIT)).toBeVisible();
});

test('only a completed portrait drag moves Companion or saves its position', async ({ llm }) => {
    let writes: { corner: string }[] = [];
    await llm.route(SAVE, route => {
        writes.push(JSON.parse(route.request().postDataJSON().settings).companion);
        return route.fulfill({ json: { success: true } });
    });
    let root = llm.locator('#llma-companion-root');
    let initial = await root.boundingBox();
    await llm.mouse.move(340, 260);
    await llm.mouse.down();
    await llm.mouse.move(410, 260);
    await llm.mouse.up();
    await expect(root).toHaveCSS('right', '24px');
    await llm.locator(PORTRAIT).hover();
    await llm.mouse.down();
    await llm.mouse.move(320, 200);
    await llm.evaluate(() => window.dispatchEvent(new Event('blur')));
    await llm.mouse.up();
    expect(await root.boundingBox()).toEqual(initial);
    await llm.waitForTimeout(700);
    expect(writes).toEqual([]);
    await llm.locator(PORTRAIT).hover();
    await llm.mouse.down();
    await llm.mouse.move(220, 130);
    await llm.mouse.up();
    await expect.poll(() => writes).toEqual([expect.objectContaining({ corner: 'top-left' })]);
    await expect(root).not.toHaveClass(/llma-companion-expanded/);
});

test('late Companion acknowledgements cannot revert a newer gesture', async ({ llm }) => {
    let release!: () => void;
    let hold = new Promise<void>(resolve => { release = resolve; });
    let writes: boolean[] = [];
    let beforeSecondReply: boolean | undefined;
    await llm.route(SAVE, async route => {
        writes.push(JSON.parse(route.request().postDataJSON().settings).companion.expanded);
        if (writes.length == 1) await hold;
        else beforeSecondReply = await llm.evaluate('LLMAState.settings.companion.expanded');
        await route.fulfill({ json: { success: true } });
    });
    try {
        await llm.locator(PORTRAIT).click();
        await expect.poll(() => writes).toEqual([true]);
        await llm.locator(PORTRAIT).click();
        await llm.waitForTimeout(700);
        expect(writes).toEqual([true]);
    }
    finally {
        release();
    }
    await expect.poll(() => writes).toEqual([true, false]);
    await expect.poll(() => beforeSecondReply).toBe(false);
});

for (let action of ['personal reset', 'corner save']) {
    test(`a pending Companion drag finishes before a ${action}`, async ({ llm }) => {
        let writes: string[] = [];
        let release!: () => void;
        let hold = new Promise<void>(resolve => { release = resolve; });
        await llm.route(SAVE, async route => {
            writes.push(JSON.parse(route.request().postDataJSON().settings).companion.corner);
            if (writes.length == 1) await hold;
            await route.fulfill({ json: { success: true } });
        });
        await llm.route('**/API/LLMAssistantResetSettings', route => {
            writes.push('reset');
            return route.fulfill({ json: { success: true } });
        });
        await llm.locator('#llma-settings-btn').click();
        let reset = action == 'personal reset';
        if (reset) {
            await llm.locator('.llma-modal-tab[data-tab="general"]').click();
            llm.once('dialog', dialog => dialog.accept());
        }
        else {
            await llm.locator('.llma-modal-tab[data-tab="companion"]').click();
            await llm.locator('#llma-s-companion-corner').selectOption('top-right');
        }
        // Schedule the previous drag and click in the same task to avoid racing the 600 ms timer.
        await llm.evaluate(`
            llmaCompanionPersistThrottled({ corner: 'top-left', offsetX: 18, offsetY: 32 });
            document.getElementById('llma-settings-${reset ? 'reset' : 'save'}').click();
        `);
        try {
            await expect.poll(() => writes).toEqual(['top-left']);
            await llm.waitForTimeout(700);
            expect(writes).toEqual(['top-left']);
        }
        finally {
            release();
        }
        await expect.poll(() => writes).toEqual(['top-left', reset ? 'reset' : 'top-right']);
        if (reset) await expect(llm.locator('.llma-toast.success')).toContainText('Personal settings reset');
        else await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    });
}
