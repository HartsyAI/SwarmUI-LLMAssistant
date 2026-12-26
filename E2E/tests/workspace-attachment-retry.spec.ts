import { test, expect, send, api, reopen } from './fixtures';
import type { WebSocketRoute } from '@playwright/test';

test('a refused busy send keeps its image, document and text for an explicit retry', async ({ llm }) => {
    let socket: WebSocketRoute | undefined;
    await llm.routeWebSocket(/LLMAssistantSendMessageWS/, ws => {
        socket = ws;
        ws.onMessage(() => {});
    });
    let image = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'original.png', mimeType: 'image/png', buffer: image });
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('keep my notes') });
    await send(llm, 'keep my draft');
    await expect.poll(() => !!socket).toBe(true);
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'replacement.png', mimeType: 'image/png', buffer: image });
    await expect(llm.locator('.llma-toast')).toContainText('Wait for the current message to finish');
    socket!.send(JSON.stringify({ success: false, error: 'Another chat or task is using this workspace. Wait for it to finish and try again.', refused: true, workspaceBlocker: { kind: 'other' } }));
    await expect(llm.locator('#llma-input')).toHaveValue('keep my draft');
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await expect(llm.locator('body')).toContainText('notes.txt');
    await expect(llm.locator('#llma-workspace-retry')).toBeVisible();
    socket = undefined;
    await llm.locator('#llma-workspace-retry').getByRole('button', { name: 'Retry send' }).click();
    await expect.poll(() => !!socket).toBe(true);
    socket!.send(JSON.stringify({ success: false, error: 'Another chat or task is using this workspace. Wait for it to finish and try again.', refused: true }));
    await expect(llm.locator('#llma-input')).toHaveValue('keep my draft');
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await expect(llm.locator('body')).toContainText('notes.txt');
});

test('navigation waits for an upload and a failed upload restores the original draft', async ({ llm }) => {
    let first = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Upload original', mode: 'chat' })).thread.id;
    let second = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Other chat', mode: 'chat' })).thread.id;
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${first}"] .llma-thread-name`).click();
    let release: (() => Promise<void>) | undefined;
    await llm.route('**/API/LLMAssistantUploadChatImage', route => new Promise<void>(resolve => {
        release = async () => { await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ error: 'Upload failed for test' }) }); resolve(); };
    }));
    let image = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'original.png', mimeType: 'image/png', buffer: image });
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await send(llm, 'keep this upload draft');
    await expect.poll(() => !!release).toBe(true);
    await llm.locator(`.llma-thread-item[data-id="${second}"] .llma-thread-name`).click();
    await expect(llm.locator('.llma-toast')).toContainText('Wait for the current message to finish preparing');
    await expect(llm.locator('#llma-thread-title')).toContainText('Upload original');
    await release!();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this upload draft');
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await llm.locator('#llma-attachment-preview .llma-attachment-remove').click();
    await llm.locator(`.llma-thread-item[data-id="${second}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-thread-title')).toContainText('Other chat');
    await llm.locator(`.llma-thread-item[data-id="${first}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-input')).toHaveValue('keep this upload draft');
});

test('late refusals restore multiple drafts and attachments only in their original chat', async ({ llm }) => {
    let first = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Original chat', mode: 'chat' })).thread.id;
    let second = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Current chat', mode: 'chat' })).thread.id;
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${second}"] .llma-thread-name`).click();
    await llm.locator('#llma-input').fill('current chat draft');
    await llm.evaluate(id => {
        const dataUrl = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==';
        for (const typed of ['first refused', 'second refused']) {
            (window as any).llmaTakeBack({ threadId: id, typed, attachment: { kind: 'image', dataUrl, mediaType: 'image/png', base64: dataUrl.split(',')[1] }, documents: null, allowRetry: true },
                'Another chat or task is using this workspace. Wait for it to finish and try again.');
        }
    }, first);
    await expect(llm.locator('#llma-input')).toHaveValue('current chat draft');
    await llm.locator(`.llma-thread-item[data-id="${first}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-input')).toHaveValue(/first refused/);
    await expect(llm.locator('#llma-input')).toHaveValue(/second refused/);
    let recovery = llm.locator('#llma-workspace-retry');
    await recovery.getByRole('button', { name: 'Restore attachment' }).click();
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await expect(recovery.getByRole('button', { name: 'Restore attachment' })).toBeVisible();
    await llm.locator('#llma-attachment-preview .llma-attachment-remove').click();
    await recovery.getByRole('button', { name: 'Restore attachment' }).click();
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await expect(recovery.getByRole('button', { name: 'Retry send' })).toBeVisible();
});

test('a refusal already queued when Stop is pressed does not alter the newly opened chat', async ({ llm }) => {
    let first = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Stopped original', mode: 'chat' })).thread.id;
    let second = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Opened after stop', mode: 'chat' })).thread.id;
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${first}"] .llma-thread-name`).click();
    await llm.evaluate(() => {
        class DelayedSocket {
            onopen: (() => void) | null = null;
            onmessage: ((event: { data: string }) => void) | null = null;
            constructor() { (window as any).__delayedSocket = this; setTimeout(() => this.onopen?.(), 0); }
            send() {}
            close() {} // Simulate a refusal already queued by the browser when Stop closes the socket.
        }
        (window as any).WebSocket = DelayedSocket;
    });
    let image = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'original.png', mimeType: 'image/png', buffer: image });
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await send(llm, 'original stopped draft');
    await expect(llm.locator('#llma-stop-btn')).toBeVisible();
    await llm.locator('#llma-stop-btn').click();
    await llm.locator(`.llma-thread-item[data-id="${second}"] .llma-thread-name`).click();
    await llm.locator('#llma-input').fill('leave this chat alone');
    await llm.evaluate(() => {
        let response = { error: 'Another chat or task is using this workspace. Wait for it to finish and try again.', refused: true };
        (window as any).__delayedSocket.onmessage({ data: JSON.stringify(response) });
        (window as any).__delayedSocket.onmessage({ data: JSON.stringify(response) });
    });
    await expect(llm.locator('#llma-thread-title')).toContainText('Opened after stop');
    await expect(llm.locator('#llma-input')).toHaveValue('leave this chat alone');
    await llm.locator(`.llma-thread-item[data-id="${first}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-input')).toHaveValue('original stopped draft');
    let recovery = llm.locator('#llma-workspace-retry');
    await recovery.getByRole('button', { name: 'Restore attachment' }).click();
    await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
    await expect(recovery.getByRole('button', { name: 'Retry send' })).toBeVisible();
});
