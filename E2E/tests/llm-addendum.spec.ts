import { test as base, expect, setScenarios, mockRequests, clearRequests, api, send } from './fixtures';
import type { Page } from '@playwright/test';

// The chat-model addendum: a style of kind llm is added to the system prompt the model actually answering sees. The mock serves two model ids, so every assertion is on the system prompt it recorded for each
// (through /__requests). No style ships for any model, so the first thing pinned is that nothing changes without one.

const A = 'mock-model';
const B = 'mock-model-b';
const OPT_OUT = 'e2e-addendum-optout';
const VARIANT = 'e2e-addendum-variant';
const PARENT = 'e2e-addendum-parent';
const CHILD = 'e2e-addendum-child';

const test = base.extend<{ llm: Page }>({
    llm: async ({ llm }, use) => {
        await clean(llm);
        await use(llm);
        await clean(llm);
    }
});

/** Leaves none of the user's styles, rules, switches or test assistants behind, so one spec never leaks into the next. */
async function clean(page: Page) {
    let listed = await api(page, 'LLMAssistantGetPromptStyles');
    for (let style of listed.styles ?? []) {
        for (let scope of style.scopes) {
            if (scope == 'personal' || scope == 'shared') {
                await api(page, 'LLMAssistantDeletePromptStyle', { id: style.id, scope: scope });
            }
        }
    }
    await api(page, 'LLMAssistantSetStyleOverrides', { overrides: [] });
    await api(page, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { llmAddenda: true, disabled: [] } }) });
    for (let id of [CHILD, PARENT, OPT_OUT, VARIANT]) {
        await api(page, 'LLMAssistantDeleteAssistant', { assistantId: id });
    }
    await clearRequests();
    await setScenarios([]);
}

async function saveStyle(page: Page, id: string, matches: string, body: string, extra: Record<string, unknown> = {}) {
    let saved = await api(page, 'LLMAssistantSavePromptStyle', { id: id, kind: 'llm', name: id, matches: matches, body: body, ...extra });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
}

/** Runs one headless turn on a model and returns the system prompt that model was sent. */
async function systemPromptFor(page: Page, model: string, extra: Record<string, unknown> = {}): Promise<string> {
    await clearRequests();
    let message = `question for ${model} ${Math.random().toString(36).slice(2)}`;
    await setScenarios([{ match: message, rounds: [{ text: 'Answered.' }] }]);
    let reply = await api(page, 'LLMAssistantRunTurn', { message: message, model: model, ...extra });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
    let requests = (await mockRequests()).filter(r => r.model == model);
    expect(requests.length).toBeGreaterThan(0);
    return requests[0].messages.find((m: any) => m.role === 'system').content;
}

async function saveAssistant(page: Page, id: string, extra: Record<string, unknown>) {
    let saved = await api(page, 'LLMAssistantSaveAssistant', { assistant: { id: id, name: id, icon: 'chat', instructions: {}, ...extra }, scope: 'personal' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
}

test('with no style written, the system prompt is exactly what it was, and the preview says nothing is added', async ({ llm }) => {
    let plain = await systemPromptFor(llm, A);
    expect(plain.length).toBeGreaterThan(0);
    let resolved = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A });
    expect(resolved.style).toBeNull();
    expect(resolved.addendum.applied).toBe(false);
    // A style for a different model changes nothing either.
    await saveStyle(llm, 'other-model', 'exact:not-this-one', 'Not for you.');
    expect(await systemPromptFor(llm, A)).toBe(plain);
});

test('a style for a model is added after the instruction, exactly once, and the same bytes every turn', async ({ llm }) => {
    let plain = await systemPromptFor(llm, A);
    await saveStyle(llm, 'a-only', `exact:${A}`, 'Answer in one short sentence.\r\nUse the tools sparingly.\r\n');
    let first = await systemPromptFor(llm, A);
    expect(first).toBe(`${plain.replace(/[\r\n]+$/, '')}\n\nAnswer in one short sentence.\nUse the tools sparingly.`);
    for (let i = 0; i < 2; i++) {
        expect(await systemPromptFor(llm, A)).toBe(first);
    }
    // The skills index, project instructions and session note, when there are any, come after it: the addendum sits directly after the instruction.
    expect(first.indexOf('Answer in one short sentence.')).toBeGreaterThan(plain.replace(/[\r\n]+$/, '').length - 1);
});

test('two models each get their own addendum, and a model with none gets none', async ({ llm }) => {
    let plain = await systemPromptFor(llm, A);
    await saveStyle(llm, 'for-a', `exact:${A}`, 'NOTE FOR MODEL A.');
    await saveStyle(llm, 'for-b', `exact:${B}`, 'NOTE FOR MODEL B.');
    let forA = await systemPromptFor(llm, A);
    let forB = await systemPromptFor(llm, B);
    expect(forA).toContain('NOTE FOR MODEL A.');
    expect(forA).not.toContain('NOTE FOR MODEL B.');
    expect(forB).toContain('NOTE FOR MODEL B.');
    expect(forB).not.toContain('NOTE FOR MODEL A.');
    // Switching the model changes the next request only: A is unchanged afterwards.
    expect(await systemPromptFor(llm, A)).toBe(forA);
    await api(llm, 'LLMAssistantDeletePromptStyle', { id: 'for-b', scope: 'personal' });
    expect(await systemPromptFor(llm, B)).toBe(plain);
});

test('each lane of a compare turn is told about its own model', async ({ llm }) => {
    await saveStyle(llm, 'for-a', `exact:${A}`, 'LANE A ADDENDUM.');
    await saveStyle(llm, 'for-b', `exact:${B}`, 'LANE B ADDENDUM.');
    await setScenarios([
        { match: 'compare me', model: A, rounds: [{ text: 'lane A says hi' }] },
        { match: 'compare me', model: B, rounds: [{ text: 'lane B says hi' }] }
    ]);
    await clearRequests();
    await llm.locator('#llma-compare-toggle').click();
    await llm.locator('#llma-model-select-b').selectOption(B);
    await send(llm, 'compare me');
    await expect(llm.locator('body')).toContainText('lane A says hi');
    await expect(llm.locator('body')).toContainText('lane B says hi');
    let requests = await mockRequests();
    let system = (model: string) => requests.find(r => r.model == model).messages.find((m: any) => m.role === 'system').content;
    expect(system(A)).toContain('LANE A ADDENDUM.');
    expect(system(A)).not.toContain('LANE B ADDENDUM.');
    expect(system(B)).toContain('LANE B ADDENDUM.');
    expect(system(B)).not.toContain('LANE A ADDENDUM.');
});

test('a chat in the interface gets the addendum of the model chosen in the composer', async ({ llm }) => {
    await saveStyle(llm, 'for-a', `exact:${A}`, 'COMPOSER ADDENDUM.');
    await setScenarios([{ match: 'typed hello', rounds: [{ text: 'Hi.' }] }]);
    await clearRequests();
    await send(llm, 'typed hello');
    await expect(llm.locator('.llma-msg-row.assistant').last()).toContainText('Hi.');
    let requests = await mockRequests();
    expect(requests[0].messages.find((m: any) => m.role === 'system').content).toContain('COMPOSER ADDENDUM.');
});

test('the master switch, a style\'s own switch, a rule, and an assistant\'s opt-out each stop it', async ({ llm }) => {
    let plain = await systemPromptFor(llm, A);
    await saveStyle(llm, 'for-a', `exact:${A}`, 'SWITCHED NOTE.');
    let on = await systemPromptFor(llm, A);
    expect(on).toContain('SWITCHED NOTE.');

    // Master switch.
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { llmAddenda: false } }) });
    expect(await systemPromptFor(llm, A)).toBe(plain);
    expect((await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).addendum.reason).toContain('switched off');
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { llmAddenda: true } }) });
    expect(await systemPromptFor(llm, A)).toBe(on);

    // The style's own switch.
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { disabled: ['for-a'] } }) });
    expect(await systemPromptFor(llm, A)).toBe(plain);
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { disabled: [] } }) });
    expect(await systemPromptFor(llm, A)).toBe(on);

    // A rule that sets the model to no style.
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'llm', match: A, style: 'off' }] });
    expect(await systemPromptFor(llm, A)).toBe(plain);
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [] });

    // An assistant that opts out; the default assistant is untouched.
    await saveAssistant(llm, OPT_OUT, { promptAddendum: false });
    expect(await systemPromptFor(llm, A, { assistantId: OPT_OUT })).not.toContain('SWITCHED NOTE.');
    expect(await systemPromptFor(llm, A)).toBe(on);
    expect((await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A, assistantId: OPT_OUT })).addendum.reason).toContain('assistant');
});

test('a more specific instruction variant of the assistant is used alone, and a rule still overrides it', async ({ llm }) => {
    await saveStyle(llm, 'by-glob', 'glob:mock-*', 'GLOB ADDENDUM.');
    // This assistant wrote its own instruction for exactly mock-model-b (exact, more specific than the style's glob); for mock-model it has only the default text.
    await saveAssistant(llm, VARIANT, { instructions: { chat: { default: 'Default text.', variants: [{ match: B, matchKind: 'exact', text: 'Text written for B.' }] } } });
    let forA = await systemPromptFor(llm, A, { assistantId: VARIANT });
    expect(forA).toContain('Default text.');
    expect(forA).toContain('GLOB ADDENDUM.');
    let forB = await systemPromptFor(llm, B, { assistantId: VARIANT });
    expect(forB).toContain('Text written for B.');
    expect(forB).not.toContain('GLOB ADDENDUM.');
    let preview = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: B, assistantId: VARIANT });
    expect(preview.addendum.applied).toBe(false);
    expect(preview.addendum.reason).toContain('more specific');
    // A rule the user made for the model always applies.
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'llm', match: B, style: 'by-glob' }] });
    expect(await systemPromptFor(llm, B, { assistantId: VARIANT })).toContain('GLOB ADDENDUM.');
});

test('a style limited to tools is added only when the turn offers tools', async ({ llm }) => {
    await saveStyle(llm, 'tools-only', `exact:${A}`, 'TOOL RULES.', { tasks: 'tools' });
    expect(await systemPromptFor(llm, A)).toContain('TOOL RULES.');
    await saveAssistant(llm, OPT_OUT, { toolsEnabled: false });
    expect(await systemPromptFor(llm, A, { assistantId: OPT_OUT })).not.toContain('TOOL RULES.');
});

test('the dry run reports the addendum and its tokens, which are inside the prompt estimate', async ({ llm }) => {
    let plain = await api(llm, 'LLMAssistantRunTurn', { message: 'just looking', model: A, dryRun: true });
    expect(plain.success, JSON.stringify(plain)).toBe(true);
    expect(plain.promptAddendum).toMatchObject({ applied: false, chars: 0, estimatedTokens: 0 });
    let body = 'Tighter tool-call rules for a small model. '.repeat(20).trim();
    await saveStyle(llm, 'for-a', `exact:${A}`, body);
    let withStyle = await api(llm, 'LLMAssistantRunTurn', { message: 'just looking', model: A, dryRun: true });
    expect(withStyle.promptAddendum).toMatchObject({ applied: true, styleId: 'for-a', scope: 'personal', via: 'match', chars: body.length + 2, estimatedTokens: Math.floor((body.length + 2) / 4) });
    expect(withStyle.systemPromptChars - plain.systemPromptChars).toBe(body.length + 2);
    expect(withStyle.estimatedPromptTokens).toBeGreaterThan(plain.estimatedPromptTokens);
    // Nothing was called by a dry run.
    expect(await mockRequests()).toHaveLength(0);
});

test('the preview in Settings > Prompt styles shows the winning style, why, and the cost', async ({ llm }) => {
    await saveStyle(llm, 'for-a', 'glob:mock-*', 'Preview text for the chat model.');
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="prompt-styles"]').click();
    let box = llm.locator('#llma-styles-llm');
    await expect(box.locator('li[data-style-id="for-a"]')).toContainText('glob:mock-*');
    await box.locator('.llma-resolve-model').fill(A);
    await box.locator('.llma-resolve-run').click();
    let result = box.locator('.llma-resolve-result');
    await expect(result).toContainText('for-a');
    await expect(result).toContainText('glob:mock-*');
    await expect(result.locator('.llma-addendum-state')).toHaveText('Added to the system prompt');
    await expect(result).toContainText('tokens');
    // A model no style matches.
    await box.locator('.llma-resolve-model').fill('gpt-unmatched');
    await box.locator('.llma-resolve-run').click();
    await expect(result.locator('.llma-addendum-state')).toHaveText('Nothing is added to the system prompt');
});

test('the master switch and a style\'s switch in Settings are saved and take effect', async ({ llm }) => {
    await saveStyle(llm, 'for-a', `exact:${A}`, 'UI SWITCH NOTE.');
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="prompt-styles"]').click();
    let box = llm.locator('#llma-styles-llm');
    let master = box.locator('.llma-addenda-master');
    await expect(master).toBeChecked();
    let row = box.locator('li[data-style-id="for-a"]');
    let styleSwitch = row.locator('.llma-style-enabled');
    await expect(styleSwitch).toBeChecked();

    await styleSwitch.uncheck();
    await expect.poll(async () => (await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).addendum.applied).toBe(false);
    // A style that is switched off is not offered as the winner either.
    expect((await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).style).toBeNull();
    // The saved switches show again after a reload.
    await llm.reload();
    await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
    // The page has finished starting once the model list is filled.
    await expect(llm.locator('#llma-model-select option[value="mock-model"]')).toHaveCount(1, { timeout: 30_000 });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="prompt-styles"]').click();
    await expect(llm.locator('#llma-styles-llm li[data-style-id="for-a"] .llma-style-enabled')).not.toBeChecked();
    await expect(llm.locator('#llma-styles-llm .llma-addenda-master')).toBeChecked();
    await box.locator('.llma-resolve-model').fill(A);
    await box.locator('.llma-resolve-run').click();
    await expect(box.locator('.llma-resolve-result .llma-addendum-state')).toHaveText('Nothing is added to the system prompt');
    await box.locator('li[data-style-id="for-a"] .llma-style-enabled').check();
    await expect.poll(async () => (await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).addendum.applied).toBe(true);

    await box.locator('.llma-addenda-master').uncheck();
    await expect.poll(async () => (await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).addendum.reason).toContain('switched off');
    await box.locator('.llma-addenda-master').check();
    await expect.poll(async () => (await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A })).addendum.applied).toBe(true);
});

test('an assistant can opt out in its editor, and the saved choice is kept', async ({ llm }) => {
    await saveAssistant(llm, OPT_OUT, { promptAddendum: true });
    expect((await api(llm, 'LLMAssistantGetAssistant', { assistantId: OPT_OUT })).assistant.promptAddendum).toBe(true);
    await saveAssistant(llm, OPT_OUT, { promptAddendum: false });
    expect((await api(llm, 'LLMAssistantGetAssistant', { assistantId: OPT_OUT })).assistant.promptAddendum).toBe(false);
    await llm.locator('#llma-settings-btn').click();
    await expect(llm.locator('#llma-asst-prompt-addendum')).toHaveCount(1);
});

test('the preview answers with the same decision a turn makes: tools, switched-off styles, rules, the assistant, a size warning', async ({ llm }) => {
    await saveStyle(llm, 'tools-only', `exact:${A}`, 'TOOL RULES.', { tasks: 'tools' });
    let resolve = (extra: Record<string, unknown> = {}) => api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A, ...extra });
    // The default assistant offers tools; the preview can be told otherwise, and a chat's own tools switch is read.
    expect((await resolve()).addendum.applied).toBe(true);
    expect((await resolve({ tools: 'false' })).addendum.applied).toBe(false);
    expect((await resolve({ tools: 'false' })).style).toBeNull();
    expect((await resolve({ tools: 'true' })).style.id).toBe('tools-only');

    // A rule that pins the model to a style that is switched off: nothing is added, and the reason says why (not "does not exist", and no other style).
    await saveStyle(llm, 'mine', 'glob:nothing-matches-*', 'MINE.');
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [{ axis: 'llm', match: A, style: 'mine' }] });
    expect((await resolve()).addendum.applied).toBe(true);
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { disabled: ['mine'] } }) });
    let pinned = await resolve();
    expect(pinned.addendum.applied).toBe(false);
    expect(pinned.addendum.reason).toContain("'mine'");
    expect(pinned.addendum.reason).toContain('switched off');
    expect(pinned.addendum.reason).not.toContain('does not exist');
    expect(await systemPromptFor(llm, A)).not.toContain('TOOL RULES.');
    expect(await systemPromptFor(llm, A)).not.toContain('MINE.');

    // The style is still named when a master switch stops it.
    await api(llm, 'LLMAssistantSetStyleOverrides', { overrides: [] });
    await api(llm, 'LLMAssistantSaveSettings', { settings: JSON.stringify({ promptStyles: { disabled: [], llmAddenda: false } }) });
    let off = await resolve();
    expect(off.style.id).toBe('tools-only');
    expect(off.addendum.applied).toBe(false);
    expect(off.addendum.reason).toContain('switched off');
});

test('an assistant or chat that does not exist is an error, not the default, and a made-up id leaves nothing behind', async ({ llm }) => {
    let unknown = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A, assistantId: 'no-such-assistant' });
    expect(unknown.success).toBe(false);
    expect(unknown.error).toContain('no-such-assistant');
    let noChat = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A, threadId: 'no-such-chat' });
    expect(noChat.success).toBe(false);
    // A real chat is read for its assistant.
    let made = await api(llm, 'LLMAssistantRunTurn', { message: 'make a chat', model: A });
    expect(made.success, JSON.stringify(made)).toBe(true);
    let known = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A, threadId: made.threadId });
    expect(known.success, JSON.stringify(known)).toBe(true);
});

test('a chat-model style over the size limit is refused, and a large one warns in the preview', async ({ llm }) => {
    let refused = await api(llm, 'LLMAssistantSavePromptStyle', { id: 'too-big', kind: 'llm', matches: `exact:${A}`, body: 'x'.repeat(6145) });
    expect(refused.success).toBe(false);
    expect(refused.error).toContain('6144');
    // The same text is fine for an image style.
    expect((await api(llm, 'LLMAssistantSavePromptStyle', { id: 'big-image', kind: 'image', matches: 'glob:*zzz*', body: 'x'.repeat(6145) })).success).toBe(true);
    await saveStyle(llm, 'large', `exact:${A}`, 'word '.repeat(500).trim());
    let preview = await api(llm, 'LLMAssistantResolvePromptStyle', { axis: 'llm', model: A });
    expect(preview.addendum.estimatedTokens).toBeGreaterThanOrEqual(500);
    expect(preview.addendum.warning).toContain('tokens');
    expect(await systemPromptFor(llm, A)).toContain('word word');
});

test('editing a child assistant does not override its parent\'s opt-out, and the editor shows what is inherited', async ({ llm }) => {
    await saveAssistant(llm, PARENT, { promptAddendum: false });
    await saveAssistant(llm, CHILD, { extends: PARENT, description: 'first' });
    let listed = (await api(llm, 'LLMAssistantGetAssistants')).assistants;
    expect(listed.find((a: any) => a.id == CHILD)._effectivePromptAddendum).toBe(false);

    await llm.evaluate(async () => { await (window as any).llmaLoadAssistants?.(); });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.evaluate((id) => { (0, eval)('llmaShowAssistantEditor')((0, eval)('LLMAState').assistants.find((a: any) => a.id == id)); }, CHILD);
    let box = llm.locator('#llma-asst-prompt-addendum');
    await expect(box).not.toBeChecked();
    await expect(llm.locator('#llma-asst-prompt-addendum-hint')).toContainText('Inherited from');
    await expect(llm.locator('#llma-asst-prompt-addendum-hint')).toContainText('off');
    // Change something else and save: the child still has no value of its own.
    await llm.locator('#llma-asst-desc').fill('edited by the e2e');
    await llm.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == CHILD).description).toBe('edited by the e2e');
    let child = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == CHILD);
    expect(child.promptAddendum).toBeUndefined();
    expect(child._effectivePromptAddendum).toBe(false);

    // Touching the box makes it the child's own value.
    await llm.evaluate((id) => { (0, eval)('llmaShowAssistantEditor')((0, eval)('LLMAState').assistants.find((a: any) => a.id == id)); }, CHILD);
    await llm.locator('#llma-asst-prompt-addendum').check();
    await llm.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == CHILD).promptAddendum).toBe(true);
    expect((await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == CHILD)._effectivePromptAddendum).toBe(true);
});

test('the chat-model section fits a phone width without scrolling sideways', async ({ llm }) => {
    // The page uses core's theme and Bootstrap classes only (no colors of its own), so this checks layout; the screenshot is kept for a look.
    await saveStyle(llm, 'a-fairly-long-style-id-for-layout', 'glob:some-very-long-model-name-pattern-*', 'Text.', { description: 'A long description that has to wrap on a narrow screen without pushing the page wider than it is.' });
    await llm.setViewportSize({ width: 375, height: 800 });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('#llma-nav-toggle').click();
    await llm.locator('.llma-modal-tab[data-tab="prompt-styles"]').click();
    let box = llm.locator('#llma-styles-llm');
    await expect(box.locator('.llma-addenda-master')).toBeAttached();
    await expect(box.locator('li[data-style-id]').first()).toBeAttached();
    await box.locator('.llma-addenda-master').scrollIntoViewIfNeeded();
    let overflow = await llm.evaluate(() => {
        let panel = document.getElementById('llma-settings-prompt-styles') as HTMLElement;
        let right = panel.getBoundingClientRect().right;
        let worst = Math.max(...[...panel.querySelectorAll('li, button, input, select')].map(el => el.getBoundingClientRect().right));
        return { scroll: panel.scrollWidth - panel.clientWidth, past: worst - right };
    });
    expect(overflow.scroll).toBeLessThanOrEqual(1);
    expect(overflow.past).toBeLessThanOrEqual(1);
    await llm.screenshot({ path: 'test-results/llm-addendum-phone.png' });
    await llm.setViewportSize({ width: 1280, height: 720 });
});

test('assistant editor explains which character details reach the model', async ({ llm }, testInfo) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.locator('#llma-create-asst-btn').click();
    let editor = llm.locator('#llma-asst-editor');
    await expect(editor).toContainText('The description is shown in assistant lists; it is not automatically included in chat instructions.');
    await expect(editor).toContainText('For a character\'s personality and behavior, use Instructions → Chat below');
    await editor.locator('#llma-asst-name').fill('Character guidance test');
    await editor.locator('#llma-asst-desc').fill('DISPLAY_ONLY_MARKER');
    await editor.locator('#llma-instr-area').fill('CHARACTER_PROMPT_MARKER: Speak gently and ask before acting.');
    await editor.locator('#llma-asst-roleplay').check();
    await editor.locator('#llma-asst-desc').scrollIntoViewIfNeeded();
    await llm.screenshot({ path: testInfo.outputPath('character-editor-guidance.png') });
    await editor.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.some((a: any) => a.name == 'Character guidance test')).toBe(true);
    let assistant = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.name == 'Character guidance test');
    try {
        let prompt = await systemPromptFor(llm, A, { assistantId: assistant.id });
        expect(prompt).toContain('CHARACTER_PROMPT_MARKER');
        expect(prompt).not.toContain('DISPLAY_ONLY_MARKER');
    }
    finally {
        await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: assistant.id });
    }
});

test('roleplay editor choice adds agency guidance to the actual model prompt', async ({ llm }) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.locator('#llma-create-asst-btn').click();
    await llm.locator('#llma-asst-name').fill('Roleplay agency test');
    await llm.locator('#llma-asst-roleplay').check();
    await llm.locator('#llma-asst-roleplay').scrollIntoViewIfNeeded();
    await llm.screenshot({ path: 'test-results/roleplay-editor.png' });
    await llm.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.some((a: any) => a.name == 'Roleplay agency test')).toBe(true);
    let assistant = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.name == 'Roleplay agency test');
    expect(assistant.roleplay).toBe(true);
    expect(assistant._effectiveRoleplay).toBe(true);
    let prompt = await systemPromptFor(llm, A, { assistantId: assistant.id });
    expect(prompt).toContain('Do not decide the user character');
    expect(prompt).toContain('distinguish observations from claims and speculation');
    let normal = await systemPromptFor(llm, A);
    expect(normal).not.toContain('Roleplay collaboratively.');
    await clearRequests();
    await setScenarios([{ regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: 'A concise scene summary.' }] }]);
    let first = await api(llm, 'LLMAssistantRunTurn', { message: 'Scene one', model: A, assistantId: assistant.id });
    expect(first.success).toBe(true);
    let turn = (await mockRequests()).find(r => r.messages?.some((m: any) => m.role == 'user' && String(m.content).includes('Scene one')));
    expect(turn.messages.find((m: any) => m.role == 'user').content).toContain('[Roleplay reminder, not written by the user:');
    let saved = await api(llm, 'LLMAssistantGetThread', { threadId: first.threadId });
    expect(saved.thread.messages.find((m: any) => m.role == 'user').content).toBe('Scene one');
    for (let text of ['Scene two', 'Scene three']) {
        expect((await api(llm, 'LLMAssistantRunTurn', { message: text, model: A, threadId: first.threadId })).success).toBe(true);
    }
    let compact = await api(llm, 'LLMAssistantCompactThread', { threadId: first.threadId, model: A });
    expect(compact.success).toBe(true);
    expect(compact.compacted).toBe(true);
    let summary = (await mockRequests()).find(r => JSON.stringify(r.messages).includes('Conversation to summarize:'));
    expect(summary.messages.find((m: any) => m.role == 'system').content).toContain('claims, theories and disputed details');
    expect(summary.messages.find((m: any) => m.role == 'system').content).toContain('possessions');
    await llm.locator('#llma-settings-close').click();
    await llm.evaluate((id: string) => (window as any).llmaStartChatWithAssistant(id, { persist: false }), assistant.id);
    await setScenarios([
        { match: 'compare roleplay', model: A, rounds: [{ text: 'Story A.' }] },
        { match: 'compare roleplay', model: B, rounds: [{ text: 'Story B.' }] }
    ]);
    await clearRequests();
    await llm.locator('#llma-compare-toggle').click();
    await llm.locator('#llma-model-select-b').selectOption(B);
    await send(llm, 'compare roleplay');
    await expect(llm.locator('body')).toContainText('Story A.');
    await expect(llm.locator('body')).toContainText('Story B.');
    let lanes = (await mockRequests()).filter(r => [A, B].includes(r.model));
    expect(lanes).toHaveLength(2);
    for (let lane of lanes) {
        expect(lane.messages.find((m: any) => m.role == 'system').content).toContain('Roleplay collaboratively.');
        let userText = lane.messages.find((m: any) => m.role == 'user').content;
        expect(userText.match(/\[Roleplay reminder/g)).toHaveLength(1);
    }
    await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: assistant.id });
});

test('roleplay editor follows parent changes until explicitly overridden', async ({ llm }) => {
    await saveAssistant(llm, PARENT, { roleplay: true });
    await llm.evaluate(async () => { await (window as any).llmaLoadAssistants?.(); });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    await llm.locator('#llma-create-asst-btn').click();
    await llm.locator('#llma-asst-name').fill('Roleplay inherited test');
    let parent = llm.locator('#llma-asst-extends');
    let box = llm.locator('#llma-asst-roleplay');
    await parent.selectOption(PARENT);
    await expect(box).toBeChecked();
    await parent.selectOption('');
    await expect(box).not.toBeChecked();
    await parent.selectOption(PARENT);
    await expect(box).toBeChecked();
    await box.uncheck();
    await parent.selectOption('');
    await parent.selectOption(PARENT);
    await expect(box).not.toBeChecked();
    await llm.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.name == 'Roleplay inherited test')?.roleplay).toBe(false);
    let made = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.name == 'Roleplay inherited test');
    await llm.evaluate(async () => { await (window as any).llmaLoadAssistants?.(); });
    await llm.evaluate((id) => { (0, eval)('llmaShowAssistantEditor')((0, eval)('LLMAState').assistants.find((a: any) => a.id == id)); }, made.id);
    await expect(box).not.toBeChecked();
    await llm.locator('#llma-asst-roleplay-inherit').click();
    await expect(box).toBeChecked();
    await llm.locator('#llma-asst-save').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == made.id)?._effectiveRoleplay).toBe(true);
    let reset = (await api(llm, 'LLMAssistantGetAssistants')).assistants.find((a: any) => a.id == made.id);
    expect(reset.roleplay == null).toBe(true);
    await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: made.id });
});
