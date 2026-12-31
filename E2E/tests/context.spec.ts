import { test, expect, send, lastAssistant, setScenarios, mockRequests, api, switchOffBuiltInTools, restoreTools } from './fixtures';
import type { Page } from '@playwright/test';

// How full a chat is (token usage and the model's window), and shortening a long chat with a summary. The mock states a 4000-token window for
// "mock-model" and none for "mock-model-b", and every reply can report its own usage.

test('reply timing stays separate from next request estimates', async ({ llm }) => {
    await setScenarios([exchange('Timing sample', 'Measured reply.', 240, 20)]);
    await send(llm, 'Timing sample');
    await expect(lastAssistant(llm)).toContainText('Measured reply.');
    await llm.locator('#llma-ctx-open').click();
    let panel = llm.locator('#llma-context-body');
    await panel.getByText('Last reply performance').click();
    await expect(panel).toContainText('First output');
    await expect(panel).toContainText('Output tokens per second');
    await expect(panel).toContainText('approval waits');
    if (process.env.LLMA_SCREENSHOTS) {
        await llm.screenshot({ path: process.env.LLMA_SCREENSHOTS + '/performance.png' });
    }
});

const HEADING = '[Summary of the earlier conversation, which was shortened to save space]';

/** One scripted exchange whose reply reports `prompt` + `completion` tokens, so the chat looks that big to the client and the server. */
function exchange(match: string, reply: string, prompt: number, completion = 100) {
    return { match, rounds: [{ text: reply, usage: { prompt_tokens: prompt, completion_tokens: completion } }] };
}

/** The scripted answer to the summarizer's request (its prompt opens "Conversation to summarize:" or "Summary so far:"). */
function summarizer(text: string, delayMs = 0) {
    return { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text, delayMs }] };
}

/** Open the all-model defaults without toggling an already open section on repeated visits. */
async function openDefaults(page: Page) {
    await page.locator('#llma-settings-btn').click();
    await expect(page.locator('#llma-settings-overlay')).toBeVisible();
    await page.locator('.llma-modal-tab[data-tab="models"]').click();
    if (!await page.locator('#llma-settings-context-form').isVisible()) {
        await page.locator('#llma-context-defaults > summary').click();
    }
}

/** Sets the Context settings through the dialog. Defaults are restored by the `afterEach` below. */
async function setContext(page: Page, options: { window?: number; auto?: boolean; threshold?: number; messages?: number }) {
    await openDefaults(page);
    if (options.messages !== undefined) {
        await page.locator('#llma-s-context').fill(String(options.messages));
    }
    if (options.window !== undefined) {
        await page.locator('#llma-s-context-window').fill(String(options.window));
    }
    if (options.auto !== undefined) {
        await page.locator('#llma-s-auto-compact').setChecked(options.auto);
    }
    if (options.threshold !== undefined) {
        await page.locator('#llma-s-compact-threshold').fill(String(options.threshold));
    }
    await page.locator('#llma-settings-save').click();
    await expect(page.locator('#llma-settings-overlay')).toBeHidden();
}

/** The bodies of the chat requests whose newest user message holds `text`. */
async function requestsFor(text: string): Promise<any[]> {
    return (await mockRequests()).filter(r => {
        let lastUser = [...(r.messages ?? [])].reverse().find((m: any) => m.role === 'user');
        return String(lastUser?.content ?? '').includes(text);
    });
}

/** Messages of a request that are not the system prompt. */
const conversation = (request: any): any[] => request.messages.filter((m: any) => m.role !== 'system');

/** Sends one message and waits for its reply to finish. */
async function exchangeWith(page: Page, text: string, replyContains: string) {
    await send(page, text);
    await expect(lastAssistant(page)).toContainText(replyContains);
    await expect(page.locator('#llma-send-btn')).toBeVisible();
}

// The built-in tools' definitions cost about 4,200 tokens, more than the mock's 4,000-token window, so these specs (which script their own usage
// against that window) run with the built-in tools off. The ones that were on are turned back on afterwards.
let toolsWereOn: any[] = [];

test.beforeEach(async ({ llm }) => {
    toolsWereOn = await switchOffBuiltInTools(llm);
});

test.afterEach(async ({ llm }) => {
    // Choosing a model saves the page's own copy of the settings, so that goes first; the resets then have the last word.
    // The chosen model is remembered, and two specs pick the one with no stated window.
    await llm.locator('#llma-model-select').selectOption('mock-model');
    await llm.waitForTimeout(500);
    // Saving from the dialog writes the shared layer for an admin, so both layers are put back.
    await api(llm, 'LLMAssistantResetSettings', { scope: 'shared' });
    await api(llm, 'LLMAssistantResetSettings');
    await restoreTools(llm, toolsWereOn);
});

test('the bar shows the tokens the model reported against its window', async ({ llm }) => {
    await setScenarios([exchange('hello', 'Hi there.', 1000, 200)]);
    await exchangeWith(llm, 'hello', 'Hi there.');
    await expect(llm.locator('#llma-ctx-tokens')).toHaveText('Last context: 1,200 / 4,000 tokens');
    let fill = await llm.locator('#llma-ctx-fill').evaluate(el => (el as HTMLElement).style.width);
    expect(fill).toBe('30%');
});

test('the request asks the endpoint for token counts', async ({ llm }) => {
    await setScenarios([exchange('hello', 'Hi there.', 50, 5)]);
    await exchangeWith(llm, 'hello', 'Hi there.');
    let [request] = await requestsFor('hello');
    expect(request.stream_options).toEqual({ include_usage: true });
});

test('the reply is saved with its usage, so a reloaded chat shows the same figure', async ({ llm }) => {
    await setScenarios([exchange('hello', 'Hi there.', 1000, 200)]);
    await exchangeWith(llm, 'hello', 'Hi there.');
    let threads = (await api(llm, 'LLMAssistantGetThreads')).threads;
    let thread = (await api(llm, 'LLMAssistantGetThread', { threadId: threads[0].id })).thread;
    let reply = thread.messages.find((m: any) => m.role === 'assistant');
    expect(reply.meta.usage).toMatchObject({ promptTokens: 1000, completionTokens: 200, contextTokens: 1200, rounds: 1 });
    await llm.reload();
    await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
    await llm.locator('.llma-thread-item').first().click();
    await expect(llm.locator('#llma-ctx-tokens')).toHaveText('Last context: 1,200 / 4,000 tokens');
});

test('a model that states no window shows the count without a limit', async ({ llm }) => {
    await setScenarios([exchange('hello', 'Hi there.', 700, 50)]);
    await llm.locator('#llma-model-select').selectOption('mock-model-b');
    await exchangeWith(llm, 'hello', 'Hi there.');
    await expect(llm.locator('#llma-ctx-tokens')).toHaveText('Last context: 750 tokens');
    expect(await llm.locator('#llma-ctx-fill').evaluate(el => (el as HTMLElement).style.width)).toBe('0%');
});

test('the Context Window setting overrides what the model states', async ({ llm }) => {
    await setContext(llm, { window: 10000 });
    await setScenarios([exchange('hello', 'Hi there.', 1000, 200)]);
    await exchangeWith(llm, 'hello', 'Hi there.');
    await expect(llm.locator('#llma-ctx-tokens')).toHaveText('Last context: 1,200 / 10,000 tokens');
});

test('model working window applies with shortening off and warns when old turns are omitted', async ({ llm }) => {
    test.setTimeout(120_000);
    await setContext(llm, { auto: false });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="general"]').click();
    await llm.locator('#llma-s-max-tokens').fill('256');
    await llm.locator('#llma-settings-save').click();
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    await llm.locator('#llma-profile-model').selectOption('mock-model');
    await llm.locator('#llma-profile-contextWindow').fill('2000');
    await llm.locator('.llma-profile-save').click();
    await expect(llm.locator('.llma-toast')).toContainText('Context profile saved');
    await llm.locator('#llma-settings-close').click();
    expect((await api(llm, 'LLMAssistantGetSettings')).settings.parameters.maxTokens).toBe(256);
    await setScenarios([
        ...Array.from({length: 6}, (_, i) => exchange('context turn ' + i, 'A'.repeat(1200), 300)),
        exchange('last short', 'Finished.', 500)
    ]);
    for (let i = 0; i < 6; i++) {
        await exchangeWith(llm, 'context turn ' + i + ' ' + 'x'.repeat(350), 'AAAA');
    }
    await exchangeWith(llm, 'last short', 'Finished.');
    await expect(llm.locator('.llma-toast')).toContainText('oldest messages were left out');
    let [request] = await requestsFor('last short');
    expect(JSON.stringify(conversation(request))).not.toContain('context turn 0');
    await expect(llm.locator('#llma-ctx-tokens')).toContainText('/ 2,000 tokens');
});

test('a long existing chat is summarized in bounded chunks for a smaller model window', async ({ llm }) => {
    test.setTimeout(120_000);
    await setContext(llm, { auto: false });
    await setScenarios([
        summarizer('SUMMARY: all earlier notes remain available.', 3000),
        ...Array.from({length: 6}, (_, i) => exchange('long turn ' + i, 'reply ' + i + ' ' + 'r'.repeat(3000), i == 5 ? 3500 : 200)),
        exchange('finish bounded', 'Bounded complete.', 400)
    ]);
    for (let i = 0; i < 6; i++) {
        let detail = i === 0 ? '. Project CITRUS has a budget of 3700 euros.' : '';
        await exchangeWith(llm, 'long turn ' + i + ' ' + 'x'.repeat(3000) + detail, 'reply ' + i);
    }
    await setContext(llm, { auto: true });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="general"]').click();
    await llm.locator('#llma-s-max-tokens').fill('256');
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    await llm.locator('#llma-profile-model').selectOption('mock-model');
    await llm.locator('#llma-profile-contextWindow').fill('4096');
    await llm.locator('.llma-profile-save').click();
    await expect(llm.locator('.llma-toast')).toContainText('Context profile saved');
    await llm.locator('#llma-settings-save').click();
    await send(llm, 'finish bounded');
    await expect(lastAssistant(llm).locator('.llma-load-status-text')).toHaveText('Shortening the chat so the reply fits…');
    await expect(lastAssistant(llm)).toContainText('Bounded complete.', { timeout: 90_000 });
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let summaryCalls = (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('Conversation to summarize:') || JSON.stringify(r.messages).includes('Summary so far:'));
    expect(summaryCalls.length).toBeGreaterThan(1);
    expect(JSON.stringify(summaryCalls[0].messages)).toContain('long turn 0');
    expect(JSON.stringify(summaryCalls.at(-1).messages)).toContain('Summary so far:');
    let [chat] = await requestsFor('finish bounded');
    expect(JSON.stringify(conversation(chat))).toContain('SUMMARY: all earlier notes remain available.');
    expect(JSON.stringify(conversation(chat))).toContain('Project CITRUS has a budget of 3700 euros.');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
    let threads = (await api(llm, 'LLMAssistantGetThreads')).threads;
    let thread = (await api(llm, 'LLMAssistantGetThread', { threadId: threads[0].id })).thread;
    let record = thread.compactions.at(-1);
    expect(record.summary).toContain('Project CITRUS has a budget of 3700 euros.');
    let index = thread.messages.findIndex((m: any) => m.id === record.upToMessageId);
    expect(index + 1).toBe(record.messageCount);
    expect(record.messageCount).toBeGreaterThan(2);
});

test('auto-shortening recovers a long chat after a trimmed reply reports low usage', async ({ llm }) => {
    test.setTimeout(120_000);
    await setContext(llm, { auto: false, window: 100000 });
    await setScenarios([
        summarizer('SUMMARY: the earlier long conversation.'),
        ...Array.from({ length: 7 }, (_, i) => exchange('history turn ' + i, 'history reply ' + i + ' ' + 'r'.repeat(5000), 300)),
        exchange('trimmed turn', 'Trimmed reply.', 400),
        exchange('recover context', 'Recovered reply.', 400),
    ]);
    for (let i = 0; i < 7; i++) {
        await exchangeWith(llm, 'history turn ' + i + ' ' + 'x'.repeat(5000), 'history reply ' + i);
    }
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="general"]').click();
    await llm.locator('#llma-s-max-tokens').fill('256');
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    await llm.locator('#llma-profile-model').selectOption('mock-model');
    await llm.locator('#llma-profile-contextWindow').fill('8192');
    await llm.locator('.llma-profile-save').click();
    await expect(llm.locator('.llma-toast')).toContainText('Context profile saved');
    await llm.locator('#llma-settings-save').click();
    await exchangeWith(llm, 'trimmed turn', 'Trimmed reply.');
    let [trimmed] = await requestsFor('trimmed turn');
    expect(JSON.stringify(conversation(trimmed))).not.toContain('history turn 0');
    await expect(llm.locator('#llma-ctx-tokens')).toContainText('500 / 8,192');
    await setContext(llm, { auto: true });
    await exchangeWith(llm, 'recover context', 'Recovered reply.');
    let summaryCalls = (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('Conversation to summarize:') || JSON.stringify(r.messages).includes('Summary so far:'));
    expect(summaryCalls.length).toBeGreaterThan(0);
    let [chat] = await requestsFor('recover context');
    expect(JSON.stringify(conversation(chat))).toContain('SUMMARY: the earlier long conversation.');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
});

test('a deliberate message limit alone does not trigger automatic shortening', async ({ llm }) => {
    test.setTimeout(120_000);
    await setContext(llm, { auto: true, window: 8192, messages: 2 });
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="general"]').click();
    await llm.locator('#llma-s-max-tokens').fill('256');
    await llm.locator('#llma-settings-save').click();
    await setScenarios([
        summarizer('SUMMARY: unexpected shortening.'),
        ...Array.from({ length: 6 }, (_, i) => exchange('limited turn ' + i, 'limited reply ' + i + ' ' + 'r'.repeat(4000), 300)),
        exchange('limited last', 'Limited complete.', 300),
    ]);
    for (let i = 0; i < 6; i++) {
        await exchangeWith(llm, 'limited turn ' + i + ' ' + 'x'.repeat(4000), 'limited reply ' + i);
    }
    await exchangeWith(llm, 'limited last', 'Limited complete.');
    let [chat] = await requestsFor('limited last');
    expect(JSON.stringify(conversation(chat))).not.toContain('limited turn 0');
    let summaryCalls = (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('Conversation to summarize:') || JSON.stringify(r.messages).includes('Summary so far:'));
    expect(summaryCalls).toHaveLength(0);
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
});

test('a short chat with no summary plan sends a skipped completion frame', async ({ llm }) => {
    await setContext(llm, { auto: true, window: 4000 });
    await setScenarios([exchange('short first', 'First reply.', 3300), exchange('short second', 'Second reply.', 400)]);
    await exchangeWith(llm, 'short first', 'First reply.');
    let frames: any[] = [];
    llm.on('websocket', ws => {
        if (ws.url().includes('LLMAssistantSendMessageWS')) {
            ws.on('framereceived', frame => {
                try { frames.push(JSON.parse(String(frame.payload))); } catch { /* Ignore non-JSON frames. */ }
            });
        }
    });
    await exchangeWith(llm, 'short second', 'Second reply.');
    expect(frames.some(frame => frame.compacting === true)).toBe(true);
    expect(frames.some(frame => frame.compactionSkipped === true)).toBe(true);
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
});

test('a chat that nears the window is summarized before the next reply, and the model is sent the summary', async ({ llm }, testInfo) => {
    await setScenarios([
        summarizer('SUMMARY: the user greeted and counted to two.\nSecond line: the lantern glows.'),
        exchange('turn one', 'Reply one.', 1000, 100),
        exchange('turn two', 'Reply two.', 2000, 100),
        exchange('turn three', 'Reply three.', 3000, 300),
        exchange('turn four', 'Reply four.', 600, 100)
    ]);
    await exchangeWith(llm, 'turn one', 'Reply one.');
    await exchangeWith(llm, 'turn two', 'Reply two.');
    // 3,300 tokens of a 4,000 window is past the 80% mark: the next message is preceded by a summary.
    await exchangeWith(llm, 'turn three', 'Reply three.');
    expect(await requestsFor('Conversation to summarize:')).toHaveLength(0);
    await exchangeWith(llm, 'turn four', 'Reply four.');

    let summaryRequests = await requestsFor('Conversation to summarize:');
    expect(summaryRequests).toHaveLength(1);
    // The summarizer is not given the chat's own system prompt or tools, and sees the start of the chat.
    expect(summaryRequests[0].tools).toBeUndefined();
    expect(JSON.stringify(summaryRequests[0].messages)).toContain('turn one');

    let [chat] = await requestsFor('turn four');
    let sent = conversation(chat);
    expect(sent[0].role).toBe('user');
    expect(sent[0].content).toContain(HEADING);
    expect(sent[0].content).toContain('SUMMARY: the user greeted and counted to two.');
    // What the summary replaced is not sent again; what is newer is.
    expect(JSON.stringify(sent)).not.toContain('turn one');
    expect(JSON.stringify(sent)).toContain('turn three');
    expect(sent.at(-1).content).toBe('turn four');

    let marker = llm.locator('.llma-compaction-marker');
    await expect(marker).toHaveCount(1);
    await expect(marker.locator('summary')).toContainText('Earlier messages were summarized (2');
    await marker.locator('summary').click();
    await expect(marker.locator('.llma-compaction-text')).toContainText('SUMMARY: the user greeted');
    let text = marker.locator('.llma-compaction-text');
    await expect(text).toHaveCSS('white-space', 'pre-wrap');
    await expect(text).toHaveCSS('overflow-wrap', 'anywhere');
    expect(await text.textContent()).toContain('\nSecond line: the lantern glows.');
    let colors = await text.evaluate(el => {
        let probe = document.createElement('span');
        probe.style.color = 'var(--text)';
        el.appendChild(probe);
        let result = [getComputedStyle(el).color, getComputedStyle(probe).color];
        probe.remove();
        return result;
    });
    expect(colors[0]).toBe(colors[1]);
    await expect(marker.locator('summary')).toHaveCSS('color', colors[1]);
    await llm.screenshot({ path: testInfo.outputPath('expanded-summary.png') });
    // The bar now reflects the shorter chat: the last reply reported 700 tokens.
    await expect(llm.locator('#llma-ctx-tokens')).toHaveText('Last context: 700 / 4,000 tokens');
    await marker.locator('.llma-compaction-review').click();
    let record = llm.locator('#llma-context-body [data-compaction]').first();
    await expect(record).toContainText('SUMMARY: the user greeted');
    await record.locator('.llma-ctx-edit').click();
    await record.locator('.llma-ctx-summary-edit').fill('SUMMARY: corrected continuity.');
    await record.locator('.llma-ctx-save').click();
    await expect(llm.locator('#llma-context-body [data-compaction]').first()).toContainText('SUMMARY: corrected continuity.');
    await expect(llm.locator('.llma-compaction-marker .llma-compaction-text')).toContainText('SUMMARY: corrected continuity.');
});

test('the marker and the summary come back when the chat is reopened', async ({ llm }) => {
    await setScenarios([
        summarizer('SUMMARY: persisted.'),
        exchange('turn one', 'Reply one.', 1000), exchange('turn two', 'Reply two.', 2000), exchange('turn three', 'Reply three.', 3300), exchange('turn four', 'Reply four.', 500)
    ]);
    for (let [text, reply] of [['turn one', 'Reply one.'], ['turn two', 'Reply two.'], ['turn three', 'Reply three.'], ['turn four', 'Reply four.']]) {
        await exchangeWith(llm, text, reply);
    }
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
    await llm.reload();
    await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
    await llm.locator('.llma-thread-item').first().click();
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
    await expect(llm.locator('.llma-compaction-marker .llma-compaction-text')).toContainText('SUMMARY: persisted.');
});

test('Shorten Long Chats off: a chat past the mark is sent in full', async ({ llm }) => {
    await setContext(llm, { auto: false });
    await setScenarios([
        summarizer('SUMMARY: should not be written.'),
        exchange('turn one', 'Reply one.', 1000), exchange('turn two', 'Reply two.', 3900), exchange('turn three', 'Reply three.', 500)
    ]);
    await exchangeWith(llm, 'turn one', 'Reply one.');
    await exchangeWith(llm, 'turn two', 'Reply two.');
    await exchangeWith(llm, 'turn three', 'Reply three.');
    expect(await requestsFor('Conversation to summarize:')).toHaveLength(0);
    let [chat] = await requestsFor('turn three');
    expect(JSON.stringify(conversation(chat))).toContain('turn one');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
});

test('a model with no window is never summarized on its own', async ({ llm }) => {
    await setScenarios([
        summarizer('SUMMARY: should not be written.'),
        exchange('turn one', 'Reply one.', 1000), exchange('turn two', 'Reply two.', 90000), exchange('turn three', 'Reply three.', 500)
    ]);
    await llm.locator('#llma-model-select').selectOption('mock-model-b');
    await exchangeWith(llm, 'turn one', 'Reply one.');
    await exchangeWith(llm, 'turn two', 'Reply two.');
    await exchangeWith(llm, 'turn three', 'Reply three.');
    expect(await requestsFor('Conversation to summarize:')).toHaveLength(0);
});

test('a summary that fails leaves the reply to go ahead with the whole chat, and says so', async ({ llm }) => {
    await setScenarios([
        { regex: 'Conversation to summarize:', rounds: [{ error: { status: 500, message: 'summarizer is down' } }] },
        exchange('turn one', 'Reply one.', 1000), exchange('turn two', 'Reply two.', 2000), exchange('turn three', 'Reply three.', 3300), exchange('turn four', 'Reply four.', 3400)
    ]);
    for (let [text, reply] of [['turn one', 'Reply one.'], ['turn two', 'Reply two.'], ['turn three', 'Reply three.']]) {
        await exchangeWith(llm, text, reply);
    }
    await send(llm, 'turn four');
    await expect(llm.locator('.llma-toast')).toContainText('Could not summarize the chat');
    await expect(lastAssistant(llm)).toContainText('Reply four.');
    let [chat] = await requestsFor('turn four');
    expect(JSON.stringify(conversation(chat))).toContain('turn one');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
});

test('/compact summarizes the chat on request instead of sending a message', async ({ llm }) => {
    // The last reply reports a chat past the 80% mark, which is exactly what /compact is for; the next message must not summarize again.
    await setScenarios([summarizer('SUMMARY: by hand.'), exchange('one', 'A.', 100), exchange('two', 'B.', 200), exchange('three', 'C.', 3300)]);
    for (let [text, reply] of [['one', 'A.'], ['two', 'B.'], ['three', 'C.']]) {
        await exchangeWith(llm, text, reply);
    }
    let before = (await mockRequests()).length;
    await send(llm, '/compact keep the numbers');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
    await expect(llm.locator('.llma-msg-row.user')).toHaveCount(3);
    let added = (await mockRequests()).slice(before);
    expect(added).toHaveLength(1);
    expect(JSON.stringify(added[0].messages)).toContain('Also: keep the numbers');
    // The next message carries the summary.
    await exchangeWith(llm, 'four', 'Mock reply: four');
    let [chat] = await requestsFor('four');
    expect(conversation(chat)[0].content).toContain('SUMMARY: by hand.');
    // Only the /compact itself wrote a summary: the stale 3,300 reported before it did not trigger a second one.
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('You shorten a conversation'))).toHaveLength(1);
});

test('/compact on a chat too short to shorten says so and sends nothing', async ({ llm }) => {
    await setScenarios([exchange('one', 'A.', 100)]);
    await exchangeWith(llm, 'one', 'A.');
    let before = (await mockRequests()).length;
    await send(llm, '/compact');
    await expect(llm.locator('.llma-toast')).toContainText('already as short as it can be');
    expect((await mockRequests()).length).toBe(before);
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
});

test('/compact refuses to cover a message that would be clipped', async ({ llm }, testInfo) => {
    await setContext(llm, { auto: false });
    let original = 'scene ' + 'x'.repeat(6000) + ' END_SENTINEL';
    await setScenarios([exchange('END_SENTINEL', 'First reply.', 100), exchange('next turn', 'Second reply.', 100), exchange('last turn', 'Third reply.', 100)]);
    await exchangeWith(llm, original, 'First reply.');
    await exchangeWith(llm, 'next turn', 'Second reply.');
    await exchangeWith(llm, 'last turn', 'Third reply.');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let before = (await mockRequests()).length;
    await send(llm, '/compact');
    await expect(llm.locator('.llma-toast')).toContainText('too long to summarize safely');
    await llm.screenshot({ path: testInfo.outputPath('summary-refused.png') });
    expect((await mockRequests()).length).toBe(before);
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(0);
    let stored = await api(llm, 'LLMAssistantGetThread', { threadId });
    expect(stored.thread.messages.find((m: any) => m.role === 'user').content).toBe(original);
    expect(stored.activeCompaction).toBeUndefined();
});

test('a summary stops applying when a message it covers is edited, or the chat is forked before it', async ({ llm }) => {
    await setScenarios([summarizer('SUMMARY: stale soon.'), exchange('one', 'A.', 100), exchange('two', 'B.', 200), exchange('three', 'C.', 300)]);
    for (let [text, reply] of [['one', 'A.'], ['two', 'B.'], ['three', 'C.']]) {
        await exchangeWith(llm, text, reply);
    }
    await send(llm, '/compact');
    await expect(llm.locator('.llma-compaction-marker')).toHaveCount(1);
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    let get = async () => await api(llm, 'LLMAssistantGetThread', { threadId });
    let result = await get();
    expect(result.activeCompaction.summary).toBe('SUMMARY: stale soon.');
    let covered = result.thread.messages.find((m: any) => m.id === result.activeCompaction.upToMessageId);

    // Fork before it: the branch showing no longer contains the last summarized message.
    let first = result.thread.messages[0];
    await api(llm, 'LLMAssistantSetActiveLeaf', { threadId, messageId: first.id });
    expect((await get()).activeCompaction).toBeUndefined();
    await api(llm, 'LLMAssistantSetActiveLeaf', { threadId, messageId: result.thread.activeLeafId });
    expect((await get()).activeCompaction?.summary).toBe('SUMMARY: stale soon.');

    // Edit a covered message in place: what was summarized is no longer what the chat says.
    await api(llm, 'LLMAssistantEditMessage', { threadId, messageId: first.id, content: 'one, but different now' });
    expect((await get()).activeCompaction).toBeUndefined();
    expect(covered).toBeTruthy();
    await exchangeWith(llm, 'four', 'Mock reply: four');
    let [chat] = await requestsFor('four');
    expect(JSON.stringify(conversation(chat))).not.toContain(HEADING);
    expect(JSON.stringify(conversation(chat))).toContain('one, but different now');
});

test('the Context group is in settings, built from core inputs', async ({ llm }) => {
    await openDefaults(llm);
    let group = llm.locator('#input_group_content_llma_general_context');
    await expect(group).toBeVisible();
    await expect(group.locator('.auto-input')).toHaveCount(4);
    await expect(group.locator('#llma-s-auto-compact')).toBeChecked();
    await expect(group.locator('#llma-s-compact-threshold_rangeslider')).toHaveValue('0.8');
    await expect(group.locator('#llma-s-context-window')).toHaveValue('0');
    await expect(group.locator('#llma-s-context')).toBeVisible();
    await group.locator('#llma-s-auto-compact').uncheck();
    await expect(group.locator('#llma-s-compact-threshold')).toBeHidden();
    await group.locator('#llma-s-auto-compact').check();
    await expect(group.locator('#llma-s-compact-threshold')).toBeVisible();
    await llm.locator('#llma-settings-close').click();
});

test('model overrides show their source and protect unsaved changes across model and scope changes', async ({ llm }) => {
    let modelId = 'mock-model';
    let shared = { autoCompact: false, contextWindow: 3072 };
    expect((await api(llm, 'LLMAssistantSaveContextProfile', { modelId, scope: 'shared', values: shared })).success).toBe(true);
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    let model = llm.locator('#llma-profile-model');
    let scope = llm.locator('#llma-profile-scope');
    let window = llm.locator('#llma-profile-contextWindow');
    let save = llm.locator('.llma-profile-save');
    await expect(scope).toHaveValue('personal');
    await expect(window).toHaveValue('3072');
    await expect(window).toHaveAccessibleDescription(/Inherited.*Shared model/);
    await expect(llm.locator('#llma-profile-compactThreshold')).toBeHidden();
    await expect(llm.locator('#llma-profile-keepRecentMessages')).toBeHidden();
    await expect(save).toBeDisabled();
    await llm.locator('#llma-profile-autoCompact').check();
    await expect(llm.locator('#llma-profile-compactThreshold')).toBeVisible();
    await window.fill('2048');
    llm.once('dialog', dialog => dialog.dismiss());
    await model.selectOption('mock-model-b');
    await expect(model).toHaveValue(modelId);
    llm.once('dialog', dialog => dialog.dismiss());
    await scope.selectOption('shared');
    await expect(scope).toHaveValue('personal');
    await expect(window).toHaveValue('2048');
    await llm.locator('[data-inherit="contextWindow"]').click();
    await expect(window).toHaveValue('3072');
    await save.click();
    await expect(llm.locator('.llma-toast')).toContainText('Context profile saved');
    await expect(llm.locator('[data-inherit="autoCompact"]')).toBeVisible();
    let profile = await api(llm, 'LLMAssistantGetContextProfile', { modelId });
    expect(profile.personal).toEqual({ autoCompact: true });
    expect(profile.shared).toEqual(shared);
    await scope.selectOption('shared');
    await expect(llm.locator('#llma-profile-autoCompact')).not.toBeChecked();
    await expect(llm.locator('#llma-profile-autoCompact-source')).toContainText('Yours: On');
    await llm.locator('#llma-settings-close').click();
});

test('a slow profile response cannot replace a different model or its draft', async ({ llm }) => {
    let profilePath = '**/API/LLMAssistantGetContextProfile';
    let release!: () => void;
    let paused = new Promise<void>(resolve => { release = resolve; });
    await llm.route(profilePath, async route => {
        await paused;
        await route.continue();
    }, { times: 1 });
    await llm.locator('#llma-settings-btn').click();
    let pending = llm.waitForRequest(profilePath);
    await llm.locator('.llma-modal-tab[data-tab="models"]').click();
    let first = await pending;
    let model = llm.locator('#llma-profile-model');
    let field = llm.locator('#llma-profile-contextWindow');
    try {
        await model.selectOption('mock-model-b');
        await field.fill('8192');
    } finally {
        release();
    }
    await (await first.response())!.finished();
    await expect(model).toHaveValue('mock-model-b');
    await expect(field).toHaveValue('8192');
    await expect(llm.locator('.llma-profile-save')).toBeEnabled();
    llm.once('dialog', dialog => dialog.accept());
    await llm.locator('#llma-settings-close').click();
    await expect(llm.locator('#llma-model-select')).toHaveValue('mock-model');
});
