import { test, expect, send, lastAssistant, setScenarios, api } from './fixtures';

test('branch changes reach the server in order, and dependent actions wait', async ({ llm }, testInfo) => {
    await setScenarios([{ match: 'alpha', rounds: [{ text: 'reply alpha' }] }, { match: 'beta', rounds: [{ text: 'reply beta' }] }]);
    await send(llm, 'alpha');
    await expect(lastAssistant(llm)).toContainText('reply alpha');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'beta');
    await expect(lastAssistant(llm)).toContainText('reply beta');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    const threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    const laterLeaf = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.activeLeafId;
    let release!: () => void;
    const gate = new Promise<void>(resolve => release = resolve);
    let seen = 0;
    let exports = 0;
    let directCalls = 0, uploads = 0;
    await llm.route('**/API/LLMAssistantExportThread', async route => { exports++; await route.continue(); });
    await llm.route('**/API/LLMAssistantExecuteTool', async route => { directCalls++; await route.continue(); });
    await llm.route('**/API/LLMAssistantUploadChatImage', async route => { uploads++; await route.continue(); });
    await llm.route('**/API/LLMAssistantSetActiveLeaf', async route => {
        if (++seen == 1) await gate;
        await route.continue();
    });
    try {
        const first = llm.locator('.llma-msg-row.assistant').first();
        await first.hover();
        await first.getByRole('button', { name: 'Branch from here' }).click();
        await expect.poll(() => seen).toBe(1);
        await llm.locator('.llma-msg-later').click();
        await expect(lastAssistant(llm)).toContainText('reply beta');
        expect(seen).toBe(1);
        await llm.locator('#llma-input').fill('do not lose this draft');
        await llm.locator('#llma-input').press('Enter');
        await expect(llm.locator('#llma-input')).toHaveValue('do not lose this draft');
        await expect(llm.locator('.llma-toast')).toContainText('Wait for the branch change');
        await llm.locator('#llma-export-btn').click();
        await llm.locator('#llma-export-md').click();
        await expect(llm.locator('.llma-toast')).toContainText('Wait for the branch change');
        const latest = llm.locator('.llma-msg-row.assistant').last();
        await latest.hover(); await latest.getByRole('button', { name: 'Regenerate' }).click();
        await expect(llm.locator('.llma-toast')).toContainText('Wait for the branch change');
        await llm.locator('#llma-compare-toggle').click();
        await llm.locator('#llma-input').press('Enter');
        await expect(llm.locator('#llma-input')).toHaveValue('do not lose this draft');
        await llm.locator('#llma-compare-toggle').click();
        await llm.locator('#llma-input').fill('/memory_read');
        await llm.locator('#llma-input').press('Control+Enter');
        await expect(llm.locator('#llma-tool-form')).toBeVisible();
        await llm.getByRole('button', { name: 'Run tool' }).click();
        await expect(llm.locator('#llma-tool-form')).toBeVisible();
        await llm.getByRole('button', { name: 'Cancel', exact: true }).last().click();
        await llm.locator('#llma-attach-file').setInputFiles({ name: 'one.png', mimeType: 'image/png', buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==', 'base64') });
        await llm.locator('#llma-attachment-preview').getByRole('button', { name: 'Use as Prompt' }).click();
        await expect(llm.locator('.llma-toast')).toContainText('Wait for the branch change');
        await llm.screenshot({ path: testInfo.outputPath('branch-saving.png') });
        release();
        await expect.poll(() => seen).toBe(2);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.activeLeafId).toBe(laterLeaf);
        expect(exports).toBe(0);
        expect(directCalls).toBe(0);
        expect(uploads).toBe(0);
        await expect.poll(() => llm.evaluate((id) => (0, eval)('llmaLeafCoordinator').blocked(id), threadId)).toBe(false);
        await llm.locator('#llma-export-btn').click();
        const [download] = await Promise.all([llm.waitForEvent('download'), llm.locator('#llma-export-md').click()]);
        const chunks: Buffer[] = [];
        for await (const chunk of await download.createReadStream()) chunks.push(chunk as Buffer);
        expect(Buffer.concat(chunks).toString('utf8')).toContain('reply beta');
        expect(exports).toBe(1);
        await llm.reload();
        await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
        await llm.locator(`.llma-thread-item[data-id="${threadId}"]`).click();
        await expect(lastAssistant(llm)).toContainText('reply beta');
    } finally { release(); await llm.unroute('**/API/LLMAssistantSetActiveLeaf'); await llm.unroute('**/API/LLMAssistantExportThread'); await llm.unroute('**/API/LLMAssistantExecuteTool'); await llm.unroute('**/API/LLMAssistantUploadChatImage'); }
});

test('reopening waits for a delete and a branch choice cannot pass it', async ({ llm }) => {
    await setScenarios([{ match: 'one', rounds: [{ text: 'reply one' }] }, { match: 'two', rounds: [{ text: 'reply two' }] }]);
    await send(llm, 'one'); await expect(lastAssistant(llm)).toContainText('reply one');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'two'); await expect(lastAssistant(llm)).toContainText('reply two');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    const id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let release!: () => void;
    const gate = new Promise<void>(resolve => release = resolve);
    let held = false, selections = 0;
    await llm.route('**/API/LLMAssistantDeleteMessage', async route => { held = true; await gate; await route.continue(); });
    await llm.route('**/API/LLMAssistantSetActiveLeaf', async route => { selections++; await route.continue(); });
    try {
        const last = llm.locator('.llma-msg-row.assistant').last();
        await last.hover(); await last.getByRole('button', { name: 'Delete' }).click();
        await expect.poll(() => held).toBe(true);
        const first = llm.locator('.llma-msg-row.assistant').first();
        await first.hover(); await first.getByRole('button', { name: 'Branch from here' }).click();
        expect(selections).toBe(0);
        await expect(llm.locator('.llma-toast')).toContainText('current chat action');
        await llm.locator('#llma-new-thread-btn').click();
        await llm.locator(`.llma-thread-item[data-id="${id}"]`).click();
        await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(0);
        release();
        await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(1);
        await expect(lastAssistant(llm)).toContainText('reply one');
    } finally { release(); await llm.unroute('**/API/LLMAssistantDeleteMessage'); await llm.unroute('**/API/LLMAssistantSetActiveLeaf'); }
});

test('a failed last choice stays blocked until the server branch is recovered', async ({ llm }) => {
    await setScenarios([{ match: 'one', rounds: [{ text: 'reply one' }] }, { match: 'two', rounds: [{ text: 'reply two' }] }]);
    await send(llm, 'one'); await expect(lastAssistant(llm)).toContainText('reply one');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'two'); await expect(lastAssistant(llm)).toContainText('reply two');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let recovering = false;
    await llm.route('**/API/LLMAssistantSetActiveLeaf', route => route.fulfill({ json: { success: false, error: 'Test failed branch' } }));
    await llm.route('**/API/LLMAssistantGetThread', async route => { recovering = true; await gate; await route.continue(); });
    try {
        let first = llm.locator('.llma-msg-row.assistant').first();
        await first.hover(); await first.getByRole('button', { name: 'Branch from here' }).click();
        await expect.poll(() => recovering).toBe(true);
        await llm.locator('#llma-input').fill('keep during recovery');
        await llm.locator('#llma-input').press('Enter');
        await expect(llm.locator('#llma-input')).toHaveValue('keep during recovery');
        release();
        await expect(lastAssistant(llm)).toContainText('reply two');
        await expect(llm.locator('#llma-input')).toHaveValue('keep during recovery');
    } finally { release(); await llm.unroute('**/API/LLMAssistantGetThread'); await llm.unroute('**/API/LLMAssistantSetActiveLeaf'); }
});

test('failed reconciliation blocks actions until reopening the chat', async ({ llm }) => {
    await setScenarios([{ match: 'one', rounds: [{ text: 'reply one' }] }, { match: 'two', rounds: [{ text: 'reply two' }] }]);
    await send(llm, 'one'); await expect(lastAssistant(llm)).toContainText('reply one');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'two'); await expect(lastAssistant(llm)).toContainText('reply two');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    const id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.route('**/API/LLMAssistantSetActiveLeaf', route => route.fulfill({ json: { success: false, error: 'Test branch failed' } }), { times: 1 });
    await llm.route('**/API/LLMAssistantGetThread', route => route.abort('failed'), { times: 1 });
    let first = llm.locator('.llma-msg-row.assistant').first();
    await first.hover(); await first.getByRole('button', { name: 'Branch from here' }).click();
    await expect(llm.locator('.llma-toast')).toContainText('Failed to switch branch');
    await expect.poll(() => llm.evaluate((id) => (0, eval)('llmaLeafCoordinator').unconfirmed.has(id) && !(0, eval)('llmaLeafCoordinator').writes.has(id), id)).toBe(true);
    await llm.locator('#llma-input').fill('keep this');
    await llm.locator('#llma-input').press('Enter');
    await expect(llm.locator('.llma-toast')).toContainText('Could not confirm the branch');
    await expect(llm.locator('#llma-input')).toHaveValue('keep this');
    await llm.locator(`.llma-thread-item[data-id="${id}"]`).click();
    await expect(lastAssistant(llm)).toContainText('reply two');
    await expect.poll(() => llm.evaluate((id) => (0, eval)('llmaLeafCoordinator').blocked(id), id)).toBe(false);
});

test('reopening a chat waits for its pending branch write', async ({ llm }) => {
    await setScenarios([{ match: 'one', rounds: [{ text: 'reply one' }] }, { match: 'two', rounds: [{ text: 'reply two' }] }]);
    await send(llm, 'one'); await expect(lastAssistant(llm)).toContainText('reply one');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'two'); await expect(lastAssistant(llm)).toContainText('reply two');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    const id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let release!: () => void;
    const gate = new Promise<void>(resolve => release = resolve);
    let held = false;
    await llm.route('**/API/LLMAssistantSetActiveLeaf', async route => { held = true; await gate; await route.continue(); });
    try {
        let first = llm.locator('.llma-msg-row.assistant').first();
        await first.hover(); await first.getByRole('button', { name: 'Branch from here' }).click();
        await expect.poll(() => held).toBe(true);
        await llm.locator('#llma-new-thread-btn').click();
        await llm.locator(`.llma-thread-item[data-id="${id}"]`).click();
        await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(0);
        release();
        await expect(lastAssistant(llm)).toContainText('reply one');
        await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(1);
    } finally { release(); await llm.unroute('**/API/LLMAssistantSetActiveLeaf'); }
});
