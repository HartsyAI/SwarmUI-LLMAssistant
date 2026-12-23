import { test, expect, send, lastAssistant, setScenarios } from './fixtures';

test('a delayed chat selection cannot replace a new chat', async ({ llm }, testInfo) => {
    await setScenarios([{ match: 'old chat', rounds: [{ text: 'old reply marker' }] }]);
    await send(llm, 'old chat');
    await expect(lastAssistant(llm)).toContainText('old reply marker');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let id = (await llm.locator('.llma-thread-item').first().getAttribute('data-id'))!;
    await llm.locator('#llma-new-thread-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let seen = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == id) { seen = true; await gate; }
        await route.continue();
    });
    try {
        await llm.locator('.llma-thread-item').first().click();
        await expect.poll(() => seen).toBe(true);
        await llm.locator('#llma-new-thread-btn').click();
        let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == id);
        release();
        await (await response).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(0);
        await expect(llm.locator('#llma-thread-title')).toContainText('Chat with');
        await llm.screenshot({ path: testInfo.outputPath('new-chat-preserved.png') });
    } finally { release(); await llm.unroute('**/API/LLMAssistantGetThread'); }
});

test('a delayed selection cannot leave the assistant chooser', async ({ llm }) => {
    await setScenarios([{ match: 'chooser test', rounds: [{ text: 'chooser old reply' }] }]);
    await send(llm, 'chooser test');
    await expect(lastAssistant(llm)).toContainText('chooser old reply');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let id = (await llm.locator('.llma-thread-item').first().getAttribute('data-id'))!;
    await llm.locator('#llma-new-thread-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let seen = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == id) { seen = true; await gate; }
        await route.continue();
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${id}"]`).click();
        await expect.poll(() => seen).toBe(true);
        let switchAssistant = llm.locator('#llma-panel-inner [data-action="switch"]');
        if (!await switchAssistant.isVisible()) await llm.locator('#llma-asst-toggle').click();
        await switchAssistant.click();
        await expect(llm.locator('#llma-welcome')).toBeVisible();
        let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == id);
        release();
        await (await response).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        await expect(llm.locator('#llma-welcome')).toBeVisible();
    } finally { release(); await llm.unroute('**/API/LLMAssistantGetThread'); }
});

test('a delayed draft creation cannot replace the assistant chooser', async ({ llm }) => {
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let seen = false;
    await llm.route('**/API/LLMAssistantCreateThread', async route => { seen = true; await gate; await route.continue(); });
    try {
        await send(llm, 'a draft to keep');
        await expect.poll(() => seen).toBe(true);
        let switchAssistant = llm.locator('#llma-panel-inner [data-action="switch"]');
        if (!await switchAssistant.isVisible()) await llm.locator('#llma-asst-toggle').click();
        await switchAssistant.click();
        await expect(llm.locator('#llma-welcome')).toBeVisible();
        let response = llm.waitForResponse('**/API/LLMAssistantCreateThread');
        release();
        await (await response).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        await expect(llm.locator('#llma-welcome')).toBeVisible();
    } finally { release(); await llm.unroute('**/API/LLMAssistantCreateThread'); }
});

test('the latest selected chat wins when responses arrive out of order', async ({ llm }) => {
    await setScenarios([{ match: 'first question', rounds: [{ text: 'first answer' }] }, { match: 'second question', rounds: [{ text: 'second answer' }] }]);
    await send(llm, 'first question');
    await expect(lastAssistant(llm)).toContainText('first answer');
    let first = (await llm.locator('.llma-thread-item').first().getAttribute('data-id'))!;
    await llm.locator('#llma-new-thread-btn').click();
    await send(llm, 'second question');
    await expect(lastAssistant(llm)).toContainText('second answer');
    let second = (await llm.locator('.llma-thread-item').first().getAttribute('data-id'))!;
    await llm.locator('#llma-new-thread-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let seen = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == first) { seen = true; await gate; }
        await route.continue();
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${first}"]`).click();
        await expect.poll(() => seen).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${second}"]`).click();
        await expect(lastAssistant(llm)).toContainText('second answer');
        let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == first);
        release();
        await (await response).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        await expect(lastAssistant(llm)).toContainText('second answer');
        await expect(llm.locator('.llma-msg-row.user').last()).toContainText('second question');
    } finally { release(); await llm.unroute('**/API/LLMAssistantGetThread'); }

    let releaseAgain!: () => void;
    let gateAgain = new Promise<void>(resolve => releaseAgain = resolve);
    let seenAgain = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == first) { seenAgain = true; await gateAgain; }
        await route.continue();
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${first}"]`).click();
        await expect.poll(() => seenAgain).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${second}"]`).click();
        let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == first);
        releaseAgain();
        await (await response).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        await expect(lastAssistant(llm)).toContainText('second answer');
    } finally { releaseAgain(); await llm.unroute('**/API/LLMAssistantGetThread'); }

    let releaseFinal!: () => void;
    let gateFinal = new Promise<void>(resolve => releaseFinal = resolve);
    let seenFinal = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == first) { seenFinal = true; await gateFinal; }
        await route.continue();
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${first}"]`).click();
        await expect.poll(() => seenFinal).toBe(true);
        await llm.evaluate(() => (0, eval)('llmaReloadActiveThread')());
        let response = llm.waitForResponse(r => r.url().endsWith('/LLMAssistantGetThread') && r.request().postDataJSON().threadId == first);
        releaseFinal();
        await (await response).finished();
        await expect(lastAssistant(llm)).toContainText('first answer');
    } finally { releaseFinal(); await llm.unroute('**/API/LLMAssistantGetThread'); }
});
