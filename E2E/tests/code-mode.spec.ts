import { test, expect, send, lastAssistant, setScenarios, mockRequests, api, turn, toolResults, enableCodeToolsGlobally, reopen, setMode, resetCodeTools } from './fixtures';
import type { Page } from '@playwright/test';
import os from 'node:os';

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

test('a chat started in Code mode is saved as one and shows in the list with a badge, and the only Code control is the mode switch', async ({ llm }) => {
    await setScenarios([{ match: 'plain', rounds: [{ text: 'Plain reply.' }] }, { match: 'coding', rounds: [{ text: 'Code reply.' }] }]);
    await send(llm, 'plain');
    await expect(lastAssistant(llm)).toContainText('Plain reply.');
    await llm.locator('#llma-new-thread-btn').click();
    await goCode(llm);
    await send(llm, 'coding');
    await expect(lastAssistant(llm)).toContainText('Code reply.');

    let threads = (await api(llm, 'LLMAssistantGetThreads')).threads as any[];
    expect(threads.map(t => t.mode).sort()).toEqual(['chat', 'code']);
    let items = llm.locator('.llma-thread-item');
    await expect(items).toHaveCount(2);
    await expect(llm.locator('.llma-thread-item .llma-thread-mode-badge')).toHaveCount(1);

    // The chat list has no kind filter of its own: both kinds are listed, told apart by the badge.
    await expect(llm.locator('#llma-sidebar').getByRole('radio')).toHaveCount(0);
    await expect(llm.locator('#llma-sidebar').getByText('Code', { exact: true })).toHaveCount(0);
    // The badge is on the chat that is open, which is the coding one.
    await expect(llm.locator('.llma-thread-item.active .llma-thread-mode-badge')).toHaveText('code');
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
    await llm.locator('#llma-new-thread-btn').click();
    await expect(picker).toHaveValue('user:' + name);
    await setMode(llm, 'ask');
    await send(llm, 'write in new chat');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval).toContainText('Workspace: ' + name);
    await expect(picker).toHaveValue('user:' + name);
    await llm.screenshot({ path: testInfo.outputPath('draft-workspace-approval.png') });
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe('user:' + name);
    await approval.locator('button[data-decision=allow]').click();
    await expect(lastAssistant(llm)).toContainText('Written.');
    let listed = await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId });
    expect(JSON.stringify(listed)).toContain('draft-workspace.txt');
});

test('a failed draft workspace assignment stops the first send and retries safely', async ({ llm }) => {
    let name = 'retry-' + Date.now();
    expect((await api(llm, 'LLMAssistantCreateWorkspace', { name })).success).toBe(true);
    await reopen(llm);
    await goCode(llm);
    let picker = llm.locator('#llma-workspace-select');
    await picker.selectOption('user:' + name);
    await setScenarios([turn('retry workspace', [{ name: 'code_write', arguments: { path: 'retry.txt', content: 'ok' } }], 'Retried.')]);
    let attempts = 0;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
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

test('switching chats during creation never assigns the draft workspace to another chat', async ({ llm }) => {
    let name = 'race-' + Date.now();
    expect((await api(llm, 'LLMAssistantCreateWorkspace', { name })).success).toBe(true);
    await reopen(llm);
    await goCode(llm);
    await setScenarios([turn('existing chat', [], 'Ready.'), turn('delayed first send', [], 'Should not send.')]);
    await send(llm, 'existing chat');
    await expect(lastAssistant(llm)).toContainText('Ready.');
    let existingId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    await llm.locator('#llma-new-thread-btn').click();
    await llm.locator('#llma-workspace-select').selectOption('user:' + name);
    await llm.locator('#llma-tools-toggle-btn').click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let reached = false;
    await llm.route('**/API/LLMAssistantSetThreadToolsEnabled', async route => {
        reached = true;
        await gate;
        await route.continue();
    });
    try {
        await send(llm, 'delayed first send');
        await expect.poll(() => reached).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue('user:default');
    }
    finally {
        release();
    }
    await expect(llm.locator('.llma-toast')).toContainText('unsent message');
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: existingId })).thread.workspace || 'user:default').toBe('user:default');
    await expect(llm.locator('#llma-workspace-select')).toHaveValue('user:default');
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('delayed first send'))).toHaveLength(0);
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('delayed first send');
});

test('switching chats before creation returns leaves the selected chat in place', async ({ llm }) => {
    await goCode(llm);
    await setScenarios([turn('original chat', [], 'Ready.'), turn('abandoned draft', [], 'Should not send.')]);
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
        await send(llm, 'abandoned draft');
        await expect.poll(() => reached).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${existingId}"]`).click();
        await expect(lastAssistant(llm)).toContainText('Ready.');
    }
    finally {
        release();
    }
    await expect(llm.locator('.llma-toast')).toContainText('unsent message');
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThreads')).threads.length).toBe(2);
    await expect(lastAssistant(llm)).toContainText('Ready.');
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('abandoned draft'))).toHaveLength(0);
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('abandoned draft');
});

test('failed creation after switching chats keeps the unsent draft out of the other chat', async ({ llm }) => {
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
        await expect(lastAssistant(llm)).toContainText('Ready.');
    }
    finally {
        release();
    }
    await expect(llm.locator('.llma-toast')).toContainText('unsent message');
    await expect(llm.locator('#llma-input')).toHaveValue('');
    expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('failed draft'))).toHaveLength(0);
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-input')).toHaveValue('failed draft');
});

test('opening a chat takes the mode, workspace panel and approval of that chat, and the mode of a chat can be changed and is kept', async ({ llm }) => {
    await setScenarios([{ match: 'hello', rounds: [{ text: 'Hi.' }] }]);
    await send(llm, 'hello');
    await expect(lastAssistant(llm)).toContainText('Hi.');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('chat');

    await goCode(llm);
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('code');
    await reopen(llm);
    await llm.locator('.llma-thread-item').first().click();
    await expect(llm.locator('#llma-mode-code')).toBeChecked();
    await expect(llm.locator('#llma-workspace-select')).toBeVisible();

    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId })).thread.mode).toBe('chat');
    // The server refuses an unknown mode.
    expect((await api(llm, 'LLMAssistantSetThreadMode', { threadId, mode: 'agent' })).success).toBe(false);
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
    await tree.locator('.llma-code-entry[data-path="src"]').click();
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
