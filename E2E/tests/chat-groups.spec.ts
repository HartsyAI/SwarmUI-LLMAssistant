import { test, expect, api, reopen, enableSessionTools, resetSessionTools, setScenarios } from './fixtures';
import type { Page } from '@playwright/test';

// The sidebar is a view over a user's real chats: moving or hiding a row must not alter the conversation.
test.setTimeout(240_000);

async function createChat(page: Page, title: string, mode: 'chat' | 'code' = 'chat'): Promise<string> {
    let result = await api(page, 'LLMAssistantCreateThread', { assistantId: 'default', title, mode, rememberChat: false });
    expect(result.success, JSON.stringify(result)).toBe(true);
    return result.thread.id;
}

function row(page: Page, id: string) {
    return page.locator(`#llma-thread-list .llma-thread-item[data-id="${id}"]`);
}

function menu(page: Page, id: string) {
    return page.locator(`#llma-thread-list .llma-chat-organize[data-id="${id}"]`);
}

async function chooseGroups(page: Page) {
    await page.locator('#llma-thread-group-toggle').selectOption('groups');
    await expect(page.locator('#llma-group-new')).toBeVisible();
}

async function addGroup(page: Page, name: string) {
    await page.locator('#llma-group-new').click();
    await page.getByRole('textbox', { name: 'Group name' }).fill(name);
    await page.getByRole('button', { name: 'Save group' }).click();
    await expect(page.locator('.llma-custom-group:not([data-group-id=""])').filter({ hasText: name })).toBeVisible();
}

test('Chat and Code mode show their own conversations without changing their saved modes', async ({ llm }, testInfo) => {
    let canUse = (await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode;
    test.skip(!canUse, 'This user does not hold llm_code_mode.');
    let chat = await createChat(llm, 'Orchard conversation');
    let code = await createChat(llm, 'Atlas coding session', 'code');
    await reopen(llm);

    await expect(row(llm, chat)).toBeVisible();
    await expect(row(llm, code)).toHaveCount(0);
    await row(llm, chat).locator('.llma-thread-name').click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Orchard conversation');
    await chooseGroups(llm);
    await addGroup(llm, 'Chat shelf');
    await row(llm, chat).getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, chat).getByLabel('Move to group').selectOption({ label: 'Group: Chat shelf' });
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat shelf' }).locator(`.llma-thread-item[data-id="${chat}"]`)).toBeVisible();

    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await expect(row(llm, code)).toBeVisible();
    await expect(row(llm, chat)).toHaveCount(0);
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat shelf' })).toHaveCount(0);
    await row(llm, code).locator('.llma-thread-name').click();
    await expect(llm.locator('#llma-thread-title')).toHaveText('Atlas coding session');
    await addGroup(llm, 'Code shelf');
    await row(llm, code).getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, code).getByLabel('Move to group').selectOption({ label: 'Group: Code shelf' });
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Code shelf' }).locator(`.llma-thread-item[data-id="${code}"]`)).toBeVisible();

    // Search is also limited to the selected mode, not the other list's hidden chats.
    await llm.locator('#llma-thread-search').fill('Orchard');
    await expect(llm.locator('.llma-search-status')).toHaveText('No chats match.');
    await expect(row(llm, chat)).toHaveCount(0);
    await llm.locator('#llma-thread-search').fill('');
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(row(llm, chat)).toBeVisible();
    await expect(row(llm, code)).toHaveCount(0);
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat shelf' })).toBeVisible();
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Code shelf' })).toHaveCount(0);
    let stored = (await api(llm, 'LLMAssistantGetThreads')).threads as any[];
    expect(stored.find(t => t.id === chat)?.mode || 'chat').toBe('chat');
    expect(stored.find(t => t.id === code)?.mode).toBe('code');
    await llm.screenshot({ path: testInfo.outputPath('chat-mode-list.png') });
});

test('groups support accessible moves, dragging, ordering, rename and deletion without deleting chats', async ({ llm }, testInfo) => {
    let first = await createChat(llm, 'Orchard notes');
    let second = await createChat(llm, 'Village map');
    await reopen(llm);
    await chooseGroups(llm);
    await addGroup(llm, 'Stories');
    await addGroup(llm, 'Research');
    await addGroup(llm, 'Ungrouped');

    let stories = llm.locator('.llma-custom-group').filter({ hasText: 'Stories' });
    let research = llm.locator('.llma-custom-group').filter({ hasText: 'Research' });
    let ungrouped = llm.locator('.llma-custom-group[data-group-id=""]');
    await research.getByRole('button', { name: 'Collapse group Research' }).focus();
    await research.getByRole('button', { name: 'Move group up' }).focus();
    await research.getByRole('button', { name: 'Move group up' }).press('Enter');
    await expect.poll(async () => {
        let labels = await llm.locator('.llma-custom-group-toggle span').allTextContents();
        return labels.indexOf('Research') < labels.indexOf('Stories');
    }).toBe(true);
    await expect(research.getByRole('button', { name: 'Collapse group Research' })).toBeFocused();
    await expect(ungrouped.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();
    await expect(ungrouped.locator(`.llma-thread-item[data-id="${second}"]`)).toBeVisible();

    // A select provides the same move as drag/drop for keyboard and touch users.
    await row(llm, first).getByRole('button', { name: 'Organize chat' }).click();
    let move = menu(llm, first).getByLabel('Move to group');
    await move.focus();
    await expect(move.getByRole('option', { name: 'Ungrouped', exact: true })).toHaveCount(1);
    await expect(move.getByRole('option', { name: 'Group: Ungrouped', exact: true })).toHaveCount(1);
    await move.selectOption({ label: 'Group: Ungrouped' });
    let namedUngrouped = llm.locator('.llma-custom-group:not([data-group-id=""])').filter({ hasText: 'Ungrouped' });
    await expect(namedUngrouped.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();
    await expect(namedUngrouped.locator('.llma-custom-group-toggle')).toHaveAttribute('aria-label', /Ungrouped \(custom group\)/);
    await expect(namedUngrouped.locator('.llma-custom-group-toggle span[aria-hidden="true"]')).toHaveText('▣');
    await expect(ungrouped.locator('.llma-custom-group-toggle')).toHaveAttribute('aria-label', /Ungrouped \(no group\)/);
    await expect(ungrouped.locator('.llma-custom-group-toggle')).toContainText('(no group)');
    await expect(row(llm, first).getByRole('button', { name: 'Organize chat' })).toBeFocused();
    await row(llm, first).getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, first).getByLabel('Move to group').selectOption({ label: 'Group: Stories' });
    await expect(stories.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();

    // The same control can move a chat out of a group without dragging.
    await row(llm, first).getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, first).getByLabel('Move to group').selectOption({ label: 'Ungrouped' });
    await expect(ungrouped.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();
    await row(llm, first).getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, first).getByLabel('Move to group').selectOption({ label: 'Group: Stories' });
    await expect(stories.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();

    // Drag another chat into the group, then use the keyboard-operable reorder control.
    await row(llm, second).dragTo(stories.locator('.llma-custom-group-header'));
    await expect(stories.locator(`.llma-thread-item[data-id="${second}"]`)).toBeVisible();
    let secondRow = stories.locator(`.llma-thread-item[data-id="${second}"]`);
    await secondRow.getByRole('button', { name: 'Organize chat' }).click();
    await menu(llm, second).getByRole('button', { name: 'Move chat up' }).focus();
    await menu(llm, second).getByRole('button', { name: 'Move chat up' }).press('Enter');
    await expect(stories.locator('.llma-thread-item .llma-thread-name')).toHaveText(['Village map', 'Orchard notes']);
    await expect(row(llm, second).getByRole('button', { name: 'Organize chat' })).toBeFocused();
    await llm.screenshot({ path: testInfo.outputPath('organized-chats.png') });

    await stories.getByRole('button', { name: 'Collapse group' }).press('Enter');
    await expect(stories.locator('.llma-thread-item')).toHaveCount(0);
    await stories.getByRole('button', { name: 'Expand group' }).press('Enter');
    await expect(stories.locator('.llma-thread-item')).toHaveCount(2);

    await reopen(llm);
    await chooseGroups(llm);
    stories = llm.locator('.llma-custom-group').filter({ hasText: 'Stories' });
    await expect(stories.locator('.llma-thread-item .llma-thread-name')).toHaveText(['Village map', 'Orchard notes']);
    let labels = await llm.locator('.llma-custom-group-toggle span').allTextContents();
    expect(labels.indexOf('Research')).toBeLessThan(labels.indexOf('Stories'));

    await stories.locator('.llma-custom-group-header').hover();
    await stories.getByRole('button', { name: 'Rename group' }).click();
    await llm.getByRole('textbox', { name: 'Group name' }).fill('Tales');
    await llm.getByRole('button', { name: 'Save group' }).click();
    let renamed = llm.locator('.llma-custom-group').filter({ hasText: 'Tales' });
    await expect(renamed.locator('.llma-thread-item')).toHaveCount(2);
    await renamed.locator('.llma-custom-group-header').hover();
    await renamed.getByRole('button', { name: 'Delete group' }).click();
    await renamed.getByRole('button', { name: 'Delete group' }).last().click();
    await expect(renamed).toHaveCount(0);
    await expect(ungrouped.locator(`.llma-thread-item[data-id="${first}"]`)).toBeVisible();
    await expect(ungrouped.locator(`.llma-thread-item[data-id="${second}"]`)).toBeVisible();
    let all = (await api(llm, 'LLMAssistantGetThreads')).threads as any[];
    expect(all.map(t => t.id)).toEqual(expect.arrayContaining([first, second]));
});

test('moving and pinning a grouped chat keeps its child session attached and listed only once', async ({ llm }) => {
    await enableSessionTools(llm);
    try {
        let parent = await createChat(llm, 'Roleplay parent');
        let other = await createChat(llm, 'Other chat');
        let destinationChat = await createChat(llm, 'Destination occupant');
        await setScenarios([{ match: 'nested-session-task', rounds: [{ text: 'Nested report' }] }]);
        let started = await api(llm, 'LLMAssistantExecuteTool', {
            toolId: 'session_start', threadId: parent,
            arguments: { title: 'Nested session', prompt: 'nested-session-task', model: 'mock-model' }
        });
        expect(started.success, JSON.stringify(started)).toBe(true);
        expect(started.result.success, JSON.stringify(started.result)).toBe(true);
        let child = started.result.id as string;
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: child })).thread?.sessionStatus, { timeout: 30_000 }).toBe('done');
        await reopen(llm);
        await chooseGroups(llm);
        await addGroup(llm, 'Nested checks');
        await addGroup(llm, 'Destination group');
        await row(llm, parent).getByRole('button', { name: 'Organize chat' }).click();
        await menu(llm, parent).getByLabel('Move to group').selectOption({ label: 'Group: Nested checks' });
        await row(llm, other).getByRole('button', { name: 'Organize chat' }).click();
        await menu(llm, other).getByLabel('Move to group').selectOption({ label: 'Group: Nested checks' });

        let group = llm.locator('.llma-custom-group').filter({ hasText: 'Nested checks' });
        await expect(group.locator(`.llma-thread-item[data-id="${parent}"]`)).toHaveCount(1);
        await expect(group.locator(`.llma-thread-item[data-id="${child}"][data-depth="1"]`)).toHaveCount(1);
        await expect(row(llm, child)).not.toHaveAttribute('draggable', 'true');
        await row(llm, parent).hover();
        await row(llm, parent).getByRole('button', { name: 'Pin chat' }).click();
        await expect(row(llm, parent)).toHaveCount(1);
        await expect(group.locator(`.llma-thread-item[data-id="${child}"][data-depth="1"]`)).toHaveCount(1);

        // Pins cannot be dragged below non-pins, or vice versa, within one group.
        let roots = group.locator('.llma-thread-item[data-depth="0"] .llma-thread-name');
        await expect(roots).toHaveText(['Roleplay parent', 'Other chat']);
        await row(llm, parent).dragTo(row(llm, other));
        await expect(llm.locator('.llma-toast').last()).toContainText('Pinned chats stay at the top of their group.');
        await expect(roots).toHaveText(['Roleplay parent', 'Other chat']);
        await row(llm, other).dragTo(row(llm, parent));
        await expect(llm.locator('.llma-toast').last()).toContainText('Pinned chats stay at the top of their group.');
        await expect(roots).toHaveText(['Roleplay parent', 'Other chat']);
        await row(llm, parent).dragTo(group.locator('.llma-custom-group-header'));
        await expect(llm.locator('.llma-toast').last()).toContainText('Pinned chats stay at the top of their group.');
        await expect(roots).toHaveText(['Roleplay parent', 'Other chat']);

        // A pinned chat can still be dragged into a different group which already contains non-pins.
        await row(llm, destinationChat).getByRole('button', { name: 'Organize chat' }).click();
        await menu(llm, destinationChat).getByLabel('Move to group').selectOption({ label: 'Group: Destination group' });
        let destination = llm.locator('.llma-custom-group').filter({ hasText: 'Destination group' });
        await expect(destination.locator(`.llma-thread-item[data-id="${destinationChat}"]`)).toBeVisible();
        await row(llm, parent).dragTo(destination.locator('.llma-custom-group-header'));
        await expect(destination.locator('.llma-thread-item[data-depth="0"] .llma-thread-name')).toHaveText(['Roleplay parent', 'Destination occupant']);
        await expect(destination.locator(`.llma-thread-item[data-id="${child}"][data-depth="1"]`)).toHaveCount(1);
        await row(llm, other).dragTo(row(llm, parent));
        await expect(destination.locator('.llma-thread-item[data-depth="0"] .llma-thread-name')).toHaveText(['Roleplay parent', 'Other chat', 'Destination occupant']);
        await reopen(llm);
        await chooseGroups(llm);
        destination = llm.locator('.llma-custom-group').filter({ hasText: 'Destination group' });
        await expect(destination.locator(`.llma-thread-item[data-id="${parent}"]`)).toHaveCount(1);
        await expect(destination.locator(`.llma-thread-item[data-id="${child}"][data-depth="1"]`)).toHaveCount(1);
    }
    finally {
        await resetSessionTools(llm);
    }
});

test('switching mode clears bulk selection so a hidden chat cannot be deleted', async ({ llm }) => {
    let canUse = (await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode;
    test.skip(!canUse, 'This user does not hold llm_code_mode.');
    let chat = await createChat(llm, 'Keep this chat');
    let code = await createChat(llm, 'Delete only this code chat', 'code');
    await reopen(llm);
    await llm.locator('#llma-thread-select-toggle').click();
    await row(llm, chat).locator('.llma-thread-checkbox').check();
    await expect(llm.locator('#llma-bulk-count')).toContainText('1 selected');

    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(row(llm, chat)).toHaveCount(0);
    await expect(llm.locator('#llma-bulk-bar')).toBeHidden();
    await llm.locator('#llma-thread-select-toggle').click();
    await row(llm, code).locator('.llma-thread-checkbox').check();
    await expect(llm.locator('#llma-bulk-count')).toContainText('1 selected');
    llm.once('dialog', dialog => dialog.accept());
    await llm.locator('#llma-bulk-delete').click();
    await expect.poll(async () => ((await api(llm, 'LLMAssistantGetThreads')).threads as any[]).map(t => t.id)).not.toContain(code);
    let remaining = (await api(llm, 'LLMAssistantGetThreads')).threads as any[];
    expect(remaining.map(t => t.id)).toContain(chat);
});

test('a slow earlier save does not discard a group name being edited later', async ({ llm }) => {
    await createChat(llm, 'Draft race chat');
    await reopen(llm);
    await chooseGroups(llm);
    let release!: () => void;
    let seen!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let asked = new Promise<void>(resolve => { seen = resolve; });
    await llm.route('**/API/LLMAssistantOrganizeChats', async route => {
        seen();
        await gate;
        await route.continue();
    });
    try {
        await llm.locator('#llma-group-new').click();
        await llm.getByRole('textbox', { name: 'Group name' }).fill('First group');
        await llm.getByRole('button', { name: 'Save group' }).click();
        await asked;
        await llm.locator('#llma-group-new').click();
        await llm.getByRole('textbox', { name: 'Group name' }).fill('Draft in progress');
        let response = llm.waitForResponse('**/API/LLMAssistantOrganizeChats');
        release();
        await response;
        await expect(llm.locator('.llma-custom-group').filter({ hasText: 'First group' })).toBeVisible();
        await expect(llm.getByRole('textbox', { name: 'Group name' })).toHaveValue('Draft in progress');
        await llm.getByRole('button', { name: 'Cancel', exact: true }).click();
    }
    finally {
        release();
        await llm.unroute('**/API/LLMAssistantOrganizeChats');
    }
});

test('an unfinished group name stays in its original mode when switching views', async ({ llm }) => {
    let canUse = (await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode;
    test.skip(!canUse, 'This user does not hold llm_code_mode.');
    await createChat(llm, 'Draft group chat');
    await createChat(llm, 'Draft group code', 'code');
    await reopen(llm);
    await chooseGroups(llm);
    await llm.locator('#llma-group-new').click();
    await llm.getByRole('textbox', { name: 'Group name' }).fill('Chat draft shelf');

    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.getByRole('textbox', { name: 'Group name' })).toHaveCount(0);
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat draft shelf' })).toHaveCount(0);
    await llm.locator('#llma-group-new').click();
    await llm.getByRole('textbox', { name: 'Group name' }).fill('Code draft shelf');

    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.getByRole('textbox', { name: 'Group name' })).toHaveValue('Chat draft shelf');
    await llm.getByRole('button', { name: 'Save group' }).click();
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat draft shelf' })).toBeVisible();
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.getByRole('textbox', { name: 'Group name' })).toHaveValue('Code draft shelf');
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat draft shelf' })).toHaveCount(0);
    await llm.getByRole('button', { name: 'Save group' }).click();
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Code draft shelf' })).toBeVisible();
    await reopen(llm);
    if (!await llm.locator('#llma-mode-code').isChecked()) {
        await llm.locator('label[for="llma-mode-code"]').click();
    }
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Code draft shelf' })).toBeVisible();
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Chat draft shelf' })).toBeVisible();
    await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Code draft shelf' })).toHaveCount(0);
});

test('a saved Code chat restores after a slow workspace permission check', async ({ llm }) => {
    let canUse = (await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode;
    test.skip(!canUse, 'This user does not hold llm_code_mode.');
    let code = await createChat(llm, 'Resume this coding session', 'code');
    expect((await api(llm, 'LLMAssistantSetSessionState', { state: { activeThreadId: code } })).success).toBe(true);

    let release!: () => void;
    let seen!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let asked = new Promise<void>(resolve => { seen = resolve; });
    await llm.route('**/API/LLMAssistantGetWorkspaces', async route => {
        seen();
        await gate;
        await route.continue();
    });
    try {
        let earlyRead = llm.waitForResponse(response => {
            if (!response.url().includes('LLMAssistantGetThread')) return false;
            try { return response.request().postDataJSON().threadId === code; }
            catch { return false; }
        }, { timeout: 15_000 }).catch(() => null);
        await llm.reload({ waitUntil: 'domcontentloaded' });
        await llm.waitForSelector('#maintab_llmassistant', { state: 'attached' });
        await llm.evaluate(() => (document.getElementById('maintab_llmassistant') as HTMLElement).click());
        await asked;
        // Let an unguarded thread request finish first if it races past the held permission response.
        await Promise.race([earlyRead, new Promise(resolve => setTimeout(resolve, 2_000))]);
        release();
        await expect(llm.locator('#llma-mode-code')).toBeChecked();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Resume this coding session');
        await expect(row(llm, code)).toBeVisible();
    }
    finally {
        release();
        await llm.unroute('**/API/LLMAssistantGetWorkspaces');
    }
});

test('a failed groups load explains retry, then New group opens the editor after recovery', async ({ llm }) => {
    await createChat(llm, 'Chat survives a failed groups load');
    let available = false;
    await llm.route('**/API/LLMAssistantGetChatOrganization', async route => {
        if (!available) {
            await route.fulfill({ json: { success: false, error: 'Temporary organization failure' } });
            return;
        }
        await route.continue();
    });
    try {
        await reopen(llm);
        await expect(llm.locator('#llma-thread-list')).toContainText('Chat survives a failed groups load');
        await llm.locator('#llma-group-new').click();
        await expect(llm.locator('.llma-toast').last()).toContainText(/Temporary organization failure|Could not load groups/i);
        await expect(llm.getByRole('textbox', { name: 'Group name' })).toHaveCount(0);
        available = true;
        await llm.locator('#llma-group-new').click();
        await expect(llm.getByRole('textbox', { name: 'Group name' })).toBeVisible();
        await llm.getByRole('textbox', { name: 'Group name' }).fill('Recovered group');
        await llm.getByRole('button', { name: 'Save group' }).click();
        await expect(llm.locator('.llma-custom-group').filter({ hasText: 'Recovered group' })).toBeVisible();
    }
    finally {
        await llm.unroute('**/API/LLMAssistantGetChatOrganization');
    }
});

test('legacy sidebar metadata without a mode remains searchable in Chat mode', async ({ llm }) => {
    let canUse = (await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode;
    test.skip(!canUse, 'This user does not hold llm_code_mode.');
    let missing = await createChat(llm, 'Legacy missing mode');
    let explicitNull = await createChat(llm, 'Legacy null mode');
    let empty = await createChat(llm, 'Legacy empty mode');
    let code = await createChat(llm, 'Legacy code item', 'code');
    // Public create/import always write a mode. Simulate only the old index response; the actual
    // persisted rows remain Chat so the real search endpoint has matching conversations.
    await llm.route('**/API/LLMAssistantGetThreads', async route => {
        let response = await route.fetch();
        let body = await response.json();
        for (let thread of body.threads || []) {
            if (thread.id === missing) delete thread.mode;
            if (thread.id === explicitNull) thread.mode = null;
            if (thread.id === empty) thread.mode = '';
        }
        await route.fulfill({ response, json: body });
    });
    try {
        await reopen(llm);
        for (let id of [missing, explicitNull, empty]) await expect(row(llm, id)).toBeVisible();
        await expect(row(llm, code)).toHaveCount(0);
        await llm.locator('#llma-thread-search').fill('Legacy');
        await expect(llm.locator('.llma-search-status')).toContainText('3 chats');
        for (let id of [missing, explicitNull, empty]) await expect(row(llm, id)).toBeVisible();
        await expect(row(llm, code)).toHaveCount(0);

        await llm.locator('label[for="llma-mode-code"]').click();
        await expect(llm.locator('.llma-search-status')).toContainText('1 chat');
        await expect(row(llm, code)).toBeVisible();
        for (let id of [missing, explicitNull, empty]) await expect(row(llm, id)).toHaveCount(0);
    }
    finally {
        await llm.unroute('**/API/LLMAssistantGetThreads');
    }
});
