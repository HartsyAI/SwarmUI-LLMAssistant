import { test, reopen, confirmChatWorkspace, expect, send, lastAssistant, setScenarios, mockRequests, api, switchOffBuiltInTools, restoreTools, enableCodeTools, resetCodeTools, turn, toolResults } from './fixtures';
import type { Page } from '@playwright/test';

// The working memory a chat keeps through compactions, and recall_history. The mock answers the summarizer by its prompt: its first answer leaves out the open
// task, so the checker asks once more (its retry text is the only place "The summary left out" appears), and the second answer names it and carries a
// working-memory update. The chat's window is raised so that only the compactions this spec asks for (through the API) happen.

const SUMMARY_HEADING = '[Summary of the earlier conversation, which was shortened to save space]';
const GOAL = 'Ship the calibration fix';
const TASK = 'Write calibration tests';
const SECRET = 'PINEAPPLE-42';

/** The summarizer's first answer, which does not name the open task. */
const MISSING_TASK = `Goal\n- ${GOAL}\nOpen\n- none\n\nWORKING_MEMORY: {}`;
/** The summarizer's answer to the retry, which names the task and adds a decision to the working memory. */
const NAMING_TASK = `Goal\n- ${GOAL}\nOpen\n- ${TASK}\n\nWORKING_MEMORY: {"decisions":["keep the mock window at 16000"]}`;

// Built-in tools off for the window, as the other specs that script their own usage against the mock's window do. recall_history is a
// built-in definition too, so it is switched back on for these specs.
let toolsWereOn: any[] = [];

test.beforeEach(async ({ llm }) => {
    toolsWereOn = await switchOffBuiltInTools(llm);
    await setToolEnabled(llm, 'recall_history', true);
});

test.afterEach(async ({ llm }) => {
    await llm.locator('#llma-model-select').selectOption('mock-model');
    await llm.waitForTimeout(500);
    await api(llm, 'LLMAssistantResetSettings', { scope: 'shared' });
    await api(llm, 'LLMAssistantResetSettings');
    await resetCodeTools(llm);
    await restoreTools(llm, toolsWereOn);
});

/** Turns a built-in tool on or off for everyone. */
async function setToolEnabled(page: Page, id: string, enabled: boolean) {
    const tools = (await api(page, 'LLMAssistantGetTools')).tools as any[];
    const tool = tools.find(t => t.id === id);
    expect(tool, `${id} is listed`).toBeTruthy();
    const saved = await api(page, 'LLMAssistantSaveTool', { tool: { ...tool, enabled }, scope: 'shared' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
}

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

/** Sends one message and waits for its reply to finish. */
async function exchangeWith(page: Page, text: string, replyContains: string) {
    await send(page, text);
    await expect(lastAssistant(page)).toContainText(replyContains);
    await expect(page.locator('#llma-send-btn')).toBeVisible();
}

/** The id of the newest chat, which the first message of a test creates. */
async function chatId(page: Page): Promise<string> {
    const listed = await api(page, 'LLMAssistantGetThreads');
    expect(listed.success).toBe(true);
    return listed.threads[0].id;
}

/** Asks for a compaction of the chat now (the same call as /compact). Returns the API's answer. */
async function compactNow(page: Page, threadId: string) {
    const result = await api(page, 'LLMAssistantCompactThread', { threadId, model: 'mock-model' });
    expect(result.success, JSON.stringify(result)).toBe(true);
    expect(result.compacted, 'the chat had something to shorten').toBe(true);
    return result;
}

/** The mock's requests that were summaries (their last user message is the summarizer's prompt). */
async function summarizerRequests(): Promise<any[]> {
    return (await mockRequests()).filter(r => {
        const lastUser = [...(r.messages ?? [])].reverse().find((m: any) => m.role === 'user');
        return /Conversation to summarize:|Summary so far:/.test(String(lastUser?.content ?? ''));
    });
}

/** The system prompt of the newest chat request (the one that answers the last message sent). */
async function lastSystemPrompt(): Promise<string> {
    const requests = (await mockRequests()).filter(r => (r.messages ?? []).some((m: any) => m.role === 'system'));
    const last = requests[requests.length - 1];
    return String(last.messages.find((m: any) => m.role === 'system')?.content ?? '');
}

/** The scripted answers: the summarizer (its retry first, so it is matched before the first answer), and one plain reply per numbered message. */
function scripted(extra: any[] = []) {
    return [
        { regex: 'The summary left out', rounds: [{ text: NAMING_TASK }] },
        { regex: '(?![\\s\\S]*The summary left out)(Conversation to summarize:|Summary so far:)', rounds: [{ text: MISSING_TASK }] },
        ...extra,
    ];
}

test('generated roleplay notes can be corrected at their source and reach the next prompt', async ({ llm }, testInfo) => {
    await setWindow(llm, 16000);
    await setScenarios([
        { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: 'The scene continues.\n\nWORKING_MEMORY: {"decisions":["The lantern is red.","The lantern is blue."]}' }] },
        { regex: 'scene step', rounds: [{ text: 'The scene goes on.' }] },
        { match: 'continue the scene', rounds: [{ text: 'The lantern shines.' }] },
    ]);
    for (let i = 0; i < 6; i++) await exchangeWith(llm, `scene step ${i}`, 'The scene goes on.');
    let threadId = await chatId(llm);
    await compactNow(llm, threadId);
    let before = await api(llm, 'LLMAssistantGetCompactions', { threadId });
    let record = before.compactions.find((c: any) => c.memoryActive && c.workingMemoryUpdate?.decisions?.includes('The lantern is red.'));
    expect(record).toBeTruthy();
    await llm.locator('#llma-ctx-open').click();
    await llm.locator('[data-ctx-tab="memory"]').click();
    let editor = llm.locator('.llma-generated-memory').filter({ hasText: 'Generated notes from summary' }).first();
    await editor.locator('summary').click();
    await expect(editor.locator('[data-generated-note="decisions"]')).toHaveValue('The lantern is red.\nThe lantern is blue.');
    const search = llm.getByRole('searchbox', { name: 'Find generated notes' });
    await search.fill('red.');
    await editor.locator('[data-generated-note="decisions"]').fill('The lantern is blue.');
    await expect(search).toBeDisabled();
    await llm.screenshot({ path: testInfo.outputPath('generated-memory-correction.png') });
    await editor.getByRole('button', { name: 'Save generated notes' }).click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetCompactions', { threadId })).compactions.find((c: any) => c.id === record.id).workingMemoryUpdate.decisions).toEqual(['The lantern is blue.']);
    await expect(search).toBeEnabled();
    await expect(search).toHaveValue('red.');
    await expect(llm.locator('.llma-generated-count')).toHaveText('Matching summaries: 0 / 1');
    let stale = await api(llm, 'LLMAssistantUpdateCompaction', { threadId, compactionId: record.id, workingMemoryUpdate: { decisions: ['stale'] }, expectedWorkingMemoryUpdate: record.workingMemoryUpdate });
    expect(stale.success).toBe(false);
    expect(stale.error).toContain('changed');
    await llm.locator('.llma-context-overlay .llma-modal-close').click();
    await exchangeWith(llm, 'continue the scene', 'The lantern shines.');
    let requests = await mockRequests();
    let turn = requests.findLast((r: any) => r.messages?.some((m: any) => m.role === 'user' && m.content === 'continue the scene'));
    let system = String(turn.messages.find((m: any) => m.role === 'system').content);
    expect(system).toContain('The lantern is blue.');
    expect(system).not.toContain('The lantern is red.');
});

test('roleplay corrections retire only shown generated decisions and keep the owner note', async ({ llm }, testInfo) => {
    const assistant = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    const owner = 'The inn is on the north bank.';
    const first = 'Ana holds the key.';
    const current = 'Bo holds the key.';
    // Put the handoff outside the last four facts, but well inside the correction budget.
    const facts = [first, 'There are two doors.', 'The attic is locked.', 'The sign is blue.', 'Bo owns a horse.', 'Ana paid for supper.'];
    const saveRoleplay = async (roleplay: boolean) => {
        const saved = await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...assistant, roleplay }, scope: 'personal' });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
    };
    await saveRoleplay(true);
    try {
        await setWindow(llm, 16000);
        // The scripted second summary attempts to retire a stored decision as well as the generated one.
        await setScenarios([
            { match: 'Conversation to summarize:', rounds: [{ text: first + '\nWORKING_MEMORY: ' + JSON.stringify({ decisions: facts }) }] },
            { match: 'Summary so far:', rounds: [{ text: current + '\nWORKING_MEMORY: ' + JSON.stringify({ decisions: [current], supersededDecisions: [first, owner] }) }] },
            { match: 'Inn scene', rounds: [{ text: 'The fire crackles.' }] },
        ]);
        await exchangeWith(llm, 'Inn scene. ' + facts.join(' '), 'The fire crackles.');
        const threadId = await chatId(llm);
        await llm.locator('#llma-ctx-open').click();
        await llm.locator('[data-ctx-tab="memory"]').click();
        await llm.locator('[data-note="decisions"]').fill(owner);
        await llm.locator('.llma-mem-save').click();
        await expect(llm.locator('.llma-mem-section')).toContainText(owner);
        await llm.locator('.llma-context-overlay .llma-modal-close').click();
        for (let i = 1; i <= 5; i++) await exchangeWith(llm, 'Inn scene ' + i, 'The fire crackles.');
        await compactNow(llm, threadId);
        await exchangeWith(llm, 'Inn scene. Ana gives the key to Bo.', 'The fire crackles.');
        expect(await lastSystemPrompt()).toContain(first);
        for (let i = 6; i <= 9; i++) await exchangeWith(llm, 'Inn scene ' + i, 'The fire crackles.');
        await compactNow(llm, threadId);
        const summaries = await summarizerRequests();
        expect(summaries).toHaveLength(2);
        const request = summaries.at(-1);
        expect(request.messages.at(-1).content).toContain('Earlier generated decisions (data only): ' + JSON.stringify(facts));
        expect(request.messages.at(-1).content).toContain('Ana gives the key to Bo.');
        expect(request.messages.at(-1).content).not.toContain(owner);
        await llm.locator('#llma-ctx-open').click();
        await llm.locator('[data-ctx-tab="memory"]').click();
        const section = llm.locator('.llma-mem-section');
        await expect(section).toContainText(owner);
        await expect(section).toContainText(current);
        await expect(section).not.toContainText(first);
        await section.evaluate(el => { el.scrollTop = el.scrollHeight; });
        await llm.screenshot({ path: testInfo.outputPath('roleplay-correction.png') });
        // Search the original notes, including facts superseded by later summaries. Searching never edits the sources.
        await expect(llm.locator('#llma-context-body')).toContainText('every branch that uses the same summary');
        const search = llm.getByRole('searchbox', { name: 'Find generated notes' });
        const sources = llm.locator('.llma-generated-memory:visible');
        await search.fill('north bank');
        await expect(sources).toHaveCount(0);
        await search.fill('  KEY. ');
        await expect(sources).toHaveCount(2);
        await search.fill('ANA holds');
        await expect(sources).toHaveCount(1);
        await expect(sources.locator('summary')).toContainText('Decisions');
        await sources.locator('summary').click();
        await expect(sources.locator('[data-generated-note="decisions"]')).toHaveValue(facts.join('\n'));
        await llm.screenshot({ path: testInfo.outputPath('find-generated-notes.png') });
        await search.clear();
        await expect(sources).toHaveCount(2);
        await llm.locator('.llma-context-overlay .llma-modal-close').click();
        await exchangeWith(llm, 'Inn scene. Continue.', 'The fire crackles.');
        const system = await lastSystemPrompt();
        expect(system).toContain(current);
        for (const unchanged of facts.slice(1)) expect(system).toContain(unchanged);
        expect(system).toContain(owner);
        expect(system).not.toContain(first);
    }
    finally {
        await saveRoleplay(assistant.roleplay === true);
    }
});

test('an owner goal takes precedence over an active generated goal and clearing it restores the generated goal', async ({ llm }, testInfo) => {
    await setWindow(llm, 16000);
    const decisions = ['Oldest detail', ...Array.from({ length: 18 }, (_, i) => `Detail ${i + 1}`), 'Keep the hatch closed'];
    const summary = 'The scene continues.\n\nWORKING_MEMORY: ' + JSON.stringify({ goal: 'Generated goal A', decisions });
    await setScenarios([
        { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: summary }] },
        { match: 'goal test step', rounds: [{ text: 'The scene goes on.' }] },
        { match: 'check the owner goal', rounds: [{ text: 'Continued.' }] },
    ]);
    for (let i = 0; i < 6; i++) await exchangeWith(llm, `goal test step ${i}`, 'The scene goes on.');
    let threadId = await chatId(llm);
    await compactNow(llm, threadId);
    await llm.locator('#llma-ctx-open').click();
    await llm.locator('[data-ctx-tab="memory"]').click();
    await expect(llm.locator('.llma-mem-section')).toContainText('Goal: Generated goal A');
    await expect(llm.locator('.llma-mem-section')).toContainText('Oldest detail');
    await llm.locator('[data-note="goal"]').fill('Owner goal B');
    await llm.locator('[data-note="decisions"]').fill('Owner chose Beta');
    await llm.getByRole('button', { name: 'Save memory', exact: true }).click();
    await expect(llm.locator('.llma-mem-section')).toContainText('Goal: Owner goal B');
    await expect(llm.locator('.llma-mem-section')).not.toContainText('Goal: Generated goal A');
    await expect(llm.locator('.llma-mem-section')).toContainText('Owner chose Beta');
    await expect(llm.locator('.llma-mem-section')).not.toContainText('Oldest detail');
    await expect(llm.locator('.llma-mem-section')).toContainText('Keep the hatch closed');
    await llm.locator('.llma-mem-section').scrollIntoViewIfNeeded();
    await llm.screenshot({ path: testInfo.outputPath('owner-goal-preview.png') });
    await llm.locator('.llma-context-overlay .llma-modal-close').click();
    await exchangeWith(llm, 'check the owner goal', 'Continued.');
    let requests = await mockRequests();
    let request = requests.findLast((r: any) => r.messages?.some((m: any) => m.role === 'user' && m.content === 'check the owner goal'));
    let system = String(request.messages.find((m: any) => m.role === 'system').content);
    expect(system).toContain('Goal: Owner goal B');
    expect(system).not.toContain('Goal: Generated goal A');
    expect(system).toContain('Owner chose Beta');
    expect(system).not.toContain('Oldest detail');
    for (const detail of decisions.slice(1)) expect(system).toContain(detail);
    await llm.locator('#llma-ctx-open').click();
    await llm.locator('[data-ctx-tab="memory"]').click();
    await llm.locator('[data-note="goal"]').fill('');
    await llm.locator('[data-note="decisions"]').fill('');
    await llm.getByRole('button', { name: 'Save memory', exact: true }).click();
    await expect(llm.locator('.llma-mem-section')).toContainText('Goal: Generated goal A');
    await expect(llm.locator('.llma-mem-section')).toContainText('Oldest detail');
});

test('working memory is sent with every reply and survives two compactions, with the checker asking for the open task once', async ({ llm }) => {
    confirmChatWorkspace(llm);
    await setWindow(llm, 16000);
    await enableCodeTools(llm);
    await reopen(llm);
    await setScenarios(scripted([
        turn('plan the work', [{ name: 'code_todo', arguments: { todos: [{ content: TASK, status: 'in_progress' }] } }], 'Planned.'),
        ...['one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine', 'ten', 'eleven'].map(word => ({ match: `step ${word}`, rounds: [{ text: `Did step ${word}.` }] })),
    ]));
    // The assistant's code tools require explicit approval of the test chat's workspace.
    let scope = llm.waitForEvent('dialog');
    let first = exchangeWith(llm, 'plan the work', 'Planned.');
    let dialog = await scope;
    expect(dialog.message()).toContain('Confirm the exact folders');
    await dialog.accept();
    await first;
    const threadId = await chatId(llm);

    // The working memory the user sets: a goal and a constraint, read back the way the model is told it.
    const set = await api(llm, 'LLMAssistantSetWorkingMemory', { threadId, workingMemory: { goal: GOAL, constraints: ['keep the public API'] } });
    expect(set.success, JSON.stringify(set)).toBe(true);
    const read = await api(llm, 'LLMAssistantGetWorkingMemory', { threadId });
    expect(read.section).toContain(`Goal: ${GOAL}`);
    expect(read.section).toContain(`- [in_progress] ${TASK}`);

    for (const word of ['one', 'two', 'three', 'four', 'five', 'six']) {
        await exchangeWith(llm, `step ${word}`, `Did step ${word}.`);
    }
    // First compaction: the checker finds the open task missing and asks once more, so two summarizer requests.
    await compactNow(llm, threadId);
    expect(await summarizerRequests()).toHaveLength(2);
    expect(String((await summarizerRequests())[1].messages.at(-1).content)).toContain('The summary left out');

    // After it, the chat's next reply is sent the summary, and the working memory, verbatim: the goal, the constraint, the open task,
    // and the decision the summarizer's update added.
    await exchangeWith(llm, 'step seven', 'Did step seven.');
    const system = await lastSystemPrompt();
    expect(system).toContain('# Working memory');
    expect(system).toContain(`Goal: ${GOAL}`);
    expect(system).toContain('- keep the public API');
    expect(system).toContain(`- [in_progress] ${TASK}`);
    expect(system).toContain('- keep the mock window at 16000');
    const sent = (await mockRequests()).at(-1);
    expect(JSON.stringify(sent.messages)).toContain(SUMMARY_HEADING);

    // Second compaction: the working memory is not summarized, so it is still there.
    for (const word of ['eight', 'nine', 'ten']) {
        await exchangeWith(llm, `step ${word}`, `Did step ${word}.`);
    }
    await compactNow(llm, threadId);
    await exchangeWith(llm, 'step eleven', 'Did step eleven.');
    const again = await lastSystemPrompt();
    expect(again).toContain(`Goal: ${GOAL}`);
    expect(again).toContain('- keep the mock window at 16000');
    expect(again).toContain(`- [in_progress] ${TASK}`);
    const stored = (await api(llm, 'LLMAssistantGetWorkingMemory', { threadId })).workingMemory;
    expect(stored.decisions).toEqual(['keep the mock window at 16000']);
});

test('recall_history finds a message that a summary covers, and returns it as quoted data', async ({ llm }) => {
    await setWindow(llm, 16000);
    await setScenarios([
        { regex: '(Conversation to summarize:|Summary so far:)', rounds: [{ text: `Goal\n- ${GOAL}\nDone\n- Noted a code.\nOpen\n- none` }] },
        { match: 'the secret code', rounds: [{ text: 'Noted.' }] },
        ...['one', 'two', 'three', 'four'].map(word => ({ match: `step ${word}`, rounds: [{ text: `Did step ${word}.` }] })),
        turn('what was the code again', [{ name: 'recall_history', arguments: { query: 'pineapple' } }], `The code is ${SECRET}.`),
    ]);
    await exchangeWith(llm, `the secret code is ${SECRET}`, 'Noted.');
    for (const word of ['one', 'two', 'three', 'four']) {
        await exchangeWith(llm, `step ${word}`, `Did step ${word}.`);
    }
    const threadId = await chatId(llm);
    await compactNow(llm, threadId);

    // The message with the code is covered by the summary, so the model does not see it, only the summary.
    await exchangeWith(llm, 'what was the code again', `The code is ${SECRET}.`);
    const results = await toolResults();
    expect(results).toHaveLength(1);
    expect(results[0].success).toBe(true);
    expect(results[0].matches).toHaveLength(1);
    expect(results[0].matches[0].role).toBe('user');
    expect(results[0].matches[0].excerpt).toContain(SECRET);
    expect(results[0].note).toContain('quoted text');

    // The tool is offered to the model in the request, by name.
    const sent = (await mockRequests()).at(-1);
    expect(JSON.stringify(sent.tools ?? [])).toContain('recall_history');
});

test('a message can be pinned, its text is kept in the working memory and sent with the next reply', async ({ llm }) => {
    await setScenarios([{ match: 'pin me', rounds: [{ text: 'Pinned.' }] }, { match: 'after the pin', rounds: [{ text: 'Still here.' }] }]);
    await exchangeWith(llm, 'pin me', 'Pinned.');
    const threadId = await chatId(llm);
    const thread = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
    const message = thread.messages.find((m: any) => m.role === 'user' && m.content === 'pin me');

    const pinned = await api(llm, 'LLMAssistantPinMessage', { threadId, messageId: message.id, pinned: true });
    expect(pinned.success, JSON.stringify(pinned)).toBe(true);
    expect(pinned.workingMemory.pinned[0].text).toBe('pin me');

    // A message that is not on the chat's branch is refused, not pinned.
    const refused = await api(llm, 'LLMAssistantPinMessage', { threadId, messageId: 'no-such-message', pinned: true });
    expect(refused.success).toBe(false);

    await exchangeWith(llm, 'after the pin', 'Still here.');
    const system = await lastSystemPrompt();
    expect(system).toContain('# Working memory');
    expect(system).toContain('Pinned messages:\n- [user] pin me');
});
