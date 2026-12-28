import { test as base, expect, setMode, setScenarios, mockRequests, clearRequests, api, send, lastAssistant, reopen, turn, enableScheduleTools, resetScheduleTools, clearSchedules } from './fixtures';
import type { Page } from '@playwright/test';

// Rewrite controls: which switch decides whether a generation's prompt is rewritten (per call, per chat, per assistant, the model's rule, the entry point, the main switch), the composer's popover and preview,
// the assistant editor and the entry point switches in Settings. There is no image backend, so a generation fails after the generation hook ran; what is observed is whether the scripted chat model was asked for a
// rewrite. Every case uses its own prompt, so the rewrite cache never answers for the model.

const MYSTERY = 'e2e-mystery.safetensors';
const OTHER = 'e2e-rewrite-other';

const test = base.extend<{ llm: Page }>({
    llm: async ({ llm }, use) => {
        await clean(llm);
        await use(llm);
        await clean(llm);
    }
});

/** Puts back everything the specs here change: the switches, the model rules and the default assistant. */
async function clean(page: Page) {
    await setSwitches(page, false);
    expect((await api(page, 'LLMAssistantSetStyleOverrides', { overrides: [] })).success).toBe(true);
    for (let assistantId of ['default', OTHER]) {
        await api(page, 'LLMAssistantDeleteAssistant', { assistantId: assistantId, scope: 'personal' });
    }
    await clearRequests();
    await setScenarios([]);
}

async function setSwitches(page: Page, auto: boolean, chat = 'default', generate = 'default') {
    let reply = await api(page, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptRewrite: { auto: auto, entryPoints: { chat: chat, generate: generate } } }) });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
}

async function setAssistant(page: Page, autoEnhance: boolean | null) {
    let current = (await api(page, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    let saved = await api(page, 'LLMAssistantSaveAssistant', { assistant: { ...current, autoEnhance: autoEnhance }, scope: 'personal' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
}

/** The requests that asked the model to rewrite a prompt (a chat turn and a title are requests too). */
async function rewrites(): Promise<any[]> {
    return (await mockRequests()).filter(r => (r.messages ?? []).some((m: any) => m.role === 'user' && String(m.content).startsWith('<idea>')));
}

/** Sends a chat message that makes the model call generate_image with a prompt of its own, and returns the rewrite requests that caused. */
async function draw(page: Page, label: string, args: Record<string, unknown> = {}): Promise<any[]> {
    await clearRequests();
    await setScenarios([
        { match: `idea-${label}`, rounds: [{ text: `A rewritten picture ${label}.` }] },
        turn(`draw ${label}`, [{ name: 'generate_image', arguments: { prompt: `idea-${label}`, model: MYSTERY, ...args } }], `Done ${label}.`),
    ]);
    await setMode(page, 'auto');
    await send(page, `draw ${label}`);
    await expect(lastAssistant(page)).toContainText(`Done ${label}.`);
    return await rewrites();
}

/** The same through the Generate tab's route. */
async function generate(page: Page, label: string, body: Record<string, unknown> = {}): Promise<any[]> {
    await clearRequests();
    await setScenarios([{ match: `idea-${label}`, rounds: [{ text: `A rewritten picture ${label}.` }] }]);
    await api(page, 'GenerateText2Image', { images: 1, model: MYSTERY, prompt: `idea-${label}`, ...body });
    return await rewrites();
}

async function activeThread(page: Page): Promise<any> {
    let id = await page.evaluate(() => (0, eval)('LLMAState').activeThreadId);
    return (await api(page, 'LLMAssistantGetThread', { threadId: id })).thread;
}

async function openPopover(page: Page) {
    await page.locator('#llma-enhance-btn').click();
    await expect(page.locator('#llma-enhance-popover')).toBeVisible();
}

async function chooseForChat(page: Page, value: 'default' | 'on' | 'off') {
    await openPopover(page);
    await page.locator(`label[for="llma-enhance-chat-${value}"]`).click();
    await expect(page.locator(`#llma-enhance-chat-${value}`)).toBeChecked();
    await page.keyboard.press('Escape');
    await expect(page.locator('#llma-enhance-popover')).toBeHidden();
}

test('everything off by default: neither the image tool nor the Generate tab asks for a rewrite', async ({ llm }) => {
    expect(await draw(llm, 'default-off')).toHaveLength(0);
    expect(await generate(llm, 'default-off-tab')).toHaveLength(0);
});

test('every off switch stops the image tool\'s rewrite while the switches below it say on', async ({ llm }) => {
    await setSwitches(llm, true);
    expect(await draw(llm, 'main-on')).toHaveLength(1);

    // The entry point.
    await setSwitches(llm, true, 'off');
    expect(await draw(llm, 'entry-off')).toHaveLength(0);

    // The model's rule of no style, above an entry point that says on.
    await setSwitches(llm, true, 'on');
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'image', match: MYSTERY, style: 'off' }] });
    expect(await draw(llm, 'model-off')).toHaveLength(0);
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [] });
    expect(await draw(llm, 'model-back')).toHaveLength(1);

    // The assistant.
    await setAssistant(llm, false);
    expect(await draw(llm, 'assistant-off')).toHaveLength(0);

    // The chat.
    await setAssistant(llm, true);
    await chooseForChat(llm, 'off');
    expect(await draw(llm, 'chat-off')).toHaveLength(0);

    // The call, above a chat that says on.
    await chooseForChat(llm, 'on');
    expect(await draw(llm, 'chat-on')).toHaveLength(1);
    expect(await draw(llm, 'call-off', { rewrite: 'off' })).toHaveLength(0);
});

test('per chat beats per assistant, which beats the entry point and the main switch', async ({ llm }) => {
    // The assistant turns it on although the main switch and the chats switch are off.
    await setSwitches(llm, false, 'off');
    await setAssistant(llm, true);
    expect(await draw(llm, 'assistant-wins')).toHaveLength(1);
    // The chat turns it off again.
    await chooseForChat(llm, 'off');
    expect(await draw(llm, 'chat-wins')).toHaveLength(0);
    // And on over an assistant that says off.
    await setSwitches(llm, true);
    await setAssistant(llm, false);
    await chooseForChat(llm, 'default');
    expect(await draw(llm, 'assistant-beats-main')).toHaveLength(0);
    await chooseForChat(llm, 'on');
    expect(await draw(llm, 'chat-beats-assistant')).toHaveLength(1);
});

test('the chats and Generate tab switches are separate, and a chat or assistant switch does not reach the Generate tab', async ({ llm }) => {
    await setSwitches(llm, false, 'on', 'default');
    await setAssistant(llm, true);
    expect(await generate(llm, 'tab-follows-main')).toHaveLength(0);
    expect(await draw(llm, 'chat-entry-on')).toHaveLength(1);
    await setSwitches(llm, true, 'default', 'off');
    await setAssistant(llm, null);
    expect(await generate(llm, 'tab-off')).toHaveLength(0);
    expect(await draw(llm, 'chat-follows-main')).toHaveLength(1);
    await setSwitches(llm, false, 'default', 'on');
    expect(await generate(llm, 'tab-on')).toHaveLength(1);
    let param = (await api(llm, 'ListT2IParams')).list.find((p: any) => p.name == 'LLM Auto-Enhance Prompt').id;
    expect(await generate(llm, 'tab-call-off', { [param]: 'off' })).toHaveLength(0);
});

test('the chat switch is chosen before the first message, stored with the chat, and kept per chat across a reload', async ({ llm }) => {
    await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
    await chooseForChat(llm, 'on');
    await expect(llm.locator('#llma-enhance-label')).toHaveText('On');
    expect(await draw(llm, 'first-message')).toHaveLength(1);
    let first = await activeThread(llm);
    expect(first.autoEnhance).toBe(true);

    await llm.locator('#llma-new-thread-btn').click();
    let card = llm.locator('.llma-assistant-card').first();
    if (await card.isVisible()) {
        await card.click();
    }
    await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
    await openPopover(llm);
    await expect(llm.locator('#llma-enhance-chat-default')).toBeChecked();
    await llm.keyboard.press('Escape');
    expect(await draw(llm, 'second-chat')).toHaveLength(0);
    let second = await activeThread(llm);
    expect(second.id).not.toBe(first.id);
    expect(second.autoEnhance).toBeUndefined();

    await reopen(llm);
    await llm.evaluate(id => (0, eval)('llmaSwitchThread')(id), first.id);
    await expect(llm.locator('#llma-enhance-label')).toHaveText('On');
    await openPopover(llm);
    await expect(llm.locator('#llma-enhance-chat-on')).toBeChecked();
    await expect(llm.locator('#llma-enhance-status')).toContainText('this chat');
    await llm.locator('label[for="llma-enhance-chat-default"]').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: first.id })).thread.autoEnhance ?? null).toBeNull();
});

test('the All chats switch in the popover is the chats switch in the settings', async ({ llm }) => {
    await openPopover(llm);
    await llm.locator('#llma-enhance-all').selectOption('on');
    await expect(llm.locator('#llma-enhance-label')).toHaveText('On');
    await expect(llm.locator('#llma-enhance-status')).toContainText('All chats');
    expect((await api(llm, 'LLMAssistantGetSettings')).settings.promptRewrite.entryPoints.chat).toBe('on');
});

test('the preview shows the original beside the rewrite, with the style, and generates nothing, even when switched off', async ({ llm }) => {
    await setScenarios([{ match: 'preview cat', rounds: [{ text: 'A luminous preview cat on a sill.' }] }]);
    await llm.locator('#llma-input').fill('preview cat');
    await openPopover(llm);
    await llm.locator('#llma-enhance-preview-btn').click();
    let dialog = llm.locator('#llma-rewrite-overlay');
    await expect(dialog).toBeVisible();
    await expect(llm.locator('#llma-rewrite-preview-prompt')).toHaveValue('preview cat');
    await llm.locator('#llma-rewrite-preview-model').fill(MYSTERY);
    await clearRequests();
    await llm.locator('#llma-rewrite-preview-run').click();
    await expect(dialog.locator('.llma-preview-rewritten')).toHaveText('A luminous preview cat on a sill.');
    await expect(dialog.locator('.llma-preview-original')).toHaveText('preview cat');
    await expect(llm.locator('#llma-rewrite-preview-result')).toContainText('generic');
    await expect(llm.locator('#llma-rewrite-preview-policy')).toContainText('Off');
    expect(await mockRequests()).toHaveLength(1);
    expect(await rewrites()).toHaveLength(1);
    await llm.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await expect(llm.locator('#llma-input')).toHaveValue('preview cat');
});

test('the preview shows the warnings of a rewrite that fell back', async ({ llm }) => {
    await setScenarios([{ match: 'failing preview', rounds: [{ error: { status: 500, message: 'upstream down' } }] }]);
    await llm.locator('#llma-input').fill('failing preview');
    await openPopover(llm);
    await llm.locator('#llma-enhance-preview-btn').click();
    await llm.locator('#llma-rewrite-preview-run').click();
    await expect(llm.locator('#llma-rewrite-preview-result .llma-rewrite-state')).toContainText('Fell back');
    await expect(llm.locator('#llma-rewrite-preview-result .llma-rewrite-warning').first()).toBeVisible();
});

test('the policy route says which level decides, and a chat switch is set and cleared through the API', async ({ llm }) => {
    let policy = await api(llm, 'LLMAssistantGetRewritePolicy', {});
    expect(policy).toMatchObject({ success: true, run: false, decidedBy: 'master', entryPoint: 'chat', settings: { auto: false, chat: 'default', generate: 'default' } });
    let thread = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', autoEnhance: 'on' })).thread;
    expect(thread.autoEnhance).toBe(true);
    policy = await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id });
    expect(policy).toMatchObject({ run: true, decidedBy: 'chat' });
    policy = await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id, autoEnhance: 'off' });
    expect(policy).toMatchObject({ run: false, decidedBy: 'call' });
    expect((await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id, entryPoint: 'generate' }))).toMatchObject({ run: false, decidedBy: 'master' });
    expect((await api(llm, 'LLMAssistantSetThreadAutoEnhance', { threadId: thread.id, enabled: null })).autoEnhance).toBeNull();
    await setAssistant(llm, true);
    expect((await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id }))).toMatchObject({ run: true, decidedBy: 'assistant' });
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'image', match: MYSTERY, style: 'off' }] });
    await setAssistant(llm, null);
    expect((await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id, imageModel: MYSTERY }))).toMatchObject({ run: false, decidedBy: 'model' });
    expect((await api(llm, 'LLMAssistantSetThreadAutoEnhance', { threadId: thread.id, enabled: 'yes' })).error).toContain('true, false or null');
    expect((await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: 'nope' })).error).toContain('not found');
});

test('the assistant editor sets this assistant\'s switch and Default clears it', async ({ llm }) => {
    let own = async () => (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant.autoEnhance ?? null;
    let open = async () => {
        await llm.evaluate(async () => { await (0, eval)('llmaLoadAssistants')(); (0, eval)('llmaShowAssistantEditor')((0, eval)('LLMAState').assistants.find((a: any) => a.id == 'default')); });
    };
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await open();
    await expect(llm.locator('#llma-asst-auto-enhance')).toHaveValue('default');
    await llm.locator('#llma-asst-auto-enhance').selectOption('on');
    await llm.locator('#llma-asst-save').click();
    await expect.poll(own).toBe(true);
    await open();
    await expect(llm.locator('#llma-asst-auto-enhance')).toHaveValue('on');
    await llm.locator('#llma-asst-auto-enhance').selectOption('default');
    await llm.locator('#llma-asst-save').click();
    await expect.poll(own).toBeNull();
    await llm.locator('#llma-settings-close').click();
});

test('Settings > Prompt styles has a switch for chats and one for the Generate tab', async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="prompt-styles"]').click();
    let box = llm.locator('#llma-styles-image');
    await box.locator('.llma-rewrite-entry[data-entry="chat"]').selectOption('on');
    await box.locator('.llma-rewrite-entry[data-entry="generate"]').selectOption('off');
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetSettings')).settings?.promptRewrite?.entryPoints).toEqual({ chat: 'on', generate: 'off' });
    // Saving the main switch afterwards keeps them.
    await box.locator('.llma-rewrite-auto').check();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetSettings')).settings?.promptRewrite?.auto).toBe(true);
    expect((await api(llm, 'LLMAssistantGetSettings')).settings.promptRewrite.entryPoints).toEqual({ chat: 'on', generate: 'off' });
    await llm.locator('#llma-settings-close').click();
    await expect(llm.locator('#llma-enhance-label')).toHaveText('On');
});

test('the popover and the preview fit a phone width', async ({ llm }) => {
    await llm.setViewportSize({ width: 375, height: 740 });
    await openPopover(llm);
    let inside = async (selector: string) => {
        let box = (await llm.locator(selector).boundingBox())!;
        expect(box.x, selector).toBeGreaterThanOrEqual(0);
        expect(box.x + box.width, selector).toBeLessThanOrEqual(376);
        expect(box.y, selector).toBeGreaterThanOrEqual(0);
        expect(box.y + box.height, selector).toBeLessThanOrEqual(741);
    };
    await inside('#llma-enhance-popover');
    await llm.screenshot({ path: 'test-results/rewrite-popover-phone.png' });
    await llm.locator('#llma-enhance-preview-btn').click();
    await llm.locator('#llma-rewrite-preview-prompt').fill('phone cat');
    await llm.locator('#llma-rewrite-preview-run').click();
    await expect(llm.locator('.llma-preview-rewritten')).toBeVisible();
    await inside('.llma-rewrite-modal');
    await llm.screenshot({ path: 'test-results/rewrite-preview-phone.png' });
});

/** A new preset that switches the rewrite on, made the default assistant's default for the image tool. Its name is new each time, so no cached preset list answers for it. */
async function useEnhancingDefaultPreset(page: Page): Promise<string> {
    let param = (await api(page, 'ListT2IParams')).list.find((p: any) => p.name == 'LLM Auto-Enhance Prompt').id;
    let title = `E2E-Enhance-${Date.now()}`;
    let added = await api(page, 'AddNewPreset', { title: title, description: '', param_map: { [param]: 'on' } });
    expect(added.success, JSON.stringify(added)).toBe(true);
    let current = (await api(page, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    let saved = await api(page, 'LLMAssistantSaveAssistant', { assistant: { ...current, toolConfig: { generate_image: { defaultPreset: title } } }, scope: 'personal' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    return title;
}

test('a chat\'s own assistant decides, not the one selected, for the status and for a tool run by hand', async ({ llm }) => {
    await setSwitches(llm, true);
    await setAssistant(llm, true);
    let other = { id: OTHER, name: OTHER, icon: 'chat', instructions: {}, enabledToolIds: ['generate_image'] };
    let saved = await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...other, autoEnhance: false }, scope: 'personal' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    let thread = (await api(llm, 'LLMAssistantCreateThread', { assistantId: OTHER })).thread;
    // What a reload of the assistant list does: the open chat is the other assistant's, the selected one is the default.
    await llm.evaluate(async id => {
        await (0, eval)('llmaLoadAssistants')();
        await (0, eval)('llmaSwitchThread')(id);
        (0, eval)('LLMAState').activeAssistantId = 'default';
        await (0, eval)('llmaRewriteControls').refresh();
    }, thread.id);
    await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
    await openPopover(llm);
    await expect(llm.locator('#llma-enhance-status')).toContainText('the assistant');
    await llm.keyboard.press('Escape');
    // The route answers for the chat's assistant even when the request names another.
    expect(await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id, assistantId: 'default' })).toMatchObject({ run: false, decidedBy: 'assistant' });
    let byHand = async (label: string) => {
        await clearRequests();
        await setScenarios([{ match: `idea-${label}`, rounds: [{ text: `A rewritten picture ${label}.` }] }]);
        await llm.evaluate(async args => {
            (0, eval)('LLMAState').activeAssistantId = 'default';
            await (0, eval)('llmaRunToolDirect')({ id: 'generate_image' }, args);
        }, { prompt: `idea-${label}`, model: MYSTERY });
        // The tool really ran as the chat's assistant: it was not refused before reaching the generation.
        let messages = (await api(llm, 'LLMAssistantGetThread', { threadId: thread.id })).thread.messages;
        let result = messages[messages.length - 1].toolCalls[0].result;
        expect(String(result.error ?? ''), JSON.stringify(result)).not.toContain('not enabled');
        return await rewrites();
    };
    expect(await byHand('hand-off')).toHaveLength(0);
    // The route does the same for a caller that gives only the chat.
    await clearRequests();
    await api(llm, 'LLMAssistantExecuteTool', { toolId: 'generate_image', threadId: thread.id, arguments: { prompt: 'idea-route-off', model: MYSTERY } });
    expect(await rewrites()).toHaveLength(0);
    await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...other, autoEnhance: true }, scope: 'personal' });
    await setAssistant(llm, false);
    expect(await byHand('hand-on')).toHaveLength(1);
    // The picker offers what the chat's assistant may run, whoever is selected; a new chat goes back to the selected one.
    let offered = () => llm.evaluate(() => {
        (0, eval)('LLMAState').activeAssistantId = 'default';
        return (0, eval)('llmaPickerTools')().map((t: any) => t.id);
    });
    expect(await offered()).toEqual(['generate_image']);
    await llm.evaluate(() => (0, eval)('llmaStartChatWithAssistant')('default', { persist: false }));
    expect((await offered()).length).toBeGreaterThan(1);
    expect(await llm.evaluate(() => (0, eval)('LLMAState').activeThreadAssistantId)).toBeNull();
});

test('a default preset\'s rewrite setting counts for a chat with no switch of its own, and gives way to one that has it', async ({ llm }) => {
    let preset = await useEnhancingDefaultPreset(llm);
    try {
        await llm.evaluate(async () => { await (0, eval)('llmaRewriteControls').refresh(); });
        await expect(llm.locator('#llma-enhance-label')).toHaveText('On');
        await openPopover(llm);
        await expect(llm.locator('#llma-enhance-status')).toContainText(preset);
        await llm.keyboard.press('Escape');
        expect(await draw(llm, 'preset-default')).toHaveLength(1);

        await chooseForChat(llm, 'off');
        await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
        let thread = await activeThread(llm);
        expect(await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id })).toMatchObject({ run: false, decidedBy: 'chat', preset: null });
        expect(await draw(llm, 'preset-chat-off')).toHaveLength(0);
        // The call's own params still win, and so does the preset when the call names it.
        let param = (await api(llm, 'ListT2IParams')).list.find((p: any) => p.name == 'LLM Auto-Enhance Prompt').id;
        expect(await draw(llm, 'params-over-chat', { params: { [param]: 'on' } })).toHaveLength(1);
        expect(await draw(llm, 'named-preset', { preset: preset })).toHaveLength(1);
    }
    finally {
        await api(llm, 'DeletePreset', { preset: preset });
    }
});

test('the chat a schedule lists its runs under takes the switch of the chat that made the schedule', async ({ llm }) => {
    await enableScheduleTools(llm);
    try {
        let maker = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', autoEnhance: false })).thread;
        await setScenarios([{ match: 'rewrite-sched', rounds: [{ text: 'Ran.' }] }]);
        let made = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'schedule_create', threadId: maker.id, arguments: { title: 'Pictures', prompt: 'rewrite-sched', everyMinutes: 60, model: 'mock-model' } });
        expect(made.result.success, JSON.stringify(made)).toBe(true);
        let id = (await api(llm, 'LLMAssistantGetSchedules')).schedules[0].id;
        let started = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: id });
        expect(started.started, JSON.stringify(started)).toBe(true);
        let run = (await api(llm, 'LLMAssistantGetThread', { threadId: started.threadId })).thread;
        expect(run.autoEnhance).toBe(false);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: run.parentThreadId })).thread.autoEnhance).toBe(false);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: started.threadId })).thread.sessionStatus, { timeout: 30_000 }).toBe('done');
    }
    finally {
        await clearSchedules(llm);
        await resetScheduleTools(llm);
    }
});

test('creating a chat takes the switch as a boolean or as text, and refuses anything else', async ({ llm }) => {
    for (let [sent, stored] of [[true, true], [false, false], ['off', false], ['default', null]] as const) {
        let reply = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', autoEnhance: sent });
        expect(reply.thread.autoEnhance ?? null, String(sent)).toBe(stored);
    }
    let before = (await api(llm, 'LLMAssistantGetThreads')).threads.length;
    let refused = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', autoEnhance: 'maybe' });
    expect(refused.error).toContain('autoEnhance must be');
    expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(before);
    // A chat that is on, for a model with no style: nothing would be rewritten, and the model is what says so.
    let thread = (await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', autoEnhance: true })).thread;
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'image', match: MYSTERY, style: 'off' }] });
    expect(await api(llm, 'LLMAssistantGetRewritePolicy', { threadId: thread.id, imageModel: MYSTERY })).toMatchObject({ run: false, decidedBy: 'model' });
});

test('a switch changed while the chat is being created is kept', async ({ llm }) => {
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        await new Promise(resolve => setTimeout(resolve, 2500));
        await route.continue();
    });
    await chooseForChat(llm, 'on');
    let asked = llm.waitForRequest('**/API/LLMAssistantCreateThread');
    await send(llm, 'hello while creating');
    await asked;
    await chooseForChat(llm, 'off');
    await expect(llm.locator('.llma-msg-row.assistant .llma-msg-bubble').last()).toContainText('Mock reply');
    await expect.poll(async () => (await activeThread(llm)).autoEnhance).toBe(false);
    await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
});

for (let [name, later] of [['and left alone', null], ['and then chosen otherwise', 'on']] as const) {
    test(`a new chat started while one is being created, ${name}, does not change the switch of the one being created`, async ({ llm }) => {
        let release: () => void;
        let held = new Promise<void>(resolve => release = resolve);
        await llm.route('**/API/LLMAssistantCreateThread', async route => {
            await held;
            await route.continue();
        });
        await chooseForChat(llm, 'off');
        let asked = llm.waitForRequest('**/API/LLMAssistantCreateThread');
        // Sending blocks navigation while preparing. Use the draft creation path used by the tool picker.
        let creating = llm.evaluate(() => (0, eval)('llmaCreateThread(LLMAState.activeAssistantId)'));
        await asked;
        try {
            await llm.evaluate(async value => {
                (0, eval)('llmaStartChatWithAssistant')('default', { persist: false });
                if (value) {
                    await (0, eval)('llmaRewriteControls').setChat(value);
                }
            }, later);
        }
        finally {
            release!();
        }
        expect(await creating).toBeNull();
        expect(await llm.evaluate(() => (0, eval)('LLMAState.activeThreadAutoEnhance'))).toBe(later ? true : null);
        let threads = (await api(llm, 'LLMAssistantGetThreads')).threads;
        expect(threads).toHaveLength(1);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: threads[0].id })).thread.autoEnhance).toBe(false);
    });
}

test('the preview\'s button keeps the keyboard while a rewrite runs, and does not start a second one', async ({ llm }) => {
    let release: () => void = () => {};
    let held = new Promise<void>(resolve => release = resolve);
    let asked = 0;
    await llm.route('**/API/LLMAssistantRewritePrompt', async route => {
        asked++;
        await held;
        await route.continue();
    });
    await setScenarios([{ match: 'focus cat', rounds: [{ text: 'A focused cat.' }] }]);
    await openPopover(llm);
    await llm.locator('#llma-enhance-preview-btn').click();
    await llm.locator('#llma-rewrite-preview-prompt').fill('focus cat');
    let run = llm.locator('#llma-rewrite-preview-run');
    await run.focus();
    await llm.keyboard.press('Enter');
    await expect.poll(() => asked).toBe(1);
    await expect(run).toHaveAttribute('aria-disabled', 'true');
    await expect(run).toBeFocused();
    await llm.keyboard.press('Enter');
    release();
    await expect(llm.locator('.llma-preview-rewritten')).toHaveText('A focused cat.');
    await expect(run).toHaveAttribute('aria-disabled', 'false');
    await expect(run).toBeFocused();
    expect(asked).toBe(1);
});

test('the popover and the preview say what changed through the one announcer', async ({ llm }) => {
    await llm.evaluate(() => {
        (window as any).heard = [];
        let region = document.getElementById('llma-announcer')!;
        new MutationObserver(() => region.textContent && (window as any).heard.push(region.textContent)).observe(region, { childList: true, characterData: true, subtree: true });
    });
    let heard = (): Promise<string> => llm.evaluate(() => (window as any).heard.join('\n'));
    await expect(llm.locator('#llma-enhance-status[role], #llma-enhance-status[aria-live], #llma-rewrite-preview-result[role], #llma-rewrite-preview-result[aria-live]')).toHaveCount(0);
    await openPopover(llm);
    await llm.locator('label[for="llma-enhance-chat-on"]').click();
    await expect.poll(heard).toContain('Decided by this chat.');
    await llm.locator('#llma-enhance-preview-btn').click();
    await llm.locator('#llma-rewrite-preview-run').click();
    await expect.poll(heard).toContain('Write a prompt to preview.');
    await setScenarios([{ match: 'spoken cat', rounds: [{ text: 'A spoken cat.' }] }]);
    await llm.locator('#llma-rewrite-preview-prompt').fill('spoken cat');
    await llm.locator('#llma-rewrite-preview-run').click();
    await expect.poll(heard).toContain('A spoken cat.');
    await llm.keyboard.press('Escape');
    // With the popover closed, reading the setting again (as opening a chat does) says nothing.
    await llm.evaluate(() => (window as any).heard = []);
    await llm.evaluate(async () => {
        (0, eval)('LLMAState').activeThreadAutoEnhance = false;
        await (0, eval)('llmaRewriteControls').refresh();
    });
    await expect(llm.locator('#llma-enhance-label')).toHaveText('Off');
    await llm.waitForTimeout(500);
    expect(await heard()).not.toContain('Decided by');
});
