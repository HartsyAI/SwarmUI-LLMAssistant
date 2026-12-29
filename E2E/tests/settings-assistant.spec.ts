import { test, expect, api } from './fixtures';

const png = {
    name: 'test.png', mimeType: 'image/png',
    buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aC7sAAAAASUVORK5CYII=', 'base64')
};

test.beforeEach(async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.locator('#llma-create-asst-btn').click();
});

test('browsing instruction tasks and reverting edits leaves the assistant clean', async ({ llm }) => {
    let prompts: string[] = [];
    llm.on('dialog', async dialog => {
        prompts.push(dialog.message());
        await dialog.dismiss();
    });
    let editor = llm.locator('#llma-asst-editor');
    await editor.locator('#llma-instr-mode').selectOption('vision');
    await editor.locator('#llma-asst-name').fill('Draft');
    await editor.locator('#llma-asst-name').fill('');
    await editor.locator('#llma-asst-cancel').click();
    await expect(editor).toBeHidden();
    await llm.locator('#llma-assistant-list .llma-list-edit').first().click();
    await expect(editor).toBeVisible();
    await llm.locator('#llma-settings-close').click();
    await expect(llm.locator('#llma-settings-overlay')).toBeHidden();
    expect(prompts).toEqual([]);
});

test('protects an instruction draft on cancel, close, create and edit', async ({ llm }) => {
    let editor = llm.locator('#llma-asst-editor');
    await editor.locator('#llma-instr-area').fill('Stay in character.');
    await editor.locator('#llma-instr-mode').selectOption('vision');
    let prompts: string[] = [];
    let discard = false;
    llm.on('dialog', async dialog => {
        prompts.push(dialog.message());
        if (discard) await dialog.accept();
        else await dialog.dismiss();
    });
    await editor.locator('#llma-asst-cancel').click();
    await editor.locator('#llma-editor-close').click();
    await llm.locator('#llma-create-asst-btn').click();
    let edit = llm.locator('#llma-assistant-list .llma-list-edit').first();
    await edit.click();
    expect(prompts).toHaveLength(4);
    await editor.locator('#llma-instr-mode').selectOption('chat');
    await expect(editor.locator('#llma-instr-area')).toHaveValue('Stay in character.');
    discard = true;
    await edit.click();
    await expect(editor.locator('#llma-asst-name')).not.toHaveValue('');
    expect(prompts).toHaveLength(5);
});

test('a slow assistant save leaves later edits open and protected', async ({ llm }) => {
    let editor = llm.locator('#llma-asst-editor');
    let name = editor.locator('#llma-asst-name');
    await name.fill('Submitted name');
    let release!: () => void;
    let hold = new Promise<void>(resolve => { release = resolve; });
    await llm.route('**/API/LLMAssistantSaveAssistant', async route => {
        await hold;
        await route.fulfill({ json: { success: true } });
    });
    let request = llm.waitForRequest('**/API/LLMAssistantSaveAssistant');
    await editor.locator('#llma-asst-save').click();
    await request;
    let reload = llm.waitForResponse('**/API/LLMAssistantGetAssistants');
    try {
        await name.fill('Later edit');
    }
    finally {
        release();
    }
    await reload;
    await expect(editor).toBeVisible();
    await expect(name).toHaveValue('Later edit');
    llm.once('dialog', dialog => dialog.dismiss());
    await editor.locator('#llma-asst-cancel').click();
    await expect(editor).toBeVisible();
    await name.fill('Submitted name');
    await editor.locator('#llma-asst-cancel').click();
    await expect(editor).toBeHidden();
});

test('a late avatar upload cannot change another assistant', async ({ llm }) => {
    let release!: () => void;
    let hold = new Promise<void>(resolve => { release = resolve; });
    let upload = '**/API/LLMAssistantUploadAssistantAvatar';
    await llm.route(upload, async route => {
        await hold;
        await route.fulfill({ json: { success: true, url: '/unexpected-avatar.png' } });
    });
    let request = llm.waitForRequest(upload);
    await llm.locator('#llma-asst-name').fill('First draft');
    await llm.locator('#llma-avatar-file').setInputFiles(png);
    await expect(llm.locator('#llma-avatar-preview img')).toHaveAttribute('src', /^data:/);
    await llm.locator('#llma-asst-save').click();
    await request;
    let response = llm.waitForResponse(upload);
    try {
        llm.once('dialog', dialog => dialog.accept());
        await llm.locator('#llma-create-asst-btn').click();
    }
    finally {
        release();
    }
    await (await response).finished();
    await expect(llm.locator('#llma-avatar-preview img')).toHaveCount(0);
    await llm.locator('#llma-asst-cancel').click();
    await expect(llm.locator('#llma-asst-editor')).toBeHidden();
});

test('discarding an avatar replacement leaves the saved image intact', async ({ llm }) => {
    let name = 'Avatar test ' + Date.now();
    let file = llm.locator('#llma-avatar-file');
    let preview = llm.locator('#llma-avatar-preview img');
    let uploads = 0;
    llm.on('request', request => {
        if (request.url().endsWith('/API/LLMAssistantUploadAssistantAvatar')) uploads++;
    });
    await llm.locator('#llma-asst-name').fill(name);
    await file.setInputFiles(png);
    await expect(preview).toHaveAttribute('src', /^data:/);
    expect(uploads).toBe(0);
    let saved = llm.waitForRequest('**/API/LLMAssistantSaveAssistant');
    await llm.locator('#llma-asst-save').click();
    let { assistant, scope } = (await saved).postDataJSON();
    try {
        expect(uploads).toBe(1);
        expect(assistant.avatar).not.toContain('data:');
        let edit = llm.locator(`#llma-assistant-list .llma-list-edit[data-asst-id="${assistant.id}"]`);
        await edit.click();
        await expect(preview).toHaveAttribute('src', assistant.avatar);
        await file.setInputFiles({ ...png, buffer: Buffer.concat([png.buffer, Buffer.from('replacement')]) });
        await expect(preview).toHaveAttribute('src', /^data:/);
        llm.once('dialog', dialog => dialog.accept());
        await llm.locator('#llma-asst-cancel').click();
        await edit.click();
        await expect(preview).toHaveAttribute('src', assistant.avatar);
        expect(uploads).toBe(1);
        let response = await llm.request.get(assistant.avatar);
        expect(response.ok()).toBe(true);
        expect((await response.body()).equals(png.buffer)).toBe(true);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: assistant.id, scope });
    }
});
