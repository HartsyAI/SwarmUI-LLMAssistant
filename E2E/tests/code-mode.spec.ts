import { test, expect, send, lastAssistant, setScenarios, mockRequests, api, turn, toolResults, enableCodeToolsGlobally, reopen, setMode, resetCodeTools } from './fixtures';
import type { Locator, Page } from '@playwright/test';
import os from 'node:os';

test.setTimeout(120_000);

// Code mode in the interface: the Chat / Code switch, the workspace picker, the Workspace panel (files and tasks), diff rows in the transcript,
// the plan card and the chat list's code badge. A chat in code mode brings the code tools itself, so most specs leave every assistant's tool list alone.

test.beforeEach(async ({ llm }) => {
    let listed = await api(llm, 'LLMAssistantGetWorkspaces');
    test.skip(!listed.canUseCode, 'This user does not hold llm_code_mode.');
    await enableCodeToolsGlobally(llm);
    await reopen(llm);
});

test.afterEach(async ({ llm }) => {
    await resetCodeTools(llm);
});

const codeSwitch = (page: Page) => page.locator('label[for="llma-mode-code"]');

/** Switches to Code mode before a first message. */
async function goCode(page: Page) {
    await codeSwitch(page).click();
    await expect(page.locator('#llma-mode-code')).toBeChecked();
}

test('the Code segment is on for a user who may use it, and switching shows the workspace controls', async ({ llm }) => {
    await expect(llm.locator('#llma-mode-code')).toBeEnabled();
    await expect(llm.locator('#llma-workspace-select')).toBeHidden();
    await goCode(llm);
    await expect(llm.locator('#llma-container')).toHaveClass(/llma-code-mode/);
    await expect(llm.locator('#llma-workspace-select')).toBeVisible();
    await expect(llm.locator('.llma-panel-header-label')).toHaveText('Workspace');
    await expect(llm.locator('.llma-code-tabs .nav-link')).toHaveText(['Files', 'Changes', 'Terminal', 'Tasks']);
    // A coding session starts careful: changes and commands ask first.
    await expect(llm.locator('#llma-approval-ask')).toBeChecked();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.locator('#llma-container')).not.toHaveClass(/llma-code-mode/);
    await expect(llm.locator('.llma-panel-header-label')).toHaveText('Assistant');
    await expect(llm.locator('#llma-workspace-select')).toBeHidden();
});

test('the mode switch shows only chats of that mode', async ({ llm }) => {
    await setScenarios([{ match: 'plain', rounds: [{ text: 'Plain reply.' }] }, { match: 'coding', rounds: [{ text: 'Code reply.' }] }]);
    await send(llm, 'plain');
    await expect(lastAssistant(llm)).toContainText('Plain reply.');
    await llm.locator('#llma-new-thread-btn').click();
    await goCode(llm);
    await send(llm, 'coding');
    await expect(lastAssistant(llm)).toContainText('Code reply.');

    let threads = (await api(llm, 'LLMAssistantGetThreads')).threads as any[];
    expect(threads.map(t => t.mode).sort()).toEqual(['chat', 'code']);
    let chatId = threads.find(t => t.mode == 'chat').id;
    let codeId = threads.find(t => t.mode == 'code').id;
    let items = llm.locator('.llma-thread-item');
    await expect(items).toHaveCount(1);
    await expect(llm.locator('.llma-thread-item .llma-thread-mode-badge')).toHaveCount(1);
    await expect(llm.locator('.llma-thread-item.active .llma-thread-mode-badge')).toHaveText('code');
    await expect(llm.locator(`.llma-thread-item[data-id="${codeId}"]`)).toBeVisible();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(items).toHaveCount(1);
    await expect(llm.locator(`.llma-thread-item[data-id="${chatId}"]`)).toBeVisible();
});

test('a saved Code chat is not shown as Chat when Code permission is unavailable', async ({ llm }) => {
    await setScenarios([{ match: 'private code marker', rounds: [{ text: 'Private code reply.' }] }]);
    await goCode(llm);
    await send(llm, 'private code marker');
    await expect(lastAssistant(llm)).toContainText('Private code reply.');
    let codeId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await reopen(llm);
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await expect(llm.locator('#llma-messages')).toContainText('private code marker');
    expect((await api(llm, 'LLMAssistantSetSessionState', { state: { activeThreadId: codeId } })).success).toBe(true);
    // Simulate a later permission change; the server's Code-mode permission remains authoritative in production.
    await llm.route('**/API/LLMAssistantGetWorkspaces', route => route.fulfill({ json: { canUseCode: false, canManageRoots: false, workspaces: [] } }));
    try {
        await reopen(llm);
        await expect(llm.locator('#llma-input')).toBeVisible();
        await expect(llm.locator('#llma-mode-code')).toBeDisabled();
        await expect(llm.locator('#llma-mode-chat')).toBeChecked();
        await expect(llm.locator('.llma-thread-item')).toHaveCount(0);
        await expect(llm.locator('#llma-messages')).not.toContainText('private code marker');
        await llm.evaluate(id => (0, eval)('llmaSwitchThread')(id), codeId);
        await expect(llm.locator('.llma-toast')).toContainText('Code mode needs the LLM Code Mode permission');
        await expect(llm.locator('#llma-messages')).not.toContainText('private code marker');
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: codeId })).thread.mode).toBe('code');
        expect((await api(llm, 'LLMAssistantGetSessionState')).state.activeThreadId).toBe(codeId);
    }
    finally {
        await llm.unroute('**/API/LLMAssistantGetWorkspaces');
    }
});

test('a new coding chat keeps its displayed workspace through first-message approval', async ({ llm }, testInfo) => {
    let name = 'draft-' + Date.now();
    let created = await api(llm, 'LLMAssistantCreateWorkspace', { name });
    expect(created.success, JSON.stringify(created)).toBe(true);
    await reopen(llm);
    await goCode(llm);
    let picker = llm.locator('#llma-workspace-select');
    await picker.selectOption('user:' + name);
    await setScenarios([
        turn('start first', [], 'First ready.'),
        turn('write in new chat', [{ name: 'code_write', arguments: { path: 'draft-workspace.txt', content: 'correct workspace' } }], 'Written.')
    ]);
    await send(llm, 'start first');
    await expect(lastAssistant(llm)).toContainText('First ready.');
    await expect(llm.locator('.llma-code-add-instructions')).toBeVisible();
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('.llma-code-add-instructions')).toHaveCount(0);
    await expect(picker).toHaveValue('user:' + name);
    await setMode(llm, 'ask');
    await send(llm, 'write in new chat');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval).toContainText('Workspace: ' + name);
    await expect(picker).toHaveValue('user:' + name);
    await expect(llm.locator('.llma-code-add-instructions')).toBeVisible();
    await llm.screenshot({ path: testInfo.outputPath('draft-workspace-approval.png') });
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:' + name);
    await approval.locator('button[data-decision=allow]').click();
    await expect(lastAssistant(llm)).toContainText('Written.');
    await expect(llm.locator('.llma-code-tree')).toContainText('draft-workspace.txt');
    let listed = await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId });
    expect(JSON.stringify(listed)).toContain('draft-workspace.txt');
});

test('a failed project chat creation stops the first send and retries safely', async ({ llm }) => {
    let name = 'retry-' + Date.now();
    expect((await api(llm, 'LLMAssistantCreateWorkspace', { name })).success).toBe(true);
    await reopen(llm);
    await goCode(llm);
    let picker = llm.locator('#llma-workspace-select');
    await picker.selectOption('user:' + name);
    await setScenarios([turn('retry workspace', [{ name: 'code_write', arguments: { path: 'retry.txt', content: 'ok' } }], 'Retried.')]);
    let attempts = 0;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        attempts++;
        if (attempts == 1) {
            await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: false, error: 'Workspace unavailable' }) });
        }
        else {
            await route.continue();
        }
    });
    await setMode(llm, 'ask');
    await send(llm, 'retry workspace');
    await expect(llm.locator('#llma-input')).toHaveValue('retry workspace');
    await expect(picker).toHaveValue('user:' + name);
    await expect(llm.locator('.llma-tool-approval')).toHaveCount(0);
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('retry workspace'))).toHaveLength(0);
    await llm.locator('#llma-input').press('Enter');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval).toContainText('Workspace: ' + name);
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:' + name);
    await approval.locator('button[data-decision=allow]').click();
    await expect(lastAssistant(llm)).toContainText('Retried.');
    expect(attempts).toBe(2);
});

/** A click during preparation must leave the draft's one send in its own workspace. */
async function expectSeparateSend(page: Page, existingId: string, original: string, draft: string, workspace: string) {
    await expect(lastAssistant(page)).toContainText('Draft sent.');
    await expect(page.locator('#llma-send-btn')).toBeVisible();
    let newId = await page.evaluate(() => (0, eval)('LLMAState').activeThreadId);
    expect(newId).toBeTruthy();
    expect(newId).not.toBe(existingId);
    expect((await api(page, 'LLMAssistantGetThreads')).threads).toHaveLength(2);
    for (let [threadId, expectedMessage, expectedWorkspace] of [[existingId, original, 'user:default'], [newId, draft, workspace]]) {
        let thread = (await api(page, 'LLMAssistantGetThread', { threadId })).thread;
        expect(thread.workspace || 'user:default').toBe(expectedWorkspace);
        expect(thread.messages.filter((m: any) => m.role == 'user').map((m: any) => m.content)).toEqual([expectedMessage]);
    }
    await page.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
    await expect(lastAssistant(page)).toContainText('Ready.');
    await expect(page.locator('#llma-workspace-select')).toHaveValue('user:default');
    await expect(page.locator('#llma-input')).toHaveValue('');
    await page.locator('#llma-new-thread-btn').click();
    await expect(page.locator('#llma-input')).toHaveValue('');
}

test('switching chats while saving draft settings is blocked and keeps the draft workspace separate', async ({ llm }) => {
    let name = 'race-' + Date.now();
    expect((await api(llm, 'LLMAssistantCreateWorkspace', { name })).success).toBe(true);
    await reopen(llm);
    await goCode(llm);
    await setScenarios([turn('existing chat', [], 'Ready.'), turn('delayed first send', [], 'Draft sent.')]);
    await send(llm, 'existing chat');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let existingId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('#llma-workspace-select').selectOption('user:' + name);
    await llm.locator('#llma-tools-toggle-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let reached = false;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        // The chat and its tool override are already saved. Delay only the acknowledgement.
        let response = await route.fetch();
        reached = true;
        await gate;
        await route.fulfill({ response });
    });
    try {
        await send(llm, 'delayed first send');
        await expect.poll(() => reached).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
        await expect(llm.locator('.llma-toast')).toContainText('finish preparing before switching chats');
        await expect(llm.locator('#llma-workspace-select')).toHaveValue('user:' + name);
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('delayed first send'))).toHaveLength(0);
    }
    finally {
        release();
    }
    await expectSeparateSend(llm, existingId, 'existing chat', 'delayed first send', 'user:' + name);
});

test('switching chats before creation returns is blocked until the new chat receives its draft', async ({ llm }) => {
    await goCode(llm);
    await setScenarios([turn('original chat', [], 'Ready.'), turn('pending draft', [], 'Draft sent.')]);
    await send(llm, 'original chat');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let existingId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-new-thread-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let reached = false;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        reached = true;
        await gate;
        await route.continue();
    });
    try {
        await send(llm, 'pending draft');
        await expect.poll(() => reached).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
        await expect(llm.locator('.llma-toast')).toContainText('finish preparing before switching chats');
        expect(await llm.evaluate(() => (0, eval)('LLMAState').activeThreadId)).toBeNull();
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('pending draft'))).toHaveLength(0);
    }
    finally {
        release();
    }
    await expectSeparateSend(llm, existingId, 'original chat', 'pending draft', 'user:default');
});

test('failed creation after a blocked switch keeps the unsent draft out of the other chat', async ({ llm }) => {
    await goCode(llm);
    await setScenarios([turn('safe chat', [], 'Ready.')]);
    await send(llm, 'safe chat');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let existingId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-new-thread-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let reached = false;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        reached = true;
        await gate;
        await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: false, error: 'Creation failed' }) });
    });
    try {
        await send(llm, 'failed draft');
        await expect.poll(() => reached).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
        await expect(llm.locator('.llma-toast')).toContainText('finish preparing before switching chats');
        expect(await llm.evaluate(() => (0, eval)('LLMAState').activeThreadId)).toBeNull();
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('failed draft'))).toHaveLength(0);
    }
    finally {
        release();
    }
    // Swarm routes an error response through llmaRequest's rejection handler.
    await expect(llm.locator('.llma-toast.error')).toHaveText('Failed to create chat');
    await expect(llm.locator('#llma-input')).toHaveValue('failed draft');
    expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(1);
    await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
    await expect(lastAssistant(llm)).toContainText('Ready.');
    await expect(llm.locator('#llma-input')).toHaveValue('');
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('failed draft'))).toHaveLength(0);
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('failed draft');
});

test('switching modes leaves the old chat unchanged and keeps its unsent text', async ({ llm }) => {
    await setScenarios([{ match: 'hello', rounds: [{ text: 'Hi.' }] }]);
    await send(llm, 'hello');
    await expect(lastAssistant(llm)).toContainText('Hi.');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('chat');

    await llm.locator('#llma-input').fill('unsent chat text');
    await goCode(llm);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('chat');
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await expect(llm.locator('#llma-workspace-select')).toBeVisible();
    await llm.locator('#llma-input').fill('unsent code text');
    await llm.locator('label[for="llma-mode-chat"]').click();
    await llm.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-input')).toHaveValue('unsent chat text');
    await goCode(llm);
    await expect(llm.locator('#llma-input')).toHaveValue('unsent code text');
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('chat');
    // The server refuses an unknown mode.
    expect((await api(llm, 'LLMAssistantSetThreadMode', { threadId, mode: 'agent' })).success).toBe(false);
});

test('new chat and assistant selection preserve an open chat draft', async ({ llm }) => {
    await setScenarios([{ match: 'draft hello', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'draft hello');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let row = llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`);
    await llm.locator('#llma-input').fill('keep this draft');
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await row.click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this draft');
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('#llma-input').fill('new chat draft');
    await row.click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this draft');
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('new chat draft');
    await row.click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this draft');
    let switchAssistant = llm.locator('#llma-panel-inner [data-action="switch"]');
    if (!await switchAssistant.isVisible()) await llm.locator('#llma-asst-toggle').click();
    await switchAssistant.click();
    await llm.locator('.llma-asst-card[data-assistant-id="default"]').click();
    await expect(llm.locator('#llma-input')).toHaveValue('new chat draft');
    await row.click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this draft');
});

test('message search and its counts follow the selected mode', async ({ llm }) => {
    await setScenarios([{ match: 'quokka', rounds: [{ text: 'Found it.' }] }]);
    await send(llm, 'quokka in the chat');
    await expect(lastAssistant(llm)).toContainText('Found it.');
    let chatId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await goCode(llm);
    await send(llm, 'quokka in the code session');
    await expect(lastAssistant(llm)).toContainText('Found it.');
    let codeId = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.id != chatId).id;
    await api(llm, 'LLMAssistantRenameThread', { threadId: chatId, title: 'Regular notes' });
    await api(llm, 'LLMAssistantRenameThread', { threadId: codeId, title: 'Workspace notes' });
    await reopen(llm);
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await llm.locator('#llma-thread-search').fill('quokka');
    await expect(llm.locator('.llma-search-status')).toHaveText('1 chat');
    await expect(llm.locator('.llma-thread-item')).toHaveCount(1);
    await expect(llm.locator(`.llma-thread-item[data-id="${codeId}"]`)).toBeVisible();
    let release!: () => void;
    let delayed = new Promise<void>(resolve => { release = resolve; });
    let reached = false;
    await llm.route('**/API/LLMAssistantSearchThreads', async route => {
        if (route.request().postDataJSON().mode == 'code') {
            reached = true;
            await delayed;
        }
        await route.continue();
    });
    let oldResponse = llm.waitForResponse(r => r.url().includes('LLMAssistantSearchThreads')
        && r.request().postDataJSON().mode == 'code' && r.request().postDataJSON().query == 'quok');
    try {
        await llm.locator('#llma-thread-search').fill('quok');
        await expect.poll(() => reached).toBe(true);
        await llm.locator('label[for="llma-mode-chat"]').click();
        await expect(llm.locator('.llma-search-status')).toHaveText('1 chat');
        await expect(llm.locator('.llma-thread-item')).toHaveCount(1);
        await expect(llm.locator(`.llma-thread-item[data-id="${chatId}"]`)).toBeVisible();
    }
    finally {
        release();
    }
    await oldResponse;
    await llm.unroute('**/API/LLMAssistantSearchThreads');
    await expect(llm.locator(`.llma-thread-item[data-id="${chatId}"]`)).toBeVisible();
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: codeId })).thread.mode).toBe('code');
});

test('a mode switch cannot interrupt a generating chat or carry a draft attachment away', async ({ llm }) => {
    test.setTimeout(120_000);
    // Only the chat turn should wait. The follow-up title prompt also contains the user text.
    await setScenarios([{ regex: '^slow hello$', rounds: [{ text: 'Finished.', delayMs: 30000 }] }]);
    await send(llm, 'slow hello');
    await expect(llm.locator('#llma-stop-btn')).toBeVisible();
    let busyId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.evaluate(id => (0, eval)('llmaCodeMode').convertThread(id), busyId);
    await expect(llm.locator('.llma-toast')).toContainText('Stop generation before moving this chat');
    await expect(llm.locator('.llma-mode-dialog')).toHaveCount(0);
    await codeSwitch(llm).click();
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    await expect(lastAssistant(llm)).toContainText('Finished.', { timeout: 45_000 });
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'draft.txt', mimeType: 'text/plain', buffer: Buffer.from('private draft') });
    await expect(llm.locator('#llma-document-chips')).toContainText('draft.txt');
    await codeSwitch(llm).click();
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    await expect(llm.locator('#llma-document-chips')).toContainText('draft.txt');
});

test('an image still being read cannot be sent or carried into another mode', async ({ llm }) => {
    await setScenarios([{ match: 'image alpha', rounds: [{ text: 'Alpha reply.' }] }, { match: 'image beta', rounds: [{ text: 'Beta reply.' }] }]);
    await send(llm, 'image alpha');
    await expect(lastAssistant(llm)).toContainText('Alpha reply.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'image beta');
    await expect(lastAssistant(llm)).toContainText('Beta reply.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let activeId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let other = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Other chat', mode: 'chat' });
    await llm.evaluate(() => (0, eval)('llmaLoadThreads')());
    await llm.evaluate(() => {
        let original = (window as any).llmaFileToBase64;
        (window as any).llmaFileToBase64 = (file: File) => new Promise(resolve => {
            (window as any).finishImageRead = () => original(file).then(resolve);
        });
    });
    let png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'pending.png', mimeType: 'image/png', buffer: png });
    await expect.poll(() => llm.evaluate(() => typeof (window as any).finishImageRead)).toBe('function');
    await codeSwitch(llm).click();
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    await expect(llm.locator('.llma-toast')).toContainText('Wait for the attachment');
    let firstReply = llm.locator('#llma-messages .llma-msg-row.assistant').first();
    await firstReply.hover();
    await firstReply.locator('.llma-msg-actions').getByRole('button', { name: 'Branch from here', exact: true }).click();
    await expect(llm.locator('#llma-messages .llma-msg-row')).toHaveCount(4);
    await llm.locator(`.llma-thread-item[data-id="${other.thread.id}"] .llma-thread-name`).click();
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: activeId })).thread.messages).toHaveLength(4);
    await expect(llm.locator('#llma-messages')).toContainText('Beta reply.');
    await llm.locator('#llma-input').fill('do not send yet');
    await llm.locator('#llma-input').press('Enter');
    await expect(llm.locator('#llma-input')).toHaveValue('do not send yet');
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: activeId })).thread.messages).toHaveLength(4);
    await llm.evaluate(() => (window as any).finishImageRead());
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await llm.locator('.llma-attachment-remove').click();
    await goCode(llm);
    await expect(llm.locator('#llma-input')).toHaveValue('');
});

test('switching modes clears bulk selection instead of retaining hidden chats', async ({ llm }) => {
    await setScenarios([{ match: 'selection', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'selection chat');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let chatId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await goCode(llm);
    await send(llm, 'selection code');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    await llm.locator('label[for="llma-mode-chat"]').click();
    await llm.locator('#llma-thread-select-toggle').click();
    await llm.locator(`.llma-thread-item[data-id="${chatId}"] .llma-thread-checkbox`).check();
    await expect(llm.locator('#llma-bulk-bar')).toBeVisible();
    await goCode(llm);
    await expect(llm.locator('#llma-thread-select-toggle')).toHaveAttribute('aria-pressed', 'false');
    await expect(llm.locator('#llma-bulk-bar')).toBeHidden();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await llm.locator('#llma-thread-select-toggle').click();
    await expect(llm.locator(`.llma-thread-item[data-id="${chatId}"] .llma-thread-checkbox`)).not.toBeChecked();
    expect((await api(llm, 'LLMAssistantGetThreads')).threads.some((t: any) => t.id == chatId)).toBe(true);
});

test('an attachment in a new draft is not carried into another new chat or assistant', async ({ llm }) => {
    await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Existing', mode: 'chat' });
    await llm.evaluate(() => (0, eval)('llmaLoadThreads')());
    await llm.locator('#llma-input').fill('draft with attachment');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'draft.txt', mimeType: 'text/plain', buffer: Buffer.from('draft document') });
    await expect(llm.locator('#llma-document-chips')).toContainText('draft.txt');
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('.llma-toast')).toContainText('Send or remove the attachment');
    await expect(llm.locator('#llma-input')).toHaveValue('draft with attachment');
    let switchAssistant = llm.locator('#llma-panel-inner [data-action="switch"]');
    if (!await switchAssistant.isVisible()) await llm.locator('#llma-asst-toggle').click();
    await switchAssistant.click();
    await expect(llm.locator('#llma-welcome')).toBeHidden();
    await expect(llm.locator('#llma-document-chips')).toContainText('draft.txt');
});

test('an imported chat opens in Chat mode even when imported from Code mode', async ({ llm }) => {
    await goCode(llm);
    await llm.locator('#llma-import-file').setInputFiles({
        name: 'import.json', mimeType: 'application/json',
        buffer: Buffer.from(JSON.stringify({ title: 'Imported chat', messages: [{ role: 'user', content: 'Imported text' }] }))
    });
    await llm.locator('#llma-import-confirm').click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Imported chat');
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    await expect(llm.locator('.llma-thread-item')).toContainText('Imported chat');
    let thread = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.title == 'Imported chat');
    expect(thread.mode).toBe('chat');
});

/** Conversion invalidates the old scope. Accept only the default workspace after checking its folders. */
async function confirmConvertedWorkspace(page: Page, target: Locator) {
    await Promise.all([
        page.waitForEvent('dialog').then(async dialog => {
            try {
                expect(dialog.type()).toBe('confirm');
                expect(dialog.message()).toMatch(/^Confirm the current workspace before this Code chat can run: user:default\n\nAuthorized folders:\nuser:default: .+$/);
            }
            catch (error) {
                await dialog.dismiss();
                throw error;
            }
            await dialog.accept();
        }),
        target.click()
    ]);
    await expect.poll(() => page.evaluate(() => (0, eval)('llmaCodeMode').scopeToken)).toBeTruthy();
}

test('explicit conversion asks first, preserves the chat and clears its old group placement', async ({ llm }) => {
    await setScenarios([{ match: 'conversion hello', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'conversion hello');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await setMode(llm, 'ask');
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.approvalMode).toBe('ask');
    await llm.evaluate(id => { let mode = (0, eval)('llmaCodeMode'); mode.canUse = false; mode.convertThread(id); }, id);
    await expect(llm.locator('.llma-toast')).toContainText('Code mode needs the LLM Code Mode permission');
    await expect(llm.locator('.llma-mode-dialog')).toHaveCount(0);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.mode).toBe('chat');
    await llm.evaluate(() => { (0, eval)('llmaCodeMode').canUse = true; });
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.locator('#llma-group-new').click();
    await llm.getByRole('textbox', { name: 'Folder name' }).fill('Old shelf');
    await llm.getByRole('button', { name: 'Save folder' }).click();
    let row = llm.locator(`.llma-thread-item[data-id="${id}"]`);
    let openMenu = async () => {
        await row.getByRole('button', { name: 'Organize chat' }).click();
    };
    await openMenu();
    await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByLabel('Move to folder').selectOption({ label: 'Folder: Old shelf' });
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Old shelf' }).locator(`.llma-thread-item[data-id="${id}"]`)).toBeVisible();
    await openMenu();
    await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByRole('button', { name: 'Move to Code' }).click();
    let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
    await expect(dialog).toContainText('existing approval setting');
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.mode).toBe('chat');
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.mode).toBe('chat');
    await openMenu();
    await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByRole('button', { name: 'Move to Code' }).click();
    // Hold the server confirmation open. No listing should start with a missing or stale scope.
    let listings: { threadId: string; expectedScope: string; expectedWorkspace: string }[] = [];
    llm.on('request', request => {
        if (request.url().endsWith('/API/LLMAssistantListWorkspaceFiles')) listings.push(request.postDataJSON());
    });
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let binding = false;
    await llm.route('**/API/LLMAssistantBindLegacyWorkspace', async route => {
        binding = true;
        await gate;
        await route.continue();
    }, { times: 1 });
    let confirming = confirmConvertedWorkspace(llm, dialog.getByRole('button', { name: 'Move to Code' }));
    try {
        await expect.poll(() => binding).toBe(true);
        await expect(llm.locator('#llma-code-body')).toHaveText('Confirm this chat’s workspace to view its files.');
        await expect(llm.locator('#llma-send-btn')).toBeDisabled();
        expect(listings).toHaveLength(0);
    }
    finally {
        release();
        await confirming;
    }
    await expect(dialog).toBeHidden();
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await expect(row).toBeVisible();
    let moved = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    expect(moved.mode).toBe('code');
    expect(moved.scopeToken).toBeTruthy();
    await expect(llm.locator('#llma-send-btn')).toBeEnabled();
    await expect(llm.locator('.llma-code-add-instructions')).toBeVisible();
    expect(listings.length).toBeGreaterThan(0);
    for (let listing of listings) {
        expect(listing).toMatchObject({ threadId: id, expectedScope: moved.scopeToken, expectedWorkspace: 'user:default' });
    }
    expect(moved.approvalMode).toBe('ask');
    expect(moved.messages.some((m: any) => m.content == 'conversion hello')).toBe(true);
    let org = (await api(llm, 'LLMAssistantGetChatOrganization')).organization;
    expect(org.groups.find((g: any) => g.name == 'Old shelf').threads).not.toContain(id);
    expect(org.ungrouped.code).toContain(id);
    // Code mode opens in Projects; the explicit conversion controls live in Folders.
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await openMenu();
    await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByRole('button', { name: 'Move to Chat' }).click();
    let returnDialog = llm.getByRole('dialog', { name: 'Move chat to Chat?' });
    await returnDialog.getByRole('button', { name: 'Move to Chat' }).click();
    await expect(returnDialog).toBeHidden();
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    let returned = (await api(llm, 'LLMAssistantGetChatOrganization')).organization;
    expect(returned.groups.find((g: any) => g.name == 'Old shelf').threads).not.toContain(id);
    expect(returned.ungrouped.chat).toContain(id);
});

test('moving an inactive chat does not navigate away from the chat being read', async ({ llm }) => {
    let a = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Keep reading', mode: 'chat' });
    let b = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Move separately', mode: 'chat' });
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${a.thread.id}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Keep reading');
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Organize chat' }).click();
    await llm.locator(`.llma-chat-organize[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
    await llm.getByRole('dialog', { name: 'Move chat to Code?' }).getByRole('button', { name: 'Move to Code' }).click();
    await expect(llm.getByRole('dialog', { name: 'Move chat to Code?' })).toBeHidden();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Keep reading');
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: b.thread.id })).thread.mode).toBe('code');
    await goCode(llm);
    await expect(llm.locator(`.llma-thread-item[data-id="${b.thread.id}"]`)).toBeVisible();
});

test('declining workspace confirmation keeps Files and Changes idle even after refresh', async ({ llm }) => {
    let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Decline workspace', mode: 'chat' });
    await reopen(llm);
    let row = llm.locator(`.llma-thread-item[data-id="${created.thread.id}"]`);
    await row.locator('.llma-thread-name').click();
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    let calls: string[] = [];
    llm.on('request', request => {
        if (/\/API\/LLMAssistant(ListWorkspaceFiles|ListWorkspaceChanges|InspectLegacyJournal|BindLegacyWorkspace)$/.test(request.url())) {
            calls.push(request.url());
        }
    });
    await row.getByRole('button', { name: 'Organize chat' }).click();
    await llm.locator(`.llma-chat-organize[data-id="${created.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
    let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
    await Promise.all([
        llm.waitForEvent('dialog').then(async confirmation => {
            let question = confirmation.message();
            await confirmation.dismiss();
            expect(question).toContain('Confirm the current workspace before this Code chat can run: user:default');
        }),
        dialog.getByRole('button', { name: 'Move to Code' }).click()
    ]);
    await expect(dialog).toBeHidden();
    await expect(llm.locator('#llma-code-body')).toHaveText('Confirm this chat’s workspace to view its files.');
    await llm.locator('[data-code-tab="changes"]').click();
    await llm.getByRole('button', { name: 'Refresh changes' }).click();
    await expect(llm.locator('#llma-code-body')).toHaveText('Confirm this chat’s workspace to view its changes.');
    await expect(llm.locator('#llma-send-btn')).toBeDisabled();
    expect(calls).toEqual([]);
});

test('conversion reports when the chat moved but its group could not be updated', async ({ llm }) => {
    let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Group failure', mode: 'chat' });
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${created.thread.id}"] .llma-thread-name`).click();
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.route('**/API/LLMAssistantOrganizeChats', route => route.fulfill({ json: { success: false, error: 'Group save failed' } }));
    try {
        await llm.locator(`.llma-thread-item[data-id="${created.thread.id}"]`).getByRole('button', { name: 'Organize chat' }).click();
        await llm.locator(`.llma-chat-organize[data-id="${created.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
        await confirmConvertedWorkspace(llm, llm.getByRole('dialog', { name: 'Move chat to Code?' }).getByRole('button', { name: 'Move to Code' }));
        await expect(llm.locator('.llma-toast.error')).toHaveText('Chat mode changed, but its group could not be updated.');
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: created.thread.id })).thread.mode).toBe('code');
    }
    finally {
        await llm.unroute('**/API/LLMAssistantOrganizeChats');
    }
});

test('a chat becoming active during conversion adopts its new mode', async ({ llm }) => {
    let a = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'First chat', mode: 'chat' });
    let b = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Moving chat', mode: 'chat' });
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${a.thread.id}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('First chat');
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    let allowGet!: () => void;
    let allowSet!: () => void;
    let holdGet = new Promise<void>(resolve => { allowGet = resolve; });
    let holdSet = new Promise<void>(resolve => { allowSet = resolve; });
    let gotOldThread = false;
    let modeSaved = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (!gotOldThread && route.request().postDataJSON().threadId == b.thread.id) {
            let response = await route.fetch();
            gotOldThread = true;
            await holdGet;
            await route.fulfill({ response });
        }
        else await route.continue();
    });
    await llm.route('**/API/LLMAssistantSetThreadMode', async route => {
        let response = await route.fetch();
        modeSaved = true;
        await holdSet;
        await route.fulfill({ response });
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"] .llma-thread-name`).click();
        await expect.poll(() => gotOldThread).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Organize chat' }).click();
        await llm.locator(`.llma-chat-organize[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
        let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
        await dialog.getByRole('button', { name: 'Move to Code' }).click();
        await expect.poll(() => modeSaved).toBe(true);
        allowGet();
        await expect(llm.locator('#llma-thread-title')).toHaveText('First chat');
        allowSet();
        await expect(dialog).toBeHidden();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Moving chat');
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: b.thread.id })).thread.mode).toBe('code');
    }
    finally {
        allowGet();
        allowSet();
        await llm.unroute('**/API/LLMAssistantGetThread');
        await llm.unroute('**/API/LLMAssistantSetThreadMode');
    }
});

test('a stale thread response is retried after the chat changes mode', async ({ llm }) => {
    let a = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Current chat', mode: 'chat' });
    let b = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Slow chat', mode: 'chat' });
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${a.thread.id}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Current chat');
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    let releaseGet!: () => void;
    let held = new Promise<void>(resolve => { releaseGet = resolve; });
    let oldResponseReady = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (!oldResponseReady && route.request().postDataJSON().threadId == b.thread.id) {
            let response = await route.fetch();
            oldResponseReady = true;
            await held;
            await route.fulfill({ response });
        }
        else await route.continue();
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"] .llma-thread-name`).click();
        await expect.poll(() => oldResponseReady).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Organize chat' }).click();
        await llm.locator(`.llma-chat-organize[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
        let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
        await dialog.getByRole('button', { name: 'Move to Code' }).click();
        await expect(dialog).toBeHidden();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Current chat');
        releaseGet();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Slow chat');
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: b.thread.id })).thread.mode).toBe('code');
    }
    finally {
        releaseGet();
        await llm.unroute('**/API/LLMAssistantGetThread');
    }
});

test('a lost conversion response reconciles before adopting an older thread read', async ({ llm }) => {
    let a = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Current chat', mode: 'chat' });
    let b = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Ambiguous chat', mode: 'chat' });
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${a.thread.id}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Current chat');
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    let releaseGet!: () => void;
    let held = new Promise<void>(resolve => { releaseGet = resolve; });
    let oldResponseReady = false;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (!oldResponseReady && route.request().postDataJSON().threadId == b.thread.id) {
            let response = await route.fetch();
            oldResponseReady = true;
            await held;
            await route.fulfill({ response });
        }
        else await route.continue();
    });
    await llm.route('**/API/LLMAssistantSetThreadMode', async route => {
        await route.fetch(); // The write commits, but the client receives an error instead of the response.
        await route.fulfill({ json: { success: false, error: 'Response lost' } });
    });
    try {
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"] .llma-thread-name`).click();
        await expect.poll(() => oldResponseReady).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Organize chat' }).click();
        await llm.locator(`.llma-chat-organize[data-id="${b.thread.id}"]`).getByRole('button', { name: 'Move to Code' }).click();
        let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
        await dialog.getByRole('button', { name: 'Move to Code' }).click();
        await expect(dialog).toBeHidden();
        releaseGet();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Ambiguous chat');
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: b.thread.id })).thread.mode).toBe('code');
    }
    finally {
        releaseGet();
        await llm.unroute('**/API/LLMAssistantGetThread');
        await llm.unroute('**/API/LLMAssistantSetThreadMode');
    }
});

test('an unconfirmed conversion blocks sending until the chat is reopened', async ({ llm }) => {
    await setScenarios([{ match: 'start unconfirmed', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'start unconfirmed');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.route('**/API/LLMAssistantSetThreadMode', async route => {
        await route.fetch();
        await route.fulfill({ json: { success: false, error: 'Response lost' } });
    });
    await llm.route('**/API/LLMAssistantGetThread', route => route.fulfill({ json: { success: false, error: 'Read unavailable' } }));
    try {
        await llm.locator(`.llma-thread-item[data-id="${id}"]`).getByRole('button', { name: 'Organize chat' }).click();
        await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByRole('button', { name: 'Move to Code' }).click();
        let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
        await dialog.getByRole('button', { name: 'Move to Code' }).click();
        await expect(dialog).toBeHidden();
        await expect(llm.locator('.llma-toast')).toContainText('Could not confirm the chat mode');
        await llm.locator('#llma-input').fill('must not send');
        await llm.locator('#llma-send-btn').click();
        await expect(llm.locator('.llma-toast')).toContainText('Could not confirm the chat');
        expect(await llm.evaluate(id => (0, eval)('llmaLeafCoordinator').unconfirmed.has(id), id)).toBe(true);
    }
    finally {
        await llm.unroute('**/API/LLMAssistantGetThread');
        await llm.unroute('**/API/LLMAssistantSetThreadMode');
    }
    await confirmConvertedWorkspace(llm, llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`));
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    expect(await llm.evaluate(id => (0, eval)('llmaLeafCoordinator').unconfirmed.has(id), id)).toBe(false);
    await expect(llm.locator('#llma-input')).toHaveValue('must not send');
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('must not send'))).toHaveLength(0);
});

test('conversion warns about linked tasks and refuses to change the mode or task', async ({ llm }) => {
    await setScenarios([{ match: 'linked source', rounds: [{ text: 'Ready.' }] }]);
    await send(llm, 'linked source');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let id = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let saved = await api(llm, 'LLMAssistantSaveSchedule', { schedule: {
        title: 'Linked task', prompt: 'linked work', assistantId: 'default', model: 'mock-model', enabled: false, toolIds: [],
        task: { mode: 'linked', threadId: id, triggers: [{ kind: 'manual' }] }
    } });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    let before = (await api(llm, 'LLMAssistantGetSchedules')).schedules.find((s: any) => s.id == saved.id);
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.locator(`.llma-thread-item[data-id="${id}"]`).getByRole('button', { name: 'Organize chat' }).click();
    await llm.locator(`.llma-chat-organize[data-id="${id}"]`).getByRole('button', { name: 'Move to Code' }).click();
    let dialog = llm.getByRole('dialog', { name: 'Move chat to Code?' });
    await expect(dialog).toContainText('scheduled tasks may continue');
    await dialog.getByRole('button', { name: 'Move to Code' }).click();
    await expect(dialog).toBeHidden();
    await expect(llm.locator('.llma-toast.error')).toContainText('linked to a task');
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.mode).toBe('chat');
    let after = (await api(llm, 'LLMAssistantGetSchedules')).schedules.find((s: any) => s.id == saved.id);
    expect(after.task).toEqual(before.task);
    expect(after.enabled).toBe(before.enabled);
    expect(after.toolIds).toEqual(before.toolIds);
});

test('a chat in Code mode brings the code tools, and a chat in Chat mode does not', async ({ llm }) => {
    await setScenarios([
        turn('write in code', [{ name: 'code_write', arguments: { path: 'made.txt', content: 'hello' } }], 'Written in code mode.'),
        turn('write in chat', [{ name: 'code_write', arguments: { path: 'nope.txt', content: 'x' } }], 'Tried in chat mode.')
    ]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'write in code');
    await expect(lastAssistant(llm)).toContainText('Written in code mode.');
    let [written] = await toolResults();
    expect(written).toMatchObject({ success: true, path: 'made.txt' });
    let first = (await mockRequests())[0];
    expect(first.tools.map((t: any) => t.function.name)).toEqual(expect.arrayContaining(['code_read', 'code_write', 'code_edit', 'code_glob', 'code_grep', 'code_bash', 'code_todo']));

    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await send(llm, 'write in chat');
    await expect(lastAssistant(llm)).toContainText('Tried in chat mode.');
    let requests = (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('write in chat'));
    expect((requests[0].tools ?? []).some((t: any) => t.function.name.startsWith('code_'))).toBe(false);
    // The model made the call anyway (as a stale tool list might): the assistant does not list the tool, so it is refused.
    expect((await toolResults())[0].success).toBe(false);
    expect((await toolResults())[0].error).toContain('not enabled');
});

test('the Files tab shows what the assistant made, opens folders and files, and catches up after each turn', async ({ llm }) => {
    await setScenarios([turn('make files', [
        { name: 'code_write', arguments: { path: 'src/app.js', content: 'let name = "demo";\nconsole.log(name);\n' } },
        { name: 'code_write', arguments: { path: 'README.md', content: '# Demo\n' } },
    ], 'Files made.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await expect(llm.locator('#llma-code-body')).toContainText('Send a message to start the session');
    await send(llm, 'make files');
    await expect(lastAssistant(llm)).toContainText('Files made.');

    let tree = llm.locator('.llma-code-tree');
    await expect(tree.locator('.llma-code-entry')).toHaveText([/src\//, /README\.md/]);
    let filter = llm.locator('#llma-code-body .llma-filter');
    await filter.fill('app.js');
    await expect(llm.locator('.llma-file-status')).toContainText('Press Enter');
    await filter.press('Enter');
    await expect(tree.locator('.llma-code-entry[data-path="src/app.js"]')).toBeVisible();
    await expect(llm.locator('.llma-file-status')).toBeEmpty();
    await filter.fill('');
    let folder = tree.locator('.llma-code-entry[data-path="src"]');
    await expect(folder).toHaveAttribute('aria-expanded', 'false');
    await folder.click();
    await expect(folder).toHaveAttribute('aria-expanded', 'true');
    await expect(tree.locator('.llma-code-entry[data-path="src/app.js"]')).toBeVisible();
    await tree.locator('.llma-code-entry[data-path="src/app.js"]').click();
    let viewer = llm.locator('.llma-code-viewer');
    await expect(viewer.locator('.llma-code-viewer-name')).toHaveText('src/app.js');
    await expect(viewer.locator('.llma-code-file')).toContainText('   1  let name = "demo";');
    await expect(viewer.locator('.llma-code-file')).toContainText('   2  console.log(name);');
    await viewer.locator('.llma-code-close').click();
    await expect(viewer.locator('.llma-code-file')).toHaveCount(0);

    // Nothing in what the panel was told names a host path.
    let listed = await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId: (await api(llm, 'LLMAssistantGetThreads')).threads[0].id, path: 'src' });
    expect(JSON.stringify(listed)).not.toContain(os.tmpdir());
});

test('the file routes refuse paths outside the workspace and a chat that is not there', async ({ llm }) => {
    await setScenarios([{ match: 'x', rounds: [{ text: 'ok' }] }]);
    await goCode(llm);
    await send(llm, 'x');
    await expect(lastAssistant(llm)).toContainText('ok');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    for (let bad of ['..', '../..', 'C:/Windows', '/etc']) {
        let listed = await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId, path: bad });
        expect(listed.success, bad).toBe(false);
        expect(JSON.stringify(listed)).not.toContain(os.tmpdir());
        let read = await api(llm, 'LLMAssistantReadWorkspaceFile', { threadId, path: bad });
        expect(read.success, bad).toBe(false);
    }
    expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId: 'not-a-chat' })).success).toBe(false);
});

test('the Tasks tab follows the assistant\'s task list and keeps it when the chat is opened again', async ({ llm }) => {
    await setScenarios([turn('plan work', [{ name: 'code_todo', arguments: { todos: [
        { content: 'write the parser', status: 'completed' },
        { content: 'add tests', status: 'in_progress' },
        { content: 'update the docs', status: 'pending' }
    ] } }], 'Planned.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'plan work');
    await expect(lastAssistant(llm)).toContainText('Planned.');
    await expect(llm.locator('.llma-code-tabs [data-code-tab="tasks"] .badge')).toHaveText('3');
    await llm.locator('.llma-code-tabs [data-code-tab="tasks"]').click();
    let todos = llm.locator('.llma-code-todo');
    await expect(todos).toHaveCount(3);
    await expect(todos.nth(0).locator('.badge')).toHaveText('done');
    await expect(todos.nth(1).locator('.badge')).toHaveText('working');
    await expect(todos.nth(2).locator('.badge')).toHaveText('to do');
    await expect(todos.nth(0)).toHaveAttribute('data-status', 'completed');

    await reopen(llm);
    await llm.locator('.llma-thread-item').first().click();
    await llm.locator('.llma-code-tabs [data-code-tab="tasks"]').click();
    await expect(llm.locator('.llma-code-todo')).toHaveCount(3);
});

test('an edit shows as a diff in the transcript, and a failed code tool has no Retry', async ({ llm }) => {
    await setScenarios([turn('edit it', [
        { name: 'code_write', arguments: { path: 'f.txt', content: 'one\ntwo\nthree\n' } },
        { name: 'code_edit', arguments: { path: 'f.txt', oldText: 'two', newText: 'TWO' } },
        { name: 'code_read', arguments: { path: 'missing.txt' } },
    ], 'Edited.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'edit it');
    await expect(lastAssistant(llm)).toContainText('Edited.');
    // Open the activity group to see the steps.
    await llm.locator('.llma-tool-group-head').first().click();
    let diff = llm.locator('.llma-diff');
    await expect(diff).toHaveCount(1);
    await expect(diff.locator('.llma-diff-del')).toHaveText('-two');
    await expect(diff.locator('.llma-diff-add')).toHaveText('+TWO');
    await expect(diff.locator('.llma-diff-hunk')).toContainText('@@ line 2 @@');
    // The failed read says why and cannot be retried (a standalone retry would run outside the chat's workspace).
    await expect(llm.locator('.llma-tool-result-errtext')).toContainText('not found');
    await expect(llm.locator('.llma-tool-retry-btn')).toHaveCount(0);
});

test('Plan mode ends with a plan card; accepting it switches to Ask and tells the assistant to go ahead', async ({ llm }) => {
    await setScenarios([
        turn('make a plan', [{ name: 'code_todo', arguments: { todos: [{ content: 'step one', status: 'pending' }] } }], 'Here is the plan.'),
        { match: 'The plan is accepted', rounds: [{ text: 'Carrying it out.' }] }
    ]);
    await goCode(llm);
    await setMode(llm, 'plan');
    await expect(llm.locator('#llma-plan-card')).toBeHidden();
    await send(llm, 'make a plan');
    await expect(lastAssistant(llm)).toContainText('Here is the plan.');
    await expect(llm.locator('#llma-plan-card')).toBeVisible();

    await llm.locator('#llma-plan-keep').click();
    await expect(llm.locator('#llma-plan-card')).toBeHidden();
    await send(llm, 'make a plan');
    await expect(llm.locator('#llma-plan-card')).toBeVisible();

    await llm.locator('#llma-plan-accept').click();
    await expect(llm.locator('#llma-approval-ask')).toBeChecked();
    await expect(lastAssistant(llm)).toContainText('Carrying it out.');
    await expect(llm.locator('#llma-plan-card')).toBeHidden();
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.approvalMode).toBe('ask');
});

test('the plan card is not offered outside Plan mode', async ({ llm }) => {
    await setScenarios([{ match: 'hello', rounds: [{ text: 'Hi.' }] }]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'hello');
    await expect(lastAssistant(llm)).toContainText('Hi.');
    await expect(llm.locator('#llma-plan-card')).toBeHidden();
});

test('the workspace picker lists the user\'s workspaces, makes a new one, and points the chat at it', async ({ llm }) => {
    await setScenarios([
        turn('in default', [{ name: 'code_write', arguments: { path: 'only-in-default.txt', content: 'd' } }], 'Default written.'),
        turn('in project', [{ name: 'code_glob', arguments: { pattern: '*' } }], 'Project listed.')
    ]);
    await goCode(llm);
    await setMode(llm, 'auto');
    let picker = llm.locator('#llma-workspace-select');
    await expect(picker.locator('option')).toContainText(['default', 'New workspace…']);
    await expect(picker).toHaveValue('user:default');
    await send(llm, 'in default');
    await expect(lastAssistant(llm)).toContainText('Default written.');
    await expect(llm.locator('.llma-code-tree .llma-code-entry')).toHaveText([/only-in-default\.txt/]);

    await picker.selectOption('__new__');
    let dialog = llm.getByRole('dialog', { name: 'New workspace' });
    await expect(dialog).toBeVisible();
    await dialog.getByLabel('Workspace name', { exact: false }).fill('my-project');
    await dialog.getByRole('button', { name: 'Create workspace' }).click();
    await expect(picker).toHaveValue('user:my-project');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:my-project');
    await expect(llm.locator('.llma-code-tree')).toContainText('The workspace is empty');
    await send(llm, 'in project');
    await expect(lastAssistant(llm)).toContainText('Project listed.');
    expect((await toolResults())[0].files).toEqual([]);

    // A workspace picked before the chat exists is given to the chat when it is made.
    await llm.locator('#llma-new-thread-btn').click();
    await expect(picker).toBeVisible();
    await picker.selectOption('user:my-project');
    await setScenarios([{ match: 'first message', rounds: [{ text: 'Started.' }] }]);
    await send(llm, 'first message');
    await expect(lastAssistant(llm)).toContainText('Started.');
    let newest = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.id !== threadId);
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: newest.id })).thread.workspace).toBe('user:my-project');
});

test('an unavailable saved workspace stays visible until the user chooses another', async ({ llm }) => {
    let name = 'unavailable-' + Date.now();
    let workspaceId = 'user:' + name;
    expect((await api(llm, 'LLMAssistantCreateWorkspace', { name })).success).toBe(true);
    let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Unavailable workspace chat', mode: 'code' });
    let threadId = created.thread.id;
    expect((await api(llm, 'LLMAssistantSetThreadWorkspace', { threadId, workspaceId })).success).toBe(true);
    expect((await api(llm, 'LLMAssistantSetSessionState', { state: { activeThreadId: threadId } })).success).toBe(true);

    // Simulate a revoked/deleted workspace: keep the saved ID, but omit it from the allowed list.
    await llm.route('**/API/LLMAssistantGetWorkspaces', async route => {
        let response = await route.fetch();
        let reply = await response.json();
        reply.workspaces = reply.workspaces.filter((workspace: any) => workspace.id != workspaceId);
        await route.fulfill({ response, json: reply });
    });
    try {
        await reopen(llm);
        let picker = llm.locator('#llma-workspace-select');
        await expect(picker).toHaveValue(workspaceId);
        await expect(picker.locator('option:checked')).toHaveText('Unavailable workspace: ' + workspaceId);
        await expect(picker.locator('option:checked')).toBeDisabled();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe(workspaceId);
        await picker.selectOption('user:default');
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:default');
        await expect(picker).toHaveValue('user:default');
    }
    finally {
        await llm.unroute('**/API/LLMAssistantGetWorkspaces');
    }
});

test('new workspace dialog validates names and can be cancelled without changing the workspace', async ({ llm }) => {
    await goCode(llm);
    let picker = llm.locator('#llma-workspace-select');
    await picker.selectOption('__new__');
    let dialog = llm.getByRole('dialog', { name: 'New workspace' });
    let name = dialog.getByLabel('Workspace name', { exact: false });
    await expect(name).toBeFocused();
    await name.fill('Bad Name!');
    await dialog.getByRole('button', { name: 'Create workspace' }).click();
    await expect(dialog).toBeVisible();
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await expect(picker).toHaveValue('user:default');
    await picker.selectOption('__new__');
    await expect(dialog).toBeVisible();
    await llm.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await expect(picker).toHaveValue('user:default');
});

test('the mode switch and workspace controls fit a phone', async ({ llm }) => {
    await llm.setViewportSize({ width: 390, height: 844 });
    await goCode(llm);
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await expect(llm.locator('#llma-workspace-select')).toBeVisible();
    let overflow = await llm.evaluate(() => document.documentElement.scrollWidth > window.innerWidth + 1);
    expect(overflow).toBe(false);
});

test('a command step shows the command it ran', async ({ llm }) => {
    await setScenarios([turn('run it', [{ name: 'code_bash', arguments: { command: 'echo hello-from-bash' } }], 'Ran it.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'run it');
    await expect(lastAssistant(llm)).toContainText('Ran it.');
    // A lone step is shown open; only a group of several folds away.
    await expect(llm.locator('.llma-tool-result-fileinfo')).toContainText('$ echo hello-from-bash');
    await expect(llm.locator('.llma-tool-result-filecontent')).toContainText('hello-from-bash');
});

test('the file tree can be used from the keyboard', async ({ llm }) => {
    await setScenarios([turn('make one', [{ name: 'code_write', arguments: { path: 'src/k.txt', content: 'keys' } }], 'Made.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'make one');
    await expect(lastAssistant(llm)).toContainText('Made.');
    let folder = llm.locator('.llma-code-entry[data-path="src"]');
    await folder.focus();
    await folder.press('Enter');
    let file = llm.locator('.llma-code-entry[data-path="src/k.txt"]');
    await expect(file).toBeVisible();
    await file.focus();
    await file.press(' ');
    await expect(llm.locator('.llma-code-file')).toContainText('keys');
});

// ---- what a code chat is told (CodeModePromptService) ----

/** The text of a message's content, which is a string or a list of parts. */
function textOf(content: any): string {
    if (Array.isArray(content)) {
        return content.map(part => part?.text ?? '').join('');
    }
    return String(content ?? '');
}

/** The system prompt and the newest user message of the newest request with tools (a chat turn, not a title) whose messages mention `text`. */
async function sentWith(text: string) {
    let requests = (await mockRequests()).filter(r => (r.tools ?? []).length > 0 && JSON.stringify(r.messages ?? []).includes(text));
    let messages: any[] = requests[requests.length - 1].messages;
    let users = messages.filter(m => m.role === 'user');
    return { system: textOf(messages.find(m => m.role === 'system')?.content), lastUser: textOf(users[users.length - 1]?.content) };
}

test('a chat in Code mode is told how to work and what its approval mode allows, and the saved chat keeps only what the user wrote', async ({ llm }) => {
    await setScenarios([turn('hello agent', [], 'Hi.'), turn('second turn', [], 'Again.'), turn('plain chat', [], 'Plain.')]);
    await goCode(llm);
    await setMode(llm, 'ask');
    await send(llm, 'hello agent');
    await expect(lastAssistant(llm)).toContainText('Hi.');
    let first = await sentWith('hello agent');
    expect(first.system).toContain('# Working as a coding agent');
    expect(first.system).toContain('Workspace: default.');
    expect(first.system).toContain('code_bash runs commands with');
    // The mock is a remote endpoint: the workspace's host path is not sent to it.
    expect(first.system).not.toContain('llm_assistant');
    expect(first.lastUser).toMatch(/^hello agent\n\n\[Code workspace note, not written by the user\. Approval mode is Ask/);
    expect(first.lastUser).toContain('call the appropriate tool; the approval interface will ask when required');
    expect(first.lastUser).toContain('if the request is unclear or the change could lose work');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let saved = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
    expect(JSON.stringify(saved)).not.toContain('Code workspace note');

    // Another mode changes the note, never the system prompt, so a reused prompt prefix stays valid.
    await setMode(llm, 'auto');
    await send(llm, 'second turn');
    await expect(lastAssistant(llm)).toContainText('Again.');
    let second = await sentWith('second turn');
    expect(second.system).toBe(first.system);
    expect(second.lastUser).toContain('Approval mode is Auto');
    expect(second.lastUser).not.toContain('call the appropriate tool');
    // Only the newest user message carries the note.
    let sentMessages = (await mockRequests()).filter(r => JSON.stringify(r.messages ?? []).includes('second turn')).at(-1).messages;
    expect(sentMessages.filter((m: any) => textOf(m.content).includes('Code workspace note'))).toHaveLength(1);

    // A chat in Chat mode is told none of it.
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await send(llm, 'plain chat');
    await expect(lastAssistant(llm)).toContainText('Plain.');
    let plain = (await mockRequests()).filter(r => JSON.stringify(r.messages ?? []).includes('plain chat')).at(-1);
    expect(JSON.stringify(plain.messages)).not.toContain('Working as a coding agent');
    expect(JSON.stringify(plain.messages)).not.toContain('Code workspace note');
});

test('workspace guidance survives both compare warnings and stays with its own turn', async ({ llm }) => {
    // The mock has only one model without tools. Deliver both lanes’ warning frames to the same turn.
    await llm.evaluate(() => {
        let warn = (window as any).llmaTurnToolWarnings('mixed-tools');
        warn({ codeToolsMissing: true });
        warn({ lane: 0, toolsUnsupported: 'first-model' });
        warn({ lane: 1, toolsUnsupported: 'second-model' });
    });
    let warning = llm.locator('.llma-toast.warning');
    await expect(warning).toContainText('Check the workspace tools in Settings > Tools.');
    await expect(warning).toContainText('first-model, second-model: No built-in tool support');
    await llm.evaluate(() => {
        (window as any).llmaTurnToolWarnings('mixed-tools')({ toolsUnsupported: 'third-model' });
    });
    await expect(llm.locator('.llma-toast.info')).toContainText('third-model: No built-in tool support');
    await expect(llm.locator('.llma-toast')).not.toContainText('No code tools');
});

test('Code mode warns when the chat has tools on but no code tools are offered', async ({ llm }) => {
    await resetCodeTools(llm);
    await reopen(llm);
    await goCode(llm);
    const toggle = llm.locator('#llma-tools-toggle-btn');
    if (await toggle.getAttribute('aria-pressed') === 'false') {
        await toggle.click();
    }
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    await setScenarios([turn('describe this workspace', [], 'Reply without tools.')]);
    await send(llm, 'describe this workspace');
    await expect(llm.locator('.llma-toast')).toContainText('No code tools are available for this turn');
    await expect(lastAssistant(llm)).toContainText('Reply without tools.');
    const request = (await mockRequests()).findLast(r => JSON.stringify(r.messages ?? []).includes('describe this workspace'));
    expect((request.tools ?? []).some((t: any) => t.function.name.startsWith('code_'))).toBe(false);
});

test('coding instructions do not advertise disabled workspace tools', async ({ llm }, testInfo) => {
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools as any[];
    for (let tool of tools.filter(t => t.id.startsWith('code_') && t.id !== 'code_read')) {
        expect((await api(llm, 'LLMAssistantSaveTool', { tool: { ...tool, enabled: false }, scope: 'shared' })).success).toBe(true);
    }
    await reopen(llm);
    await goCode(llm);
    await setScenarios([turn('inspect available tools', [], 'Ready.')]);
    await send(llm, 'inspect available tools');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    await expect(llm.locator('.llma-toast', { hasText: 'No code tools are available for this turn' })).toHaveCount(0);
    let request = (await mockRequests()).findLast(r => (r.tools ?? []).length > 0 && JSON.stringify(r.messages ?? []).includes('inspect available tools'));
    let names = request.tools.map((t: any) => t.function.name);
    expect(names).toContain('code_read');
    expect(names).not.toContain('code_edit');
    let system = textOf(request.messages.find((m: any) => m.role === 'system')?.content);
    expect(system).toContain('code_read');
    for (let absent of ['code_edit', 'code_write', 'code_glob', 'code_grep', 'code_map', 'code_todo', 'code_bash', 'code_check']) {
        expect(system).not.toContain(absent);
    }
    await llm.screenshot({ path: testInfo.outputPath('offered-code-tools.png') });
});

test('after a reply changes files and runs no command, the next turn reminds the model to check them', async ({ llm }) => {
    await setScenarios([
        turn('make a file', [{ name: 'code_write', arguments: { path: 'made.js', content: 'let a = 1;\n' } }], 'Made.'),
        turn('carry on', [], 'Carrying on.'),
        turn('and then', [], 'Then.')
    ]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'make a file');
    await expect(lastAssistant(llm)).toContainText('Made.');
    await send(llm, 'carry on');
    await expect(lastAssistant(llm)).toContainText('Carrying on.');
    expect((await sentWith('carry on')).lastUser).toContain('Your last changes were not checked');
    // The reply before this one changed nothing, so there is nothing to remind about.
    await send(llm, 'and then');
    await expect(lastAssistant(llm)).toContainText('Then.');
    expect((await sentWith('and then')).lastUser).not.toContain('not checked');
});

test('a new workspace can start with SwarmUI agent instructions, which the next turn follows', async ({ llm }) => {
    await setScenarios([turn('before', [], 'Before.'), turn('after', [], 'After.')]);
    await goCode(llm);
    await setMode(llm, 'auto');
    await send(llm, 'before');
    await expect(lastAssistant(llm)).toContainText('Before.');
    expect((await sentWith('before')).system).toContain('has no AGENTS.md');

    await llm.locator('#llma-workspace-select').selectOption('__new__');
    let dialog = llm.getByRole('dialog', { name: 'New workspace' });
    await dialog.getByLabel('Workspace name', { exact: false }).fill('starter');
    await dialog.getByRole('checkbox').check();
    await dialog.getByRole('button', { name: 'Create workspace' }).click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue('user:starter');
    await expect(llm.locator('.llma-code-entry[data-path="AGENTS.md"]')).toBeVisible();
    await expect(llm.locator('.llma-code-add-instructions')).toHaveText('Add local agent instructions');

    await send(llm, 'after');
    await expect(lastAssistant(llm)).toContainText('After.');
    let after = await sentWith('after');
    expect(after.system).toContain('# Project instructions (AGENTS.md in the workspace)');
    expect(after.system).toContain('# Agent instructions: SwarmUI work');
    expect(after.system).not.toContain('has no AGENTS.md');
});

test('the Add AGENTS.md button writes starter instructions, then a local file beside the project\'s own, and never replaces one', async ({ llm }) => {
    await setScenarios([turn('start here', [], 'Started.')]);
    await goCode(llm);
    await send(llm, 'start here');
    await expect(lastAssistant(llm)).toContainText('Started.');
    let button = llm.locator('.llma-code-add-instructions');
    await expect(button).toHaveText('Add AGENTS.md');
    await button.click();
    await expect(llm.locator('.llma-code-viewer .llma-code-viewer-name')).toHaveText('AGENTS.md');
    await expect(llm.locator('.llma-code-file')).toContainText('Agent instructions: SwarmUI work');

    await expect(button).toHaveText('Add local agent instructions');
    await button.click();
    await expect(llm.locator('.llma-code-viewer .llma-code-viewer-name')).toHaveText('.llma/AGENTS.local.md');
    await button.click();
    await expect(llm.locator('.llma-toast')).toContainText('already has');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let refused = await api(llm, 'LLMAssistantAddWorkspaceInstructions', { threadId, template: 'nope' });
    expect(refused.success).toBe(false);
});
