import { test, expect, send, lastAssistant, setScenarios, mockRequests, api, useDocumentCaps, enableCodeToolsGlobally, resetCodeTools, reopen } from './fixtures';

test('the last system message and the next preview match the request, and Edit opens this assistant', async ({ llm }) => {
    // Leave room for the tool definitions and the whole history in the mock's small window.
    await useDocumentCaps(llm, { contextWindow: 16000 });
    try {
        await checkDraft(llm);
    } finally {
        await useDocumentCaps(llm, { contextWindow: 0 });
    }
});

async function checkDraft(llm: import('@playwright/test').Page) {
    await setScenarios([{ match: 'prompt probe', rounds: [{ text: 'probe complete' }] }]);
    await send(llm, 'prompt probe');
    await expect(lastAssistant(llm)).toContainText('probe complete');
    let sent = (await mockRequests()).find(r => r.messages.at(-1).content == 'prompt probe');
    await llm.locator('#llma-instructions-btn').click();
    await expect(llm.locator('#llma-inspect-view')).toHaveValue('last');
    await expect.poll(() => llm.locator('#llma-inspect-text').textContent()).toBe(sent.messages[0].content);
    let context = llm.locator('details').filter({ hasText: 'Estimated context including reply' });
    await context.locator('summary').click();
    await expect(context).toContainText('Tool definitions');
    await expect(context).toContainText('user · 12 characters');
    await expect(context).toContainText('16,000');
    await llm.locator('#llma-inspect-view').selectOption('next');
    await expect(llm.locator('#llma-inspect-source')).toContainText('Swarmie');
    expect(await llm.locator('#llma-inspect-text').textContent()).toBe(sent.messages[0].content);
    await llm.locator('#llma-inspect-edit').click();
    await expect(llm.locator('#llma-asst-name')).toHaveValue('Swarmie');
    await expect(llm.locator('#llma-instr-mode')).toHaveValue('chat');
    await llm.locator('#llma-instr-area').fill('UNSAVED marker {{assistantName}}');
    await llm.locator('.llma-params-section > summary').click();
    await llm.locator('#llma-asst-temperature').fill('0.2');
    await llm.locator('#llma-asst-max-tokens').fill('512');
    await llm.locator('#llma-instr-preview').click();
    await expect(llm.locator('#llma-draft-prompt')).toContainText('UNSAVED marker Swarmie');
    await llm.locator('#llma-instr-test-btn').click();
    await llm.locator('#llma-instr-test-input').fill('sample answer please');
    await llm.locator('#llma-instr-test-run').click();
    await expect(llm.locator('#llma-instr-test-run')).toBeEnabled();
    let sample = (await mockRequests()).find(r => r.messages.at(-1).content == 'sample answer please');
    expect(sample.messages[0].content).toContain('UNSAVED marker Swarmie');
    expect(sample.messages.some((m: any) => m.content == 'probe complete')).toBeTruthy();
    expect(sample.tools).toEqual(sent.tools);
    expect(sample.temperature).toBeCloseTo(0.2);
    expect(sample.max_tokens ?? sample.max_completion_tokens).toBe(512);
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let next = await api(llm, 'LLMAssistantPreviewInstructions', { threadId, model: 'mock-model' });
    expect(next.prompt).toBe(sent.messages[0].content);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.messages).toHaveLength(2);
}

test('tool descriptions use the unsaved assistant config for this sample only', async ({ llm }) => {
    let draft = { id: 'draft-caption', name: 'Draft caption', instructions: { chat: 'Caption it' },
        toolsEnabled: true, enabledToolIds: ['caption_image'], toolConfig: { caption_image: { defaultStyle: 'artistic' } } };
    for (let style of ['artistic', 'technical']) {
        draft.toolConfig.caption_image.defaultStyle = style;
        let sampleInput = 'caption config probe ' + style;
        let result = await api(llm, 'LLMAssistantPreviewInstructions', { model: 'mock-model', assistantId: draft.id, draft, sampleInput });
        expect(result.success, result.error).toBe(true);
        let sample = (await mockRequests()).find(r => r.messages.at(-1).content == sampleInput);
        let tool = sample.tools.find((t: any) => t.function.name == 'caption_image');
        expect(tool.function.description).toContain('default style (`' + style + '`)');
    }
    expect((await api(llm, 'LLMAssistantGetAssistants')).assistants.some((a: any) => a.id == draft.id)).toBe(false);
});

test('remote reasoning streams separately and visibility can change without resending', async ({ llm }, testInfo) => {
    await setScenarios([{ match: 'reason probe', rounds: [{ reasoning: 'A returned detail.', text: 'The answer.' }] }]);
    await send(llm, 'reason probe');
    await expect(lastAssistant(llm)).toContainText('The answer.');
    let block = lastAssistant(llm).locator('.llma-think');
    await expect(block).toHaveCount(1);
    await llm.locator('#llma-thinking-toggle-btn').click();
    await expect(llm.locator('#llma-thinking-mode')).toBeDisabled();
    await llm.locator('#llma-expand-done').check();
    await expect(block.locator('.llma-think-body')).toBeVisible();
    await llm.locator('#llma-show-reasoning').uncheck();
    await expect(block).toBeHidden();
    await llm.locator('#llma-show-reasoning').check();
    await expect(block).toBeVisible();
    await llm.keyboard.press('Escape');
    await expect(llm.locator('#llma-thinking-popover')).toBeHidden();
    await llm.setViewportSize({ width: 390, height: 844 });
    await expect(llm.locator('#llma-thinking-toggle-btn')).toContainText('Thinking');
    await llm.locator('#llma-thinking-toggle-btn').click();
    await expect(llm.locator('#llma-show-reasoning')).toBeInViewport();
    await llm.screenshot({ path: testInfo.outputPath('thinking-phone.png') });
});

test('matching inherited overrides are explained and a save preserves video instructions', async ({ llm }) => {
    let parent = 'e2e-instr-parent';
    let child = 'e2e-instr-child';
    try {
        for (let assistant of [
            { id: parent, name: 'Probe parent', instructions: { chat: { variants: [{ matchKind: 'exact', match: 'mock-model', text: 'Parent winner' }] } } },
            { id: child, name: 'Probe child', extends: parent, instructions: { chat: 'Child default', 'video-prompt': 'Video marker' } }
        ]) {
            expect((await api(llm, 'LLMAssistantSaveAssistant', { assistant })).success).toBe(true);
        }
        await llm.evaluate(async id => {
            await (window as any).llmaLoadAssistants();
            (window as any).llmaStartChatWithAssistant(id, { persist: false });
        }, child);
        await llm.locator('#llma-instructions-btn').click();
        await expect(llm.locator('#llma-inspect-source')).toContainText('Inherited from Probe parent');
        await expect(llm.locator('#llma-inspect-text')).toContainText('Parent winner');
        await llm.locator('#llma-inspect-edit').click();
        await expect(llm.locator('#llma-instr-source')).toContainText('Overrides default');
        await llm.locator('#llma-instr-area').fill('Changed child');
        await llm.locator('#llma-asst-save').click();
        await expect(llm.locator('#llma-asst-editor')).toBeHidden();
        let saved = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == child);
        expect(saved.instructions['video-prompt'].default).toBe('Video marker');
        expect(saved.instructions.chat.default).toBe('Changed child');
    } finally {
        for (let assistantId of [child, parent]) await api(llm, 'LLMAssistantDeleteAssistant', { assistantId });
    }
});

for (let kind of ['image', 'document']) {
    test(`next preview flags a pending ${kind} and leaves it in the composer`, async ({ llm }) => {
        let before = await mockRequests();
        let file = kind == 'image'
            ? { name: 'draft.png', mimeType: 'image/png', buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==', 'base64') }
            : { name: 'draft.txt', mimeType: 'text/plain', buffer: Buffer.from('pending document') };
        await llm.locator('#llma-attach-file').setInputFiles(file);
        let pending = llm.locator(kind == 'image' ? '#llma-attachment-preview img' : '#llma-document-chips .llma-doc-chip');
        await expect(pending).toBeVisible();
        await expect(llm.locator('.llma-doc-chip-reading')).toHaveCount(0);
        await llm.locator('#llma-instructions-btn').click();
        await expect(llm.locator('#llma-inspect-source')).toContainText('exclude pending attachments');
        await llm.keyboard.press('Escape');
        await expect(pending).toBeVisible();
        expect(await mockRequests()).toEqual(before);
    });
}

test('compare keeps each prepared prompt with its own model', async ({ llm }, testInfo) => {
    await llm.locator('#llma-compare-toggle').click();
    await llm.locator('#llma-model-select-b').selectOption('mock-model-b');
    await send(llm, 'compare instructions');
    await expect(llm.locator('.llma-compare-col')).toHaveCount(2);
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await llm.locator('#llma-instructions-btn').click();
    for (let lane of ['last', 'lastSecond']) {
        await llm.locator('#llma-inspect-view').selectOption(lane);
        let history = llm.locator('#llma-inspect-sections details').filter({ hasText: 'Prepared messages' });
        await history.locator('summary').click();
        await expect(history).toContainText('user · 20 characters');
        await expect(history).toContainText('No token estimate');
    }
    await expect(llm.locator('#llma-inspect-source')).toContainText('mock-model-b');
    let sent = (await mockRequests()).find(r => r.model == 'mock-model-b');
    expect(await llm.locator('#llma-inspect-text').textContent()).toBe(sent.messages[0].content);
    await llm.screenshot({ path: testInfo.outputPath('inspector.png') });
});

test('the assistant side panel opens the current editor directly', async ({ llm }) => {
    await send(llm, 'show panel');
    await expect(lastAssistant(llm)).toContainText('Mock reply');
    await llm.locator('#llma-asst-toggle').click();
    await llm.locator('#llma-panel-inner [data-action="edit"]').click();
    await expect(llm.locator('#llma-asst-name')).toHaveValue('Swarmie');
    await expect(llm.locator('#llma-instr-area')).toBeFocused();
});

test('a preview before the first send honors the pending tool switch without creating a chat', async ({ llm }) => {
    let tools = llm.locator('#llma-tools-toggle-btn');
    await expect(tools).toHaveAttribute('aria-pressed', 'true');
    await tools.click();
    await llm.locator('#llma-instructions-btn').click();
    await expect(llm.locator('#llma-inspect-source')).toContainText('Tools 0');
    expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(0);
    await llm.keyboard.press('Escape');
    await expect(llm.locator('#llma-instructions-overlay')).toBeHidden();
});

test('a compatible local model exposes thinking controls and remembers the generation mode', async ({ llm }) => {
    // Stand in for a listed local model. Qwen4RequestTests covers the corresponding engine request.
    await llm.evaluate(() => {
        let state = (0, eval)('LLMAState');
        state.availableModels = [{ id: state.currentModel, provider: 'hartsy-local' }];
    });
    await llm.locator('#llma-thinking-toggle-btn').click();
    let mode = llm.locator('#llma-thinking-mode');
    await mode.selectOption('on');
    await llm.locator('#llma-thinking-effort').selectOption('high');
    let request = () => llm.evaluate(() => (window as any).llmaBuildPayload('question', 'chat'));
    expect(await request()).toMatchObject({ enableThinking: true, thinkingEffort: 'high' });
    await mode.selectOption('off');
    expect((await request()).enableThinking).toBe(false);
    expect(await llm.evaluate(() => localStorage.getItem('llma.thinkingMode'))).toBe('off');
    await mode.selectOption('auto');
    expect(await request()).not.toHaveProperty('enableThinking');
    expect(await request()).not.toHaveProperty('thinkingEffort');
});

test('previewing an unsent Code chat includes code instructions and creates no thread', async ({ llm }) => {
    await enableCodeToolsGlobally(llm);
    try {
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        await llm.locator('#llma-instructions-btn').click();
        await expect(llm.locator('#llma-inspect-sections')).toContainText('Code mode');
        expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(0);
    } finally {
        await resetCodeTools(llm);
    }
});
