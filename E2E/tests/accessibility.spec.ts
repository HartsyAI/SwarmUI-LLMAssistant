import AxeBuilder from '@axe-core/playwright';
import { test, expect, send, lastAssistant, setScenarios, reopen, api, turn, enableCodeToolsGlobally, resetCodeTools, switchOffBuiltInTools, restoreTools, reopenInTheme, setSwarmTheme } from './fixtures';
import type { Page } from '@playwright/test';

// Accessibility of the chat UI: axe on the main views in the dark and light themes, keyboard navigation, focus, the live region, reduced motion and touch sizes.

// The first code block is long enough to become an asset card, so the card and its viewer are audited too.
const CODE = Array.from({ length: 10 }, (_, i) => `let value${i} = ${i};`).join('\n');
const REPLY = `## Heading\n\nA [link](https://example.com) and \`inline code\`.\n\n\`\`\`js\nlet x = 1;\n\`\`\`\n\n\`\`\`js\n${CODE}\n\`\`\`\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n> quoted`;

/** Runs axe (WCAG 2.0 to 2.2, A and AA) over the LLM Assistant tab and expects nothing. */
async function audit(page: Page, view: string, include: string = '#llma-container') {
    // Entry animations fade things in: axe would measure the colours half way through.
    await page.evaluate(() => Promise.all(document.getAnimations()
        .filter(a => a.effect?.getComputedTiming().iterations !== Infinity)
        .map(a => a.finished.catch(() => null))));
    // Scoped to this extension's own elements: the rest of the page is SwarmUI core's, which a change here cannot fix.
    let results = await new AxeBuilder({ page })
        .include(include)
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
        .analyze();
    let problems = results.violations.map(v => ({
        rule: v.id,
        help: v.help,
        nodes: v.nodes.slice(0, 5).map(n => `${n.target.join(' ')} :: ${n.any[0]?.message ?? n.failureSummary}`)
    }));
    expect.soft(problems, `axe violations in: ${view}`).toEqual([]);
}

/** A chat with a branch, a tool call, reasoning and rich Markdown on screen. */
async function richChat(page: Page) {
    await setScenarios([
        { match: 'show everything', rounds: [{ toolCalls: [{ name: 'memory_read', arguments: {} }] }, { text: `<think>thinking it over</think>${REPLY}` }] }
    ]);
    await send(page, 'show everything');
    await expect(lastAssistant(page)).toContainText('quoted', { timeout: 20_000 });
    await expect(page.locator('#llma-send-btn')).toBeVisible();
    let reply = page.locator('.llma-msg-row.assistant').last();
    await reply.hover();
    await reply.locator('.llma-msg-actions').getByRole('button', { name: 'Regenerate' }).click();
    await expect(page.locator('.llma-branch-pager')).toBeVisible({ timeout: 20_000 });
    await expect(page.locator('#llma-send-btn')).toBeVisible();
}

/** Attaches text files with the paperclip and waits until the server has read them. */
async function attachDocuments(page: Page, ...names: string[]) {
    await page.locator('#llma-attach-file').setInputFiles(names.map(name => ({ name, mimeType: 'text/plain', buffer: Buffer.from(`The words of ${name}.`) })));
    await expect(page.locator('#llma-document-chips .llma-doc-chip')).toHaveCount(names.length, { timeout: 20_000 });
    await expect(page.locator('.llma-doc-chip-reading')).toHaveCount(0, { timeout: 20_000 });
}

/** Records everything the live region says from now on, so a message that the next one replaces is still seen. */
async function listen(page: Page) {
    await page.evaluate(() => {
        (window as any).heard = [];
        let region = document.getElementById('llma-announcer')!;
        new MutationObserver(() => region.textContent && (window as any).heard.push(region.textContent)).observe(region, { childList: true, characterData: true, subtree: true });
    });
}

/** What the live region has said since listen(). */
const heard = (page: Page): Promise<string[]> => page.evaluate(() => (window as any).heard);

/** Prices the mock model, with a daily budget that one reply passes: the figures, the warning and their popovers all show. */
async function priceReplies(page: Page) {
    // A small daily limit: the mock's prompts are short now that the tools are off for this file, and a few replies must still reach it.
    let saved = await api(page, 'LLMAssistantSaveUsageSettings', { currency: 'USD', prices: { 'mock-model': { input: 2, output: 10 } }, budget: { enabled: true, daily: 0.00001, weekly: 0 } });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
}

/** Takes the prices and the budget away again. */
async function clearPrices(page: Page) {
    await api(page, 'LLMAssistantSaveUsageSettings', { currency: 'USD', prices: {}, budget: { enabled: false, daily: 0, weekly: 0 } });
}

/** One exchange, waited for until the reply's cost is drawn. */
async function pricedExchange(page: Page, text: string) {
    await send(page, text);
    await expect(lastAssistant(page)).toContainText(`Mock reply: ${text}`);
    await expect(page.locator('#llma-send-btn')).toBeVisible();
    await expect(page.locator('.llma-msg-row.assistant').last().locator('.llma-usage-chip')).toContainText('USD', { timeout: 20_000 });
}

/** Opens the first-run guide over an empty chat, which the llm fixture skips, and waits for its checks. */
async function openGuide(page: Page) {
    expect((await api(page, 'LLMAssistantSetOnboarding', { action: 'run' })).success).toBe(true);
    await reopen(page);
    await expect(page.locator('#llma-onboarding li[data-check]')).toHaveCount(4);
}

/** Answers the starter set install without adding anything. */
async function fakeInstall(page: Page, answer: () => object) {
    await page.route('**/API/LLMAssistantInstallStarterSet', route => route.fulfill({ json: answer() }));
}

for (let theme of ['modern_dark', 'modern_light']) {
    test.describe(`axe in ${theme}`, () => {
        // An axe pass over a view takes seconds, and each test makes several.
        test.describe.configure({ timeout: 300_000 });

        test.beforeEach(async ({ llm }) => {
            await reopenInTheme(llm, theme);
        });

        test.afterEach(async ({ llm }) => {
            await setSwarmTheme(llm, 'modern_dark');
        });

        test('the chat has no violations', async ({ llm }) => {
            await audit(llm, 'empty chat');
            await richChat(llm);
            await llm.mouse.move(0, 0);
            await audit(llm, 'chat with messages');
            await llm.locator('.llma-msg-row.assistant .llma-msg-actions button').first().focus();
            await llm.locator('.llma-tool-group-head').first().click();
            await llm.locator('.llma-think-summary').first().click();
            await audit(llm, 'chat with the tool call and reasoning open');

            let edit = llm.locator('.llma-msg-row.user').first();
            await edit.hover();
            await edit.getByRole('button', { name: 'Edit' }).click();
            await audit(llm, 'editing a message');
            await llm.keyboard.press('Escape');
        });

        test('popovers and menus have no violations', async ({ llm }) => {
            await richChat(llm);
            await llm.locator('.llma-branch-label').click();
            await expect(llm.locator('.llma-branch-menu')).toBeVisible();
            await audit(llm, 'branch menu');
            await llm.keyboard.press('Escape');
            await llm.locator('#llma-params-btn').click();
            await audit(llm, 'parameters popover');
            await llm.locator('#llma-export-btn').click();
            await audit(llm, 'export menu');
            await llm.keyboard.press('Escape');
            await llm.locator('#llma-enhance-btn').click();
            await expect(llm.locator('#llma-enhance-status')).not.toBeEmpty();
            await audit(llm, 'prompt rewrite popover');
            await llm.locator('#llma-enhance-preview-btn').click();
            await expect(llm.locator('#llma-rewrite-overlay')).toBeVisible();
            await llm.locator('#llma-rewrite-preview-prompt').fill('a quiet harbour');
            await llm.locator('#llma-rewrite-preview-run').click();
            await expect(llm.locator('.llma-preview-rewritten')).toBeVisible({ timeout: 30_000 });
            await audit(llm, 'prompt rewrite preview');
            await llm.keyboard.press('Escape');
            await expect(llm.locator('#llma-rewrite-overlay')).toBeHidden();
            await llm.locator('#llma-input').fill('/');
            await expect(llm.locator('.llma-tool-popup-item').first()).toBeVisible();
            await audit(llm, 'tool picker');
        });

        test('settings have no violations', async ({ llm }) => {
            await llm.locator('#llma-settings-btn').click();
            await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
            for (let tab of await llm.locator('.llma-modal-tab:visible').evaluateAll(tabs => tabs.map(t => (t as HTMLElement).dataset.tab!))) {
                await llm.locator(`.llma-modal-tab[data-tab="${tab}"]`).click();
                await expect(llm.locator(`#llma-settings-${tab}`)).toBeVisible();
                await llm.waitForLoadState('networkidle');
                await audit(llm, `settings: ${tab}`);
            }
            await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
            await llm.locator('#llma-create-asst-btn').click();
            await audit(llm, 'settings: assistant editor');
        });

        test('dialogs and the chat list have no violations', async ({ llm }) => {
            await richChat(llm);
            await llm.locator('#llma-import-file').setInputFiles({
                name: 'chat.json', mimeType: 'application/json',
                buffer: Buffer.from(JSON.stringify({ title: 'Imported', messages: [{ id: 'a', parentId: null, role: 'user', content: 'hi' }] }))
            });
            await expect(llm.locator('#llma-import-overlay')).toBeVisible();
            await expect(llm.locator('#llma-import-title')).toBeVisible();
            await audit(llm, 'import dialog');
            await llm.keyboard.press('Escape');
            await expect(llm.locator('#llma-import-overlay')).toBeHidden();

            await llm.locator('.llma-asset-card [data-asset-open]').first().click();
            await expect(llm.locator('#llma-asset-overlay')).toBeVisible();
            await audit(llm, 'asset viewer');
            await llm.keyboard.press('Escape');
            await expect(llm.locator('#llma-asset-overlay')).toBeHidden();

            await llm.locator('#llma-thread-search').fill('everything');
            await expect(llm.locator('.llma-thread-snippet').first()).toBeVisible();
            await audit(llm, 'search results');
            await llm.locator('#llma-thread-search').fill('');
            await llm.locator('#llma-thread-select-toggle').click();
            await audit(llm, 'selecting chats');
        });

        test('the gallery, comparison and side panel have no violations', async ({ llm }) => {
            await llm.evaluate(() => (0, eval)('llmaShowWelcome')());
            await expect(llm.locator('.llma-asst-card').first()).toBeVisible();
            await audit(llm, 'assistant gallery');
            await llm.locator('.llma-asst-card').first().click();
            await expect(llm.locator('#llma-input')).toBeVisible();
            await llm.locator('#llma-compare-toggle').click();
            await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
            await send(llm, 'versus');
            await expect(llm.locator('.llma-compare-col')).toHaveCount(2);
            await expect(llm.locator('#llma-send-btn')).toBeVisible({ timeout: 30_000 });
            await audit(llm, 'comparison');
            await llm.locator('#llma-compare-toggle').click();
            await llm.keyboard.press('Control+Shift+F');
            await expect(llm.locator('#llma-find-bar')).toBeVisible();
            await audit(llm, 'find bar');
            await llm.keyboard.press('Escape');
            await llm.locator('#llma-asst-toggle').click();
            await expect(llm.locator('#llma-panel-inner')).toBeVisible();
            await audit(llm, 'assistant panel');
        });

        test('code mode has no violations', async ({ llm }) => {
            await enableCodeToolsGlobally(llm);
            await reopen(llm);
            try {
                await llm.locator('label[for="llma-mode-code"]').click();
                await expect(llm.locator('#llma-workspace-select')).toBeVisible();
                await setScenarios([turn('write a note', [{ name: 'code_write', arguments: { path: `notes-${theme}.txt`, content: 'hello\n', overwrite: true } }], 'Written.')]);
                await send(llm, 'write a note');
                await expect(llm.locator('.llma-tool-approval')).toBeVisible({ timeout: 30_000 });
                await audit(llm, 'code mode: a call waiting for approval');
                await llm.locator('.llma-tool-approval').getByRole('button', { name: 'Allow once' }).click();
                await expect(lastAssistant(llm)).toContainText('Written.', { timeout: 30_000 });
                await expect(llm.locator('#llma-send-btn')).toBeVisible();
                await expect(llm.locator('.llma-code-entry').first()).toBeVisible();
                await audit(llm, 'code mode: files');
                await llm.locator('.llma-code-entry').first().press('Enter');
                await expect(llm.locator('.llma-code-viewer-name')).toBeVisible();
                await audit(llm, 'code mode: file viewer');
                for (let tab of ['changes', 'terminal', 'tasks']) {
                    await llm.locator(`.llma-code-tabs [data-code-tab="${tab}"]`).click();
                    await expect(llm.locator(`.llma-code-tabs [data-code-tab="${tab}"]`)).toBeFocused();
                    await llm.waitForLoadState('networkidle');
                    await audit(llm, `code mode: ${tab}`);
                }
            }
            finally {
                await resetCodeTools(llm);
            }
        });

        test('usage figures, their popovers and the price table have no violations', async ({ llm }) => {
            await priceReplies(llm);
            try {
                await pricedExchange(llm, 'count me');
                await expect(llm.locator('#llma-usage-warning')).toBeVisible();
                await llm.mouse.move(0, 0);
                await audit(llm, 'usage figures and budget warning');
                let popover = llm.locator('#popover_llma_usage');
                await llm.locator('.llma-usage-chip').click();
                await expect(popover).toBeVisible();
                await audit(llm, 'usage: one reply', '#popover_llma_usage');
                await llm.keyboard.press('Escape');
                await llm.locator('#llma-usage-warning').click();
                await expect(popover.locator('tr[data-period="week"]')).toBeVisible();
                await audit(llm, 'usage: the chat and the totals', '#popover_llma_usage');
                await popover.locator('.llma-usage-edit').click();
                await expect(llm.locator('#llma-usage-rows .llma-usage-row')).toHaveCount(1);
                await llm.waitForLoadState('networkidle');
                await audit(llm, 'settings: usage with a price');
            }
            finally {
                await clearPrices(llm);
            }
        });

        test('attached documents have no violations', async ({ llm }) => {
            await attachDocuments(llm, 'plans.txt', 'a-rather-long-name-for-a-document-that-has-to-be-cut-short.txt');
            await audit(llm, 'documents in the composer');
            await llm.locator('.llma-doc-chip-remove').first().hover();
            await audit(llm, 'documents in the composer, a cross hovered');
            await send(llm, 'read these');
            await expect(lastAssistant(llm)).toContainText('Mock reply');
            await expect(llm.locator('#llma-send-btn')).toBeVisible();
            await expect(llm.locator('.llma-msg-row.user .llma-doc-chip')).toHaveCount(2);
            await llm.mouse.move(0, 0);
            await audit(llm, 'documents on a sent message');
            await llm.setViewportSize({ width: 375, height: 740 });
            await attachDocuments(llm, 'more.txt');
            await audit(llm, 'phone: documents');
        });

        test('the first-run guide has no violations', async ({ llm }) => {
            // Every status a check can have, and no backend, so each badge and the warning are on screen.
            let starter: any;
            await llm.route('**/API/LLMAssistantGetOnboarding', async route => {
                let response = await route.fetch();
                let body = await response.json();
                if (body.checks) {
                    starter = body.starter;
                    body.canChat = false;
                    ['fail', 'warn', 'ok', 'info'].forEach((status, i) => Object.assign(body.checks[i], { status, fix: 'Add one under Server > Backends.' }));
                    body.setup.canView = true;
                    body.starter.items[0].installed = true;
                }
                await route.fulfill({ response, json: body });
            });
            await openGuide(llm);
            await expect(llm.locator('#llma-onboarding-nobackend')).toBeVisible();
            await llm.locator('#llma-starter-summary').click();
            await audit(llm, 'first-run guide without a backend');
            let answer: object = { error: 'The starter set could not be added.' };
            await fakeInstall(llm, () => answer);
            await llm.locator('#llma-onboarding-install').click();
            await expect(llm.locator('#llma-onboarding-result .alert-danger')).toBeVisible();
            await audit(llm, 'first-run guide: a failed install');
            answer = { success: true, added: [], skipped: [{ id: 'x', code: 'error', title: 'Researcher', reason: 'It could not be saved.' }], starter };
            await llm.locator('#llma-onboarding-install').click();
            await expect(llm.locator('#llma-onboarding-result .alert-warning')).toBeVisible();
            await audit(llm, 'first-run guide: part of the starter set skipped');
            await llm.unroute('**/API/LLMAssistantGetOnboarding');
            answer = { success: true, added: [{ id: 'x' }], skipped: [], starter: { ...starter, missing: 0 } };
            await openGuide(llm);
            await audit(llm, 'first-run guide: ready for a first message');
            await llm.locator('#llma-starter-summary').click();
            await llm.locator('#llma-onboarding-install').click();
            await expect(llm.locator('#llma-onboarding-result .alert-success')).toBeVisible();
            await llm.mouse.move(0, 0);
            await audit(llm, 'first-run guide: ready, starter set added');
            await llm.setViewportSize({ width: 375, height: 740 });
            await audit(llm, 'phone: first-run guide');
        });

        test('the phone layout has no violations', async ({ llm }) => {
            await richChat(llm);
            await llm.setViewportSize({ width: 375, height: 740 });
            await audit(llm, 'phone: chat');
            await llm.locator('#llma-sidebar-toggle').click();
            await expect(llm.locator('#llma-sidebar')).toBeInViewport({ ratio: 1 });
            await audit(llm, 'phone: chat list');
            await llm.keyboard.press('Escape');
            await expect(llm.locator('#llma-sidebar')).not.toHaveClass(/sidebar-open/);
            await expect(llm.locator('#llma-sidebar-toggle')).toBeFocused();
        });
    });
}

test('arrow keys move between messages, Enter reaches the actions, and Escape goes back', async ({ llm }) => {
    await setScenarios([{ match: 'one', rounds: [{ text: 'reply one' }] }, { match: 'two', rounds: [{ text: 'reply two' }] }]);
    await send(llm, 'one');
    await expect(lastAssistant(llm)).toContainText('reply one');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'two');
    await expect(lastAssistant(llm)).toContainText('reply two');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let rows = llm.locator('#llma-messages .llma-msg-row');
    await expect(rows).toHaveCount(4);
    // One message is in the Tab order: the newest.
    await expect(llm.locator('#llma-messages .llma-msg-row[tabindex="0"]')).toHaveCount(1);
    await expect(rows.nth(3)).toHaveAttribute('tabindex', '0');
    await expect(rows.nth(3)).toHaveAttribute('role', 'article');
    await expect(rows.nth(2)).toHaveAttribute('aria-label', 'Your message');
    await expect(llm.locator('#llma-messages .llma-msg-actions button[tabindex="0"]')).toHaveCount(1);
    await rows.nth(3).focus();
    await llm.keyboard.press('ArrowUp');
    await expect(rows.nth(2)).toBeFocused();
    await llm.keyboard.press('Home');
    await expect(rows.nth(0)).toBeFocused();
    await llm.keyboard.press('ArrowUp');
    await expect(rows.nth(0)).toBeFocused();
    await llm.keyboard.press('ArrowDown');
    await expect(rows.nth(1)).toBeFocused();
    await llm.keyboard.press('Enter');
    let bar = rows.nth(1).getByRole('toolbar', { name: 'Message actions' });
    await expect(bar.getByRole('button', { name: 'Copy', exact: true })).toBeFocused();
    await expect(bar).toHaveCSS('opacity', '1');
    await llm.keyboard.press('ArrowRight');
    await expect(bar.getByRole('button', { name: 'Copy as Markdown' })).toBeFocused();
    await llm.keyboard.press('End');
    await expect(bar.getByRole('button', { name: 'Delete' })).toBeFocused();
    await llm.keyboard.press('ArrowRight');
    await expect(bar.getByRole('button', { name: 'Copy', exact: true })).toBeFocused();
    await llm.keyboard.press('Escape');
    await expect(rows.nth(1)).toBeFocused();
    await llm.keyboard.press('Escape');
    await expect(llm.locator('#llma-input')).toBeFocused();
});

test('actions run from the keyboard never drop focus on the page', async ({ llm }) => {
    await setScenarios([{ match: 'steady', rounds: [{ text: 'a steady reply' }] }]);
    await send(llm, 'steady');
    await expect(lastAssistant(llm)).toContainText('a steady reply');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    /** Presses Enter on a control, waits for the turn it may start to end, and says where focus is. */
    let press = async (control: ReturnType<Page['locator']>) => {
        await control.focus();
        await llm.keyboard.press('Enter');
        await expect(llm.locator('#llma-send-btn')).toBeVisible();
        await llm.waitForTimeout(500);
        return llm.evaluate(() => {
            let at = document.activeElement!;
            return { inMessages: !!at.closest('#llma-messages'), label: at.getAttribute('aria-label') || at.className };
        });
    };
    let replies = llm.locator('#llma-messages .llma-msg-row.assistant');
    expect((await press(replies.last().getByRole('button', { name: 'Regenerate' }))).inMessages).toBe(true);
    await expect(llm.locator('.llma-branch-label')).toBeVisible();
    // The first of two branches has nothing before it, so the message keeps the focus; stepping forward keeps it on the pager or the message.
    expect((await press(llm.getByRole('button', { name: 'Previous branch' }))).inMessages).toBe(true);
    await expect(llm.locator('.llma-branch-label')).toContainText('1');
    expect((await press(llm.getByRole('button', { name: 'Next branch' }))).inMessages).toBe(true);
    await llm.locator('.llma-branch-label').focus();
    await llm.keyboard.press('Enter');
    await llm.keyboard.press('ArrowUp');
    await llm.keyboard.press('Enter');
    await expect(llm.locator('.llma-branch-label')).toContainText('1');
    await expect(llm.locator('.llma-branch-label')).toBeFocused();
    let user = llm.locator('#llma-messages .llma-msg-row.user').first();
    await user.getByRole('button', { name: 'Edit' }).focus();
    await llm.keyboard.press('Enter');
    await user.locator('textarea').fill('steady again');
    await user.locator('textarea').press('Control+Enter');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await llm.waitForTimeout(500);
    expect(await llm.evaluate(() => !!document.activeElement!.closest('#llma-messages'))).toBe(true);
    await replies.last().getByRole('button', { name: 'Delete' }).focus();
    await llm.keyboard.press('Enter');
    await expect(replies).toHaveCount(0);
    expect((await press(llm.locator('.llma-msg-retry'))).inMessages).toBe(true);
    await expect(replies).toHaveCount(1);
});

test('the companion expands from the keyboard and has no violations', async ({ llm }) => {
    expect((await api(llm, 'LLMAssistantSaveSettings', { settings: { companion: { enabled: true, expanded: false } } })).success).toBe(true);
    try {
        await reopen(llm);
        let portrait = llm.getByRole('button', { name: /expand or collapse/i });
        await expect(portrait).toBeVisible({ timeout: 30_000 });
        // The companion applies the saved settings again while the page finishes loading, which can close what was just opened: press until it stays open.
        await expect(async () => {
            await portrait.focus();
            await llm.keyboard.press('Enter');
            await expect(llm.locator('#llma-companion-input')).toBeFocused({ timeout: 2000 });
            await expect(llm.locator('#llma-companion-root')).toHaveClass(/llma-companion-expanded/, { timeout: 500 });
        }).toPass({ timeout: 30_000 });
        await audit(llm, 'companion', '#llma-companion-root');
    }
    finally {
        await api(llm, 'LLMAssistantSaveSettings', { settings: { companion: { enabled: false, expanded: false } } });
    }
});

test('the chat list works from the keyboard and keeps focus through its redraws', async ({ llm }) => {
    for (let text of ['older chat', 'newer chat']) {
        await llm.locator('#llma-new-thread-btn, .llma-empty-new-btn').locator('visible=true').first().click();
        await expect(llm.locator('#llma-messages .llma-msg-row')).toHaveCount(0);
        await send(llm, text);
        await expect(lastAssistant(llm)).toContainText(`Mock reply: ${text}`);
        await expect(llm.locator('#llma-send-btn')).toBeVisible();
    }
    let titles = llm.locator('#llma-thread-list button.llma-thread-name');
    await expect(titles).toHaveCount(2);
    await titles.first().focus();
    await llm.keyboard.press('ArrowDown');
    await expect(titles.nth(1)).toBeFocused();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-messages')).toContainText('older chat');
    await expect(titles.filter({ hasText: 'older chat' })).toBeFocused();
    await expect(titles.filter({ hasText: 'older chat' })).toHaveAttribute('aria-current', 'true');
    await llm.keyboard.press('F2');
    await llm.locator('.llma-thread-rename-input').fill('renamed by keyboard');
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-thread-list button.llma-thread-name', { hasText: 'renamed by keyboard' })).toBeFocused();
});

test('a visible focus ring follows the keyboard', async ({ llm }) => {
    await llm.locator('#llma-input').focus();
    await llm.keyboard.press('Tab');
    let ring = await llm.evaluate(() => {
        let style = getComputedStyle(document.activeElement!);
        return { style: style.outlineStyle, width: parseFloat(style.outlineWidth), inside: !!document.activeElement!.closest('#llma-container') };
    });
    expect(ring.inside).toBe(true);
    expect(ring.style).toBe('solid');
    expect(ring.width).toBeGreaterThanOrEqual(2);
});

test('Escape closes each popover and puts focus back on its button', async ({ llm }) => {
    for (let [button, panel] of [['#llma-params-btn', '#llma-params-popover'], ['#llma-export-btn', '#llma-export-menu'], ['#llma-enhance-btn', '#llma-enhance-popover']]) {
        await expect(llm.locator(button)).toHaveAttribute('aria-expanded', 'false');
        await llm.locator(button).focus();
        await llm.keyboard.press('Enter');
        await expect(llm.locator(panel)).toBeVisible();
        await expect(llm.locator(button)).toHaveAttribute('aria-expanded', 'true');
        // Opened from the keyboard, so focus is inside.
        await expect.poll(() => llm.evaluate(p => !!document.activeElement?.closest(p), panel)).toBe(true);
        await llm.keyboard.press('Escape');
        await expect(llm.locator(panel)).toBeHidden();
        await expect(llm.locator(button)).toBeFocused();
        await expect(llm.locator(button)).toHaveAttribute('aria-expanded', 'false');
    }
    await setScenarios([{ match: 'fork me', rounds: [{ text: 'first' }] }]);
    await send(llm, 'fork me');
    await expect(lastAssistant(llm)).toContainText('first');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let reply = llm.locator('.llma-msg-row.assistant').last();
    await reply.hover();
    await reply.getByRole('button', { name: 'Regenerate' }).click();
    await expect(llm.locator('.llma-branch-label')).toBeVisible();
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await llm.locator('.llma-branch-label').focus();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('.llma-branch-menu-row.active')).toBeFocused();
    await llm.keyboard.press('ArrowUp');
    await expect(llm.locator('.llma-branch-menu-row').first()).toBeFocused();
    await llm.keyboard.press('Escape');
    await expect(llm.locator('.llma-branch-menu')).toHaveCount(0);
    await expect(llm.locator('.llma-branch-label')).toBeFocused();
});

test('settings use vertical keyboard navigation, preserve the draft and return focus to the opener', async ({ llm }) => {
    await llm.locator('#llma-input').fill('Unsent chat message');
    await llm.locator('#llma-settings-btn').focus();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-settings-close')).toBeFocused();
    await llm.keyboard.press('Tab');
    await expect(llm.locator('#llma-settings-search')).toBeFocused();
    await expect(llm.locator('#llma-announcer')).toHaveCSS('visibility', 'visible');
    let general = llm.locator('.llma-modal-tab[data-tab="general"]');
    await general.focus();
    await llm.keyboard.press('ArrowDown');
    let models = llm.locator('.llma-modal-tab[data-tab="models"]');
    await expect(models).toBeFocused();
    await expect(models).toHaveAttribute('aria-selected', 'true');
    await llm.locator('#llma-settings-search').fill('personas');
    await llm.locator('#llma-settings-search').press('Enter');
    let assistants = llm.locator('.llma-modal-tab[data-tab="assistants"]');
    await expect(llm.locator('#llma-settings-search')).toHaveValue('');
    await expect(assistants).toHaveAttribute('aria-selected', 'true');
    await expect(llm.locator('#llma-settings-assistants')).toBeVisible();
    await expect(llm.locator('#llma-settings-assistants')).toHaveAttribute('role', 'tabpanel');
    await llm.keyboard.press('Control+k');
    await expect(llm.locator('#llma-settings-search')).toBeFocused();
    await llm.locator('#llma-settings-search').fill('Documents');
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-settings-knowledge')).toBeVisible();
    await llm.keyboard.press('Escape');
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    await expect(llm.locator('#llma-settings-btn')).toBeFocused();
    await expect(llm.locator('#llma-input')).toHaveValue('Unsent chat message');
});

test('the first-run guide keeps keyboard focus when it redraws, and says what happened', async ({ llm }) => {
    await openGuide(llm);
    await llm.locator('#llma-checks-summary').press('Enter');
    let recheck = llm.locator('#llma-onboarding-recheck');
    await recheck.focus();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-announcer')).toContainText('Check finished', { timeout: 30_000 });
    await expect(recheck).toBeFocused();
    let starter = (await api(llm, 'LLMAssistantGetOnboarding')).starter;
    let answer: object = { error: 'No room for it.' };
    await fakeInstall(llm, () => answer);
    await llm.locator('#llma-starter-summary').press('Enter');
    let install = llm.locator('#llma-onboarding-install');
    await install.focus();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-announcer')).toContainText('No room for it.');
    await expect(install).toBeFocused();
    // Nothing left to add: the button is disabled, and the way on has the keyboard.
    answer = { success: true, added: [{ id: 'x' }], skipped: [{ id: 'y', code: 'error', title: 'Researcher', reason: 'It could not be saved.' }], starter: { ...starter, missing: 0 } };
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-announcer')).toContainText('Added: 1. Researcher: It could not be saved.');
    await expect(install).toBeDisabled();
    await expect(llm.locator('#llma-onboarding-done')).toBeFocused();
    // One polite live region: the guide has none of its own.
    await expect(llm.locator('#llma-onboarding [aria-live], #llma-onboarding [role="status"]')).toHaveCount(0);
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-onboarding')).toBeHidden();
    await expect(llm.locator('#llma-input')).toBeFocused();
});

test('documents are attached and removed from the keyboard, and keep the focus', async ({ llm }) => {
    await listen(llm);
    let attach = llm.locator('#llma-attach-label');
    await attach.focus();
    let chooser = llm.waitForEvent('filechooser');
    await llm.keyboard.press('Enter');
    await (await chooser).setFiles(['one.txt', 'two.txt'].map(name => ({ name, mimeType: 'text/plain', buffer: Buffer.from(name) })));
    await expect(llm.locator('#llma-document-chips .llma-doc-chip')).toHaveCount(2, { timeout: 20_000 });
    await expect(llm.locator('.llma-doc-chip-reading')).toHaveCount(0, { timeout: 20_000 });
    await expect.poll(async () => (await heard(llm)).join(' ')).toContain('two.txt: attached');
    await expect(llm.locator('#llma-document-chips [aria-live]')).toHaveCount(0);
    await expect(llm.locator('#llma-document-chips')).not.toHaveAttribute('aria-live', /.*/);
    await llm.getByRole('button', { name: 'Remove one.txt' }).focus();
    await llm.keyboard.press('Enter');
    await expect(llm.getByRole('button', { name: 'Remove two.txt' })).toBeFocused();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-document-chips')).toBeHidden();
    await expect(attach).toBeFocused();
});

test('opening a popover of choices from the keyboard focuses the chosen one', async ({ llm }) => {
    await llm.locator('#llma-enhance-btn').click();
    await llm.locator('label[for="llma-enhance-chat-off"]').click();
    await llm.keyboard.press('Escape');
    await llm.locator('#llma-enhance-btn').focus();
    await llm.keyboard.press('Enter');
    await expect(llm.locator('#llma-enhance-chat-off')).toBeFocused();
});

test('usage figures work from the keyboard, and their popover gives focus back', async ({ llm }) => {
    await priceReplies(llm);
    // The built-in tools would fill this file's 4,000-token window and trim the chat, so they are off for this test.
    let builtInTools = await switchOffBuiltInTools(llm);
    try {
        await pricedExchange(llm, 'count one');
        await pricedExchange(llm, 'count two');
        let chips = llm.locator('#llma-messages .llma-usage-chip');
        await expect(chips).toHaveCount(2);
        // Like the actions, only the current message's figure is in the Tab order.
        await expect(chips.first()).toHaveAttribute('tabindex', '-1');
        await expect(chips.last()).toHaveAttribute('tabindex', '0');
        let popover = llm.locator('#popover_llma_usage');
        let edit = popover.locator('.llma-usage-edit');
        for (let opener of [chips.last(), llm.locator('#llma-usage-thread'), llm.locator('#llma-usage-warning')]) {
            await opener.focus();
            await llm.keyboard.press('Enter');
            await expect(edit).toBeFocused();
            await expect(opener).toHaveAttribute('aria-expanded', 'true');
            await llm.keyboard.press('Escape');
            await expect(popover).toBeHidden();
            await expect(opener).toBeFocused();
            await expect(opener).toHaveAttribute('aria-expanded', 'false');
        }
        // Tab past its last button closes it too.
        await llm.keyboard.press('Enter');
        await expect(edit).toBeFocused();
        await llm.keyboard.press('Tab');
        await expect(popover).toBeHidden();
        await expect(llm.locator('#llma-usage-warning')).toBeFocused();
        // Settings opened from it: saving and removing a row keep the keyboard in the tab, and closing returns to the opener.
        await chips.last().focus();
        await llm.keyboard.press('Enter');
        await expect(edit).toBeFocused();
        await llm.keyboard.press('Enter');
        await expect(llm.locator('#llma-usage-rows .llma-usage-row')).toHaveCount(1);
        await llm.waitForLoadState('networkidle');
        await llm.locator('#llma-usage-save').focus();
        await listen(llm);
        await llm.keyboard.press('Enter');
        // The budget warning follows and replaces it in the region.
        await expect.poll(async () => (await heard(llm)).join(' ')).toContain('Saved.');
        await expect(llm.locator('#llma-usage-save')).toBeFocused();
        await llm.locator('.llma-usage-remove').focus();
        await llm.keyboard.press('Enter');
        await expect(llm.locator('#llma-usage-add')).toBeFocused();
        llm.once('dialog', dialog => dialog.accept());
        await llm.keyboard.press('Escape');
        await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
        await expect(chips.last()).toBeFocused();
    }
    finally {
        await clearPrices(llm);
        await restoreTools(llm, builtInTools);
    }
});

test('the live region says when a reply starts, ends or fails, and not once per token', async ({ llm }) => {
    await listen(llm);
    let words = Array.from({ length: 40 }, (_, i) => `token${i}`).join(' ');
    await setScenarios([{ match: 'speak', rounds: [{ text: words, chunkDelayMs: 50 }] }, { match: 'break', rounds: [{ error: { status: 500, message: 'mock upstream failure' } }] }]);
    await send(llm, 'speak');
    await expect(llm.locator('#llma-messages')).toHaveAttribute('aria-busy', 'true');
    await expect(llm.locator('#llma-announcer')).toContainText('Reply complete', { timeout: 20_000 });
    await expect(llm.locator('#llma-messages')).toHaveAttribute('aria-busy', 'false');
    let said = await heard(llm);
    expect(said.length).toBeLessThanOrEqual(3);
    expect(said.join(' ')).toContain('Assistant is replying');
    expect(said.join(' ')).not.toContain('token1');
    // Nothing else in the message list is a live region.
    await expect(llm.locator('#llma-messages [aria-live], #llma-messages[aria-live], #llma-messages[role="log"]')).toHaveCount(0);
    await send(llm, 'break');
    await expect(llm.locator('#llma-announcer')).toContainText('Reply failed', { timeout: 20_000 });
});

test('reduced motion stops the animations', async ({ llm }) => {
    await llm.emulateMedia({ reducedMotion: 'reduce' });
    await setScenarios([{ match: 'still', rounds: [{ delayMs: 3000, text: 'done' }] }]);
    await send(llm, 'still');
    await expect(llm.locator('.llma-typing span').first()).toBeAttached();
    let motion = await llm.evaluate(() => ({
        dots: parseFloat(getComputedStyle(document.querySelector('.llma-typing span')!).animationDuration),
        repeats: getComputedStyle(document.querySelector('.llma-typing span')!).animationIterationCount,
        scroll: getComputedStyle(document.getElementById('llma-messages')!).scrollBehavior
    }));
    expect(motion.dots).toBeLessThan(0.01);
    expect(motion.repeats).toBe('1');
    expect(motion.scroll).toBe('auto');
});

test.describe('on a phone', () => {
    test.use({ viewport: { width: 375, height: 740 }, hasTouch: true });

    test('a document chip\'s remove button is at least 44 pixels each way', async ({ llm }) => {
        await attachDocuments(llm, 'plans.txt');
        let box = (await llm.locator('.llma-doc-chip-remove').boundingBox())!;
        expect(Math.min(box.width, box.height)).toBeGreaterThanOrEqual(43.5);
    });

    test('the first-run guide has controls at least 44 pixels each way', async ({ llm }) => {
        await openGuide(llm);
        await llm.locator('#llma-checks-summary').click();
        await llm.locator('#llma-starter-summary').click();
        let sizes = await llm.locator('#llma-onboarding button, #llma-onboarding summary').evaluateAll(buttons => buttons.map(b => ({ id: b.id, box: b.getBoundingClientRect() }))
            .map(({ id, box }) => ({ id, width: Math.round(box.width), height: Math.round(box.height) })));
        expect(sizes.length).toBeGreaterThanOrEqual(3);
        expect(sizes.filter(s => s.width < 44 || s.height < 44)).toEqual([]);
    });

    test('controls are at least 44 pixels each way and the page does not scroll sideways', async ({ llm }) => {
        await richChat(llm);
        let check = async (view: string) => {
            let small = await llm.evaluate(() => Array.from(document.querySelectorAll<HTMLElement>('#llma-container button, #llma-container select, #llma-container [role="button"], #llma-container .llma-segmented > .btn'))
                .filter(el => !el.classList.contains('llma-split-quickbutton') && el.checkVisibility({ visibilityProperty: true, opacityProperty: true }))
                .map(el => ({ el, box: el.getBoundingClientRect() }))
                // Off screen means a closed drawer.
                .filter(({ box }) => box.width > 0 && box.right > 0 && box.left < window.innerWidth)
                .filter(({ box }) => box.width < 43.5 || box.height < 43.5)
                .map(({ el, box }) => `${el.tagName}#${el.id}.${el.className} ${Math.round(box.width)}x${Math.round(box.height)}`));
            expect.soft(small, `small controls in: ${view}`).toEqual([]);
        };
        await check('chat');
        // Every control on screen is inside the screen: nothing runs off its side.
        let outside = await llm.evaluate(() => Array.from(document.querySelectorAll<HTMLElement>('.llma-main button, .llma-main select, .llma-main textarea'))
            .filter(el => el.checkVisibility({ visibilityProperty: true }) && el.getBoundingClientRect().width > 0)
            .filter(el => el.getBoundingClientRect().right > window.innerWidth + 1 || el.getBoundingClientRect().left < -1)
            .map(el => el.id || el.className));
        expect(outside).toEqual([]);
        expect(await llm.evaluate(() => document.getElementById('llma-container')!.scrollLeft)).toBe(0);
        await expect(llm.locator('#llma-send-btn')).toBeInViewport();
        await expect(llm.locator('#llma-input')).toBeInViewport();
        await llm.locator('#llma-sidebar-toggle').click();
        await expect(llm.locator('.llma-thread-item').first()).toBeInViewport();
        await llm.waitForTimeout(400);
        await check('chat list');
        await llm.keyboard.press('Escape');
        await llm.locator('#llma-settings-btn').click();
        await expect(llm.locator('#llma-settings-overlay')).toBeVisible();
        await llm.waitForTimeout(400);
        await check('settings');
    });
});
