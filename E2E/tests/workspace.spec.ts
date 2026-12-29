import { test, expect, send, lastAssistant, setScenarios, api, reopen, reopenInTheme, setSwarmTheme } from './fixtures';

test('overlapping workspace changes leave the picker and server on the last choice', async ({ llm }) => {
    let made = await api(llm, 'LLMAssistantCreateWorkspace', { name: 'switch-' + Date.now() });
    expect(made.success).toBe(true);
    await reopen(llm);
    await llm.locator('label[for="llma-mode-code"]').click();
    await setScenarios([{ match: 'switch folders', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'switch folders');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let picker = llm.locator('#llma-workspace-select');
    await expect(picker).toBeEnabled();
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let panelReads: string[] = [];
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        await gate;
        await route.fulfill({ response });
    }, { times: 1 });
    try {
        await picker.selectOption(made.id);
        await expect(picker).toBeDisabled();
        // Reproduce a second change already dispatched when the first selection locked the picker.
        await picker.evaluate((select: HTMLSelectElement) => {
            select.value = 'user:default';
            select.dispatchEvent(new Event('change', { bubbles: true }));
        });
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe(made.id);
        // Reads against the transient folder take server leases that can block the second choice.
        llm.on('request', request => {
            if (/\/API\/LLMAssistantListWorkspace(Files|Changes)$/.test(request.url())) {
                let body = request.postDataJSON();
                if (body.threadId == threadId) panelReads.push(body.expectedWorkspace);
            }
        });
    }
    finally {
        release();
    }
    await expect(picker).toBeEnabled();
    await expect(picker).toHaveValue('user:default');
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:default');
    await expect.poll(() => panelReads).toContain('user:default');
    expect(panelReads).not.toContain(made.id);
});

test('context exposes budget and editable notes for this thread', async ({ llm }) => {
    await setScenarios([{ match: 'workspace', rounds: [{ text: 'Project name.' }] }]);
    await send(llm, 'workspace');
    await expect(lastAssistant(llm)).toContainText('Project name');
    await llm.locator('#llma-ctx-open').click();
    await expect(llm.locator('#llma-context-body')).toContainText('Next request estimate');
    await llm.locator('[data-ctx-tab="memory"]').click();
    await llm.locator('[data-note="goal"]').fill('Review changes');
    await llm.locator('.llma-mem-save').click();
    await expect(llm.locator('.llma-mem-json')).toBeEditable();
    await llm.keyboard.press('Escape');
    await llm.locator('#llma-ctx-open').click();
    await llm.locator('[data-ctx-tab="memory"]').click();
    await expect(llm.locator('[data-note="goal"]')).toHaveValue('Review changes');
    await llm.setViewportSize({ width: 390, height: 844 });
    let dialog = llm.locator('.llma-context-modal');
    expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
    await llm.keyboard.press('Escape');
    await expect(llm.locator('#llma-ctx-open')).toBeFocused();
});

test('saving a profile only writes the edited override', async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    await llm.locator('#llma-profile-advanced > summary').click();
    let modelId = 'mock-model';
    await expect(llm.locator('#llma-profile-model')).toHaveValue(modelId);
    let field = llm.locator('#llma-profile-keepRecentMessages');
    await field.fill('9');
    await llm.locator('.llma-profile-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetContextProfile', { modelId })).personal).toEqual({ keepRecentMessages: 9 });
    await llm.locator('[data-inherit="keepRecentMessages"]').click();
    await llm.locator('.llma-profile-save').click();
    await expect.poll(async () => Object.keys((await api(llm, 'LLMAssistantGetContextProfile', { modelId })).personal || {})).toEqual([]);
});

test('Message limit search opens model settings and two window saves keep chat current', async ({ llm }) => {
    let modelId = 'mock-model';
    let before = (await api(llm, 'LLMAssistantGetContextProfile', { modelId })).personal;
    let fullReads = 0;
    try {
        await llm.locator('#llma-settings-btn').click();
        let search = llm.locator('#llma-settings-search');
        await search.fill('Message limit');
        await search.press('Enter');
        await expect(llm.locator('#llma-profile-model')).toHaveValue(modelId);
        llm.on('request', request => {
            if (request.url().endsWith('/API/LLMAssistantGetSettings')) fullReads++;
        });
        for (let limit of [4096, 8192]) {
            let field = llm.locator('#llma-profile-contextWindow');
            await expect(field).toBeEnabled();
            if (await field.inputValue() != String(limit)) {
                await field.fill(String(limit));
                await llm.locator('.llma-profile-save').click();
            }
            await expect.poll(() => llm.evaluate(() => (0, eval)('llmaContext.windowTokens()'))).toBe(limit);
        }
        expect(fullReads).toBe(0);
    }
    finally {
        await api(llm, 'LLMAssistantSaveContextProfile', { modelId, scope: 'personal', values: before || {} });
    }
});

test('queue sends once after completion and restores the draft on stop', async ({ llm }) => {
    await setScenarios([
        { match: 'slow reply', rounds: [{ delayMs: 4500, text: 'Finished first.' }] },
        { match: 'next question', rounds: [{ text: 'Second response.' }] }
    ]);
    let queue = llm.locator('#llma-followup');
    await send(llm, 'slow reply');
    await expect(queue).toContainText('Queue next');
    await send(llm, 'next question');
    await expect(queue).toContainText('Queued');
    await expect(lastAssistant(llm)).toContainText('Second response.', { timeout: 20000 });
    await expect(llm.locator('.llma-msg-row.user')).toHaveCount(2);
    await send(llm, 'slow reply');
    await expect(queue).toContainText('Queue next');
    await send(llm, 'keep this');
    await queue.getByText('Stop and edit').click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this');
    await expect(llm.locator('.llma-msg-row.user')).toHaveCount(3);
});

test('code panel width is independent from chat and the drawer fits on mobile', async ({ llm }) => {
    let panel = llm.locator('#llma-asst-panel');
    let width = () => panel.evaluate(el => el.clientWidth);
    await llm.locator('#llma-split-right-btn').click();
    await llm.locator('#llma-split-right [role="separator"]').press('ArrowLeft');
    let initial = await width();
    expect(initial).toBeGreaterThan(260);
    await llm.locator('label[for="llma-mode-code"]').click();
    let code = await width();
    expect(code).toBeGreaterThan(initial);
    await llm.locator('#llma-split-right [role="separator"]').press('ArrowLeft');
    expect(await width()).toBeGreaterThan(code);
    await llm.locator('label[for="llma-mode-chat"]').click();
    expect(await width()).toBe(initial);
    await llm.locator('label[for="llma-mode-code"]').click();
    expect(await width()).toBeGreaterThan(code);
    await llm.setViewportSize({ width: 390, height: 844 });
    await llm.locator('#llma-asst-toggle').click();
    await expect(panel).toHaveClass(/panel-open/);
    await expect(panel).toBeInViewport({ ratio: 0.95 });
    expect(await width()).toBeLessThan(390);
    expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
});

test('model settings use Swarm light theme controls', async ({ llm }) => {
    try {
        await reopenInTheme(llm, 'modern_light');
        await llm.locator('#llma-settings-btn').click();
        await llm.locator('.llma-modal-tab[data-tab="models"]').click();
        await llm.locator('#llma-profile-advanced > summary').click();
        await expect(llm.locator('#llma-profile-keepRecentMessages')).toBeVisible();
        await expect(llm.locator('.llma-profile-save')).toBeDisabled();
        await expect(llm.locator('.llma-settings-layout')).toHaveCSS('opacity', '1');
    }
    finally {
        await setSwarmTheme(llm, 'modern_dark');
    }
});
