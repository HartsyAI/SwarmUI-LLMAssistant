import { test, expect, send, lastAssistant, setScenarios, api, reopen } from './fixtures';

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

for (const operation of ['title refresh', 'branch selection', 'title refresh after reopening']) {
    test(`a delayed ${operation} leaves the selected chat's title and export intact`, async ({ llm }) => {
        await setScenarios([
            { match: 'Alpha question', rounds: [{ text: 'Alpha answer' }] },
            { match: 'Beta question', rounds: [{ text: 'Beta answer' }] },
            { match: 'one more question', rounds: [{ text: 'Follow-up answer' }] }
        ]);
        async function create(title: string) {
            const { threadId } = await api(llm, 'LLMAssistantRunTurn', { message: title + ' question' });
            expect((await api(llm, 'LLMAssistantRenameThread', { threadId, title })).success).toBe(true);
            return threadId;
        }
        const alpha = await create('Alpha');
        const beta = await create('Beta');
        await reopen(llm);
        await llm.locator(`.llma-thread-item[data-id="${alpha}"]`).click();
        await expect(lastAssistant(llm)).toContainText('Alpha answer');

        // Let the server finish the first chat's operation, but hold its reply until the second chat is open.
        const endpoint = operation == 'branch selection' ? 'LLMAssistantSetActiveLeaf' : 'LLMAssistantGetThread';
        let release!: () => void;
        const gate = new Promise<void>(resolve => release = resolve);
        let held = false;
        await llm.route('**/API/' + endpoint, async route => {
            if (route.request().postDataJSON().threadId != alpha || held) {
                return route.continue();
            }
            const response = await route.fetch();
            held = true;
            await gate;
            await route.fulfill({ response });
        });
        try {
            if (operation != 'branch selection') {
                await send(llm, 'one more question');
                await expect(lastAssistant(llm)).toContainText('Follow-up answer');
            }
            else {
                const reply = llm.locator('.llma-msg-row.assistant').first();
                await reply.hover();
                await reply.getByRole('button', { name: 'Branch from here' }).click();
            }
            await expect.poll(() => held).toBe(true);
            await llm.locator(`.llma-thread-item[data-id="${beta}"]`).click();
            await expect(lastAssistant(llm)).toContainText('Beta answer');
            const reopened = operation == 'title refresh after reopening';
            if (reopened) {
                const oldRow = llm.locator(`.llma-thread-item[data-id="${alpha}"]`);
                await oldRow.locator('.llma-thread-name').press('F2');
                await oldRow.locator('.llma-thread-rename-input').fill('Updated title');
                await llm.keyboard.press('Enter');
                await expect(oldRow.locator('.llma-thread-name')).toHaveText('Updated title');
                await oldRow.click();
                await expect(llm.locator('#llma-thread-title')).toHaveText('Updated title');
            }
            const delayed = llm.waitForResponse(r => r.url().endsWith('/' + endpoint) && r.request().postDataJSON().threadId == alpha);
            release();
            await (await delayed).finished();
            await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
            await expect(llm.locator('#llma-thread-title')).toHaveText(reopened ? 'Updated title' : 'Beta');
            await expect(lastAssistant(llm)).toContainText(reopened ? 'Follow-up answer' : 'Beta answer');

            await llm.locator('#llma-export-btn').click();
            const [file] = await Promise.all([llm.waitForEvent('download'), llm.locator('#llma-export-txt').click()]);
            const chunks: Buffer[] = [];
            for await (const chunk of await file.createReadStream()) {
                chunks.push(chunk as Buffer);
            }
            const text = Buffer.concat(chunks).toString('utf8');
            expect(text).toContain(reopened ? 'Updated title' : 'Beta');
            expect(text).toContain(reopened ? 'Alpha question' : 'Beta question');
            expect(text).toContain(reopened ? 'Follow-up answer' : 'Beta answer');
            expect(text).not.toContain(reopened ? 'Beta' : 'Alpha');
        }
        finally {
            release();
            await llm.unroute('**/API/' + endpoint);
        }
    });
}

test('reselecting a branch ignores the first selection’s late error', async ({ llm }) => {
    await setScenarios([{ match: 'choose branch', rounds: [{ text: 'original answer' }] }]);
    await send(llm, 'choose branch');
    await expect(lastAssistant(llm)).toContainText('original answer');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    const path = '**/API/LLMAssistantSetActiveLeaf';
    let release!: () => void;
    const gate = new Promise<void>(resolve => release = resolve);
    let held = false;
    await llm.route(path, async route => {
        held = true;
        await gate;
        await route.fulfill({ json: { success: false, error: 'Superseded branch error' } });
    }, { times: 1 });
    const fork = async () => {
        const row = llm.locator('.llma-msg-row.user').first();
        await row.hover();
        await row.getByRole('button', { name: 'Branch from here' }).click();
    };
    try {
        await fork();
        await expect.poll(() => held).toBe(true);
        await Promise.all([llm.waitForResponse(path), llm.locator('.llma-msg-later').click()]);
        await Promise.all([llm.waitForResponse(path), fork()]);
        await expect(llm.locator('.llma-toast')).toContainText('Your next message starts a new branch');
        const first = llm.waitForResponse(path);
        release();
        await (await first).finished();
        await llm.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => resolve())));
        expect(await llm.locator('.llma-toast.error').count()).toBe(0);
        await expect(llm.locator('.llma-msg-later')).toBeVisible();
    }
    finally {
        release();
    }
});
