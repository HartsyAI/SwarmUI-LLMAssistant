import { test, expect, send, lastAssistant, setScenarios, mockRequests, api } from './fixtures';
import type { Page } from '@playwright/test';

// The last tier of context control. When a chat would not fit the model's window and no summary could be made, the oldest messages are left out of
// that one reply (the chat keeps them), and the model and the user are told. Each message here is long, so the chat outgrows the mock's 4,000-token window.

const NOTICE = 'were left out of this request';

/** A long message, marked with its number so the spec can tell which ones the model was sent. */
const long = (n: number) => `message ${n}. ` + 'lorem ipsum dolor sit amet '.repeat(160);

test.afterEach(async ({ llm }) => {
    await llm.locator('#llma-model-select').selectOption('mock-model');
    await llm.waitForTimeout(500);
    await api(llm, 'LLMAssistantResetSettings', { scope: 'shared' });
    await api(llm, 'LLMAssistantResetSettings');
});

/** Sets the Context Window through the settings dialog. The afterEach above restores the defaults. */
async function setWindow(page: Page, window: number) {
    await page.locator('#llma-settings-btn').click();
    await expect(page.locator('#llma-settings-overlay')).toBeVisible();
    await page.locator('.llma-modal-tab[data-tab="models"]').click();
    await page.locator('#llma-context-defaults > summary').click();
    await page.locator('#llma-s-context-window').fill(String(window));
    await page.locator('#llma-settings-save').click();
    await expect(page.locator('#llma-settings-overlay')).toBeHidden();
}

test('a summary that fails on a long chat leaves the oldest messages out of the reply, and says so', async ({ llm }) => {
    // The mock's own tools take most of its 4,000 tokens, so this chat gets a window that leaves room for the history to be trimmed.
    await setWindow(llm, 6000);
    await setScenarios([
        { regex: 'Conversation to summarize:', rounds: [{ error: { status: 500, message: 'summarizer is down' } }] },
    ]);
    let turn = 0;
    let trimmed = false;
    // Send long messages until the chat no longer fits and the notice is shown (the mock window is small, so a few turns are enough).
    while (!trimmed && turn < 10) {
        turn++;
        await send(llm, long(turn));
        await expect(llm.locator('#llma-send-btn')).toBeVisible();
        await expect(lastAssistant(llm)).not.toHaveText('');
        trimmed = (await llm.locator('.llma-toast', { hasText: 'left out' }).count()) > 0;
    }
    expect(trimmed).toBe(true);

    // The request for that reply: the notice is in it, the newest message is last, and the oldest is not sent.
    let requests = (await mockRequests()).filter(r => String(r.messages?.at(-1)?.content ?? '').includes(`message ${turn}.`));
    let sent = JSON.stringify(requests.at(-1).messages.filter((m: any) => m.role !== 'system'));
    expect(sent).toContain(NOTICE);
    expect(sent).not.toContain('message 1.');
    expect(requests.at(-1).messages.at(-1).content).toContain(`message ${turn}.`);

    // The chat itself keeps every message: nothing was dropped from storage, only from that request.
    expect(await llm.locator('.llma-msg-row.user').count()).toBe(turn);
});
