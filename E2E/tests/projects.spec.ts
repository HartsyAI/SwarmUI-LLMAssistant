import { test, expect, api, reopen, send, lastAssistant, setScenarios, mockRequests, turn, setMode, enableCodeToolsGlobally, resetCodeTools, enableSessionTools, resetSessionTools } from './fixtures';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test.setTimeout(180_000);

async function makeWorkspace(page: Page, name: string) {
    let result = await api(page, 'LLMAssistantCreateWorkspace', { name });
    expect(result.success, JSON.stringify(result)).toBe(true);
    return result.id as string;
}

async function makeCodeChat(page: Page, title: string, workspace: string) {
    let result = await api(page, 'LLMAssistantCreateThread', { assistantId: 'default', title, mode: 'code', workspaceId: workspace, rememberChat: false });
    expect(result.success, JSON.stringify(result)).toBe(true);
    let id = result.thread.id as string;
    if (!result.thread.scopeToken) {
        let current = (await api(page, 'LLMAssistantGetThread', { threadId: id })).thread;
        let bound = await api(page, 'LLMAssistantBindLegacyWorkspace', { threadId: id, expectedWorkspace: workspace, expectedCandidateScope: current.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
    }
    return id;
}

function project(page: Page, workspace: string) {
    return page.locator(`.llma-project-section[data-workspace-id="${workspace}"]`);
}

function chat(page: Page, id: string) {
    return page.locator(`.llma-thread-item[data-id="${id}"]`);
}

async function showProjects(page: Page) {
    if (!await page.locator('#llma-mode-code').isChecked()) {
        await page.locator('label[for="llma-mode-code"]').click();
    }
    await expect(page.locator('#llma-mode-code')).toBeChecked();
    await page.locator('#llma-thread-group-toggle').selectOption('projects');
}

test.beforeEach(async ({ llm }) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canUseCode, 'This user does not hold llm_code_mode.');
});

test.afterEach(async ({ llm }) => {
    await resetCodeTools(llm);
});

test('fresh Code mode defaults to Projects and keeps its grouping preference separate from Chat', async ({ llm }) => {
    await expect(llm.locator('#llma-mode-chat')).toBeChecked();
    await llm.locator('#llma-thread-group-toggle').selectOption('groups');
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.locator('#llma-thread-group-toggle')).toHaveValue('projects');
    await llm.locator('#llma-thread-group-toggle').selectOption('date');
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.locator('#llma-thread-group-toggle')).toHaveValue('groups');
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.locator('#llma-thread-group-toggle')).toHaveValue('date');
    await reopen(llm);
    if (!await llm.locator('#llma-mode-chat').isChecked()) await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.locator('#llma-thread-group-toggle')).toHaveValue('groups');
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.locator('#llma-thread-group-toggle')).toHaveValue('date');
});

test('thread creation validates the requested project workspace before creating anything', async ({ llm }) => {
    let workspace = await makeWorkspace(llm, `api-${Date.now().toString(36)}`);
    for (let invalid of [
        { mode: 'code', workspaceId: 'user:does-not-exist' },
        { mode: 'code', workspaceId: '   ' },
        { mode: 'chat', workspaceId: workspace },
    ]) {
        let result = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Rejected', ...invalid });
        expect(result.success, JSON.stringify(result)).toBe(false);
        expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(0);
    }
    let created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Project', mode: 'code', workspaceId: workspace });
    expect(created.success, JSON.stringify(created)).toBe(true);
    expect(created.thread.workspace).toBe(workspace);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: created.thread.id })).thread.workspace).toBe(workspace);
    expect((await api(llm, 'LLMAssistantGetThreads')).threads.find((thread: any) => thread.id == created.thread.id).workspace).toBe(workspace);
    let legacy = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Legacy', mode: 'code' });
    expect(legacy.success).toBe(true);
    expect(legacy.thread.workspace || 'user:default').toBe('user:default');
});

test('a code tool cannot fall back to the default project for a nonexistent chat', async ({ llm }) => {
    await enableCodeToolsGlobally(llm);
    let missing = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_glob', threadId: 'missing-project-chat', arguments: { pattern: '*' } });
    expect((missing.result ?? missing).success, JSON.stringify(missing)).toBe(false);
    expect((missing.result ?? missing).error).toMatch(/chat|thread|not found|available/i);
    let threadless = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'code_glob', arguments: { pattern: '*' } });
    expect(threadless.result?.success, JSON.stringify(threadless)).toBe(false);
    expect(threadless.result?.error).toMatch(/confirmed workspace/i);
});

test('projects contain their own chats, show empty workspaces and start a chat in the chosen workspace', async ({ llm }, testInfo) => {
    let suffix = Date.now().toString(36);
    let first = await makeWorkspace(llm, `alpha-${suffix}`);
    let second = await makeWorkspace(llm, `beta-${suffix}`);
    let empty = await makeWorkspace(llm, `empty-${suffix}`);
    let one = await makeCodeChat(llm, 'Alpha existing chat', first);
    let two = await makeCodeChat(llm, 'Beta existing chat', second);
    await enableCodeToolsGlobally(llm);
    await reopen(llm);
    await showProjects(llm);
    await expect(project(llm, first)).toBeVisible();
    await expect(project(llm, second)).toBeVisible();
    await expect(project(llm, empty)).toBeVisible();
    await expect(project(llm, first).locator(`.llma-thread-item[data-id="${one}"]`)).toHaveCount(1);
    await expect(project(llm, second).locator(`.llma-thread-item[data-id="${two}"]`)).toHaveCount(1);
    await expect(project(llm, empty).locator('.llma-thread-item')).toHaveCount(0);

    await project(llm, first).locator('.llma-project-new').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await setMode(llm, 'ask');
    await setScenarios([turn('project first turn', [{ name: 'code_write', arguments: { path: 'created-in-project.txt', content: 'project contents' } }], 'Project ready.')]);
    await send(llm, 'project first turn');
    let approval = llm.locator('.llma-tool-approval');
    await expect(approval).toContainText(`Workspace: alpha-${suffix}`);
    let created = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.id != one && t.id != two && t.mode == 'code');
    expect(created.workspace).toBe(first);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: created.id })).thread.workspace).toBe(first);
    await approval.locator('button[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('Project ready.');
    expect(JSON.stringify(await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId: created.id }))).toContain('created-in-project.txt');
    await reopen(llm);
    await showProjects(llm);
    await expect(project(llm, first).locator(`.llma-thread-item[data-id="${created.id}"]`)).toHaveCount(1);
    await expect(project(llm, second).locator(`.llma-thread-item[data-id="${two}"]`)).toHaveCount(1);
    await llm.screenshot({ path: testInfo.outputPath('projects-sidebar.png') });
});

test('failed project chat creation keeps the draft and never sends it to the default workspace', async ({ llm }) => {
    let workspace = await makeWorkspace(llm, `retry-${Date.now().toString(36)}`);
    await enableCodeToolsGlobally(llm);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, workspace).locator('.llma-project-new').click();
    await setMode(llm, 'ask');
    await setScenarios([turn('project retry', [{ name: 'code_write', arguments: { path: 'retry.txt', content: 'ok' } }], 'Retry done.')]);
    let attempts = 0;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        attempts++;
        expect(route.request().postDataJSON().workspaceId).toBe(workspace);
        if (attempts == 1) await route.fulfill({ json: { success: false, error: 'Workspace unavailable' } });
        else await route.continue();
    });
    try {
        await send(llm, 'project retry');
        await expect(llm.locator('#llma-input')).toHaveValue('project retry');
        await expect(llm.locator('.llma-tool-approval')).toHaveCount(0);
        expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(0);
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('project retry'))).toHaveLength(0);
        await llm.locator('#llma-input').press('Enter');
        let approval = llm.locator('.llma-tool-approval');
        await expect(approval).toContainText('Workspace: retry-');
        let created = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.mode == 'code');
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: created.id })).thread.workspace).toBe(workspace);
        await approval.locator('button[data-decision="allow"]').click();
        await expect(lastAssistant(llm)).toContainText('Retry done.');
    }
    finally { await llm.unroute('**/API/LLMAssistantCreateThread'); }
});

test('a project chat is persisted with its workspace before its creation response reaches the browser', async ({ llm }) => {
    let workspace = await makeWorkspace(llm, `atomic-${Date.now().toString(36)}`);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, workspace).locator('.llma-project-new').click();
    await setScenarios([turn('atomic first turn', [], 'Atomic ready.')]);
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let captured: any = null;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        expect(route.request().postDataJSON().workspaceId).toBe(workspace);
        let response = await route.fetch();
        captured = await response.json();
        await gate;
        await route.fulfill({ response });
    });
    try {
        await send(llm, 'atomic first turn');
        await expect.poll(() => captured !== null).toBe(true);
        expect(captured.success).toBe(true);
        expect(captured.thread.workspace).toBe(workspace);
        let id = captured.thread.id;
        let saved = await api(llm, 'LLMAssistantGetThread', { threadId: id });
        let index = await api(llm, 'LLMAssistantGetThreads');
        expect(saved.thread.workspace).toBe(workspace);
        expect(index.threads.find((t: any) => t.id == id).workspace).toBe(workspace);
        // The selected project cannot change while creation is in flight.
        await expect(llm.locator('#llma-workspace-select')).toBeDisabled();
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('atomic first turn'))).toHaveLength(0);
        release();
        await expect(lastAssistant(llm)).toContainText('Atomic ready.');
        await expect(llm.locator('#llma-workspace-select')).toBeEnabled();
    }
    finally { release(); await llm.unroute('**/API/LLMAssistantCreateThread'); }
});

test('workspace stays locked during post-creation setup, then can be changed normally', async ({ llm }) => {
    let first = await makeWorkspace(llm, `late-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `late-b-${Date.now().toString(36)}`);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator('.llma-project-new').click();
    await llm.locator('#llma-tools-toggle-btn').click();
    await setScenarios([turn('late setup', [], 'Setup done.')]);
    let releaseSetup!: () => void;
    let setupGate = new Promise<void>(resolve => { releaseSetup = resolve; });
    let setupReached = false, workspaceWrites = 0;
    await llm.route('**/API/LLMAssistantCreateThread', async route => {
        let response = await route.fetch();
        setupReached = true;
        await setupGate;
        await route.fulfill({ response });
    });
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        workspaceWrites++;
        await route.continue();
    });
    try {
        await send(llm, 'late setup');
        await expect.poll(() => setupReached).toBe(true);
        await expect(llm.locator('#llma-workspace-select')).toBeDisabled();
        expect(workspaceWrites).toBe(0);
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('late setup'))).toHaveLength(0);
        let created = (await api(llm, 'LLMAssistantGetThreads')).threads.find((t: any) => t.mode == 'code');
        let saved = (await api(llm, 'LLMAssistantGetThread', { threadId: created.id })).thread;
        expect(saved.workspace).toBe(first);
        expect(saved.toolsEnabled).toBe(false);
        releaseSetup();
        await expect(lastAssistant(llm)).toContainText('Setup done.');
        await expect(llm.locator('#llma-workspace-select')).toBeEnabled();
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: created.id })).thread.workspace).toBe(second);
        expect(workspaceWrites).toBe(1);
    }
    finally {
        releaseSetup();
        await llm.unroute('**/API/LLMAssistantCreateThread');
        await llm.unroute('**/API/LLMAssistantSetThreadWorkspace');
    }
});

test('project new-chat action preserves a nonempty draft', async ({ llm }) => {
    let workspace = await makeWorkspace(llm, `draft-${Date.now().toString(36)}`);
    await reopen(llm);
    await showProjects(llm);
    await llm.locator('#llma-input').fill('Keep this unfinished thought');
    await project(llm, workspace).locator('.llma-project-new').click();
    await expect(llm.locator('#llma-input')).toHaveValue('Keep this unfinished thought');
    await expect(llm.locator('.llma-toast')).toBeVisible();
    expect((await api(llm, 'LLMAssistantGetThreads')).threads).toHaveLength(0);
});

test('an unsent project draft survives mode switches and cannot be silently moved to another workspace', async ({ llm }) => {
    let first = await makeWorkspace(llm, `draft-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `draft-b-${Date.now().toString(36)}`);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator('.llma-project-new').click();
    await llm.locator('#llma-input').fill('Private draft for project A');
    await llm.locator('label[for="llma-mode-chat"]').click();
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-input')).toHaveValue('Private draft for project A');
    await llm.locator('#llma-workspace-select').selectOption(second);
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-input')).toHaveValue('Private draft for project A');
    await project(llm, second).locator('.llma-project-new').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-input')).toHaveValue('Private draft for project A');
});

test('a saved draft for one project is not restored into another project or its regular new chat', async ({ llm }) => {
    let first = await makeWorkspace(llm, `isolate-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `isolate-b-${Date.now().toString(36)}`);
    let existing = await makeCodeChat(llm, 'Existing project A chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator('.llma-project-new').click();
    await llm.locator('#llma-input').fill('Unsent project A only');
    await project(llm, first).locator(`.llma-thread-item[data-id="${existing}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await project(llm, second).locator('.llma-project-new').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await setScenarios([turn('start project B', [], 'B started.')]);
    await send(llm, 'start project B');
    await expect(lastAssistant(llm)).toContainText('B started.');
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
    await expect(llm.locator('#llma-input')).toHaveValue('');
    await project(llm, first).locator(`.llma-thread-item[data-id="${existing}"] .llma-thread-name`).click();
    await llm.locator('#llma-new-thread-btn').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-input')).toHaveValue('Unsent project A only');
});

test('an unsent attachment prevents moving the draft into another project', async ({ llm }) => {
    let first = await makeWorkspace(llm, `attach-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `attach-b-${Date.now().toString(36)}`);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator('.llma-project-new').click();
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'project-a.txt', mimeType: 'text/plain', buffer: Buffer.from('Only for project A') });
    await expect(llm.locator('#llma-document-chips')).toContainText('project-a.txt');
    await llm.locator('#llma-workspace-select').selectOption(second);
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-document-chips')).toContainText('project-a.txt');
    await project(llm, second).locator('.llma-project-new').click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-document-chips')).toContainText('project-a.txt');
});

test('an open chat cannot switch workspaces while text or an attachment is unsent', async ({ llm }) => {
    let first = await makeWorkspace(llm, `saved-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `saved-b-${Date.now().toString(36)}`);
    let id = await makeCodeChat(llm, 'Saved project chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await llm.locator('#llma-input').fill('Do not move this text');
    await llm.locator('#llma-workspace-select').selectOption(second);
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-input')).toHaveValue('Do not move this text');
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(first);
    await llm.locator('#llma-input').fill('');
    await llm.locator('#llma-attach-file').setInputFiles({ name: 'saved-a.txt', mimeType: 'text/plain', buffer: Buffer.from('Only for A') });
    await expect(llm.locator('#llma-document-chips')).toContainText('saved-a.txt');
    await llm.locator('#llma-workspace-select').selectOption(second);
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
    await expect(llm.locator('#llma-document-chips')).toContainText('saved-a.txt');
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(first);
    await llm.getByRole('button', { name: 'Remove saved-a.txt' }).click();
    await llm.locator('#llma-workspace-select').selectOption(second);
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(second);
    await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
});

test('a workspace change locks the current composer until the server confirms it', async ({ llm }) => {
    let first = await makeWorkspace(llm, `hold-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `hold-b-${Date.now().toString(36)}`);
    let id = await makeCodeChat(llm, 'Changing workspace', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let held = false;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        held = true;
        await gate;
        await route.fulfill({ response });
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => held).toBe(true);
        await expect(llm.locator('#llma-input')).not.toBeEditable();
        await expect(llm.locator('#llma-attach-file')).toBeDisabled();
        await expect(llm.locator('#llma-send-btn')).toBeDisabled();
        await expect(llm.locator('#llma-tools-btn')).toBeDisabled();
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('held workspace'))).toHaveLength(0);
        release();
        await expect(llm.locator('#llma-workspace-select')).toBeEnabled();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
        await expect(llm.locator('#llma-input')).toBeEditable();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(second);
    }
    finally { release(); await llm.unroute('**/API/LLMAssistantSetThreadWorkspace'); }
});

test('a delayed workspace change cannot disturb another chat while it is generating', async ({ llm }) => {
    let first = await makeWorkspace(llm, `nav-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `nav-b-${Date.now().toString(36)}`);
    let changing = await makeCodeChat(llm, 'Changing project chat', first);
    let other = await makeCodeChat(llm, 'Other project chat', first);
    await setScenarios([{ match: 'other project turn', rounds: [{ text: 'Other project answered.', delayMs: 6000 }] }]);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${changing}"] .llma-thread-name`).click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let held = false;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        held = true;
        await gate;
        await route.fulfill({ response });
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => held).toBe(true);
        await expect(llm.locator('#llma-input')).not.toBeEditable();
        await project(llm, first).locator(`.llma-thread-item[data-id="${other}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-input')).toBeEditable();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
        await send(llm, 'other project turn');
        await expect(llm.locator('#llma-stop-btn')).toBeVisible();
        await llm.locator('#llma-input').fill('Draft belonging to the other chat');
        release();
        await expect(llm.locator('#llma-input')).toHaveValue('Draft belonging to the other chat');
        await expect(llm.locator('#llma-stop-btn')).toBeVisible();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
        await expect(lastAssistant(llm)).toContainText('Other project answered.');
        await expect(llm.locator('#llma-input')).toHaveValue('Draft belonging to the other chat');
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: other })).thread.workspace).toBe(first);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: changing })).thread.workspace).toBe(second);
    }
    finally { release(); await llm.unroute('**/API/LLMAssistantSetThreadWorkspace'); }
});

test('returning to a chat waits for its pending workspace change to fail safely', async ({ llm }) => {
    let first = await makeWorkspace(llm, `return-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `return-b-${Date.now().toString(36)}`);
    let changing = await makeCodeChat(llm, 'Returning project chat', first);
    let other = await makeCodeChat(llm, 'Temporary other chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${changing}"] .llma-thread-name`).click();
    let release!: () => void;
    let gate = new Promise<void>(resolve => { release = resolve; });
    let held = false;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        held = true;
        await gate;
        await route.fulfill({ json: { success: false, error: 'Workspace change refused' } });
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => held).toBe(true);
        await expect(llm.locator('#llma-input')).not.toBeEditable();
        await project(llm, first).locator(`.llma-thread-item[data-id="${other}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-input')).toBeEditable();
        await project(llm, first).locator(`.llma-thread-item[data-id="${changing}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Temporary other chat');
        release();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Returning project chat');
        await expect(llm.locator('#llma-input')).toBeEditable();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(first);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: changing })).thread.workspace).toBe(first);
    }
    finally { release(); await llm.unroute('**/API/LLMAssistantSetThreadWorkspace'); }
});

test('an older thread response cannot restore the previous workspace after a concurrent workspace change', async ({ llm }) => {
    let first = await makeWorkspace(llm, `stale-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `stale-b-${Date.now().toString(36)}`);
    let changing = await makeCodeChat(llm, 'Stale workspace chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${changing}"] .llma-thread-name`).click();
    let releaseRead!: () => void;
    let readGate = new Promise<void>(resolve => { releaseRead = resolve; });
    let stale: any = null;
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (route.request().postDataJSON().threadId == changing && stale === null) {
            let response = await route.fetch();
            stale = await response.json();
            await readGate;
            await route.fulfill({ response });
        }
        else await route.continue();
    });
    try {
        // Exercise the existing thread-open path while the current chat is selected; the ordinary
        // active row is intentionally a no-op, so invoke the same path used by search/navigation.
        await llm.evaluate((id: string) => { (0, eval)('llmaSwitchThread')(id); }, changing);
        await expect.poll(() => stale !== null).toBe(true);
        expect(stale.thread.workspace).toBe(first);
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: changing })).thread.workspace).toBe(second);
        releaseRead();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Stale workspace chat');
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
        await expect(llm.locator('#llma-input')).toBeEditable();
    }
    finally {
        releaseRead();
        await llm.unroute('**/API/LLMAssistantGetThread');
    }
});

test('a committed workspace change with a lost response is reconciled before the next message', async ({ llm }) => {
    let first = await makeWorkspace(llm, `lost-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `lost-b-${Date.now().toString(36)}`);
    let id = await makeCodeChat(llm, 'Lost response chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await setScenarios([turn('after lost response', [], 'Correct project after reconciliation.')]);
    let committed = false;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        let result = await response.json();
        expect(result.success).toBe(true);
        committed = true;
        await route.abort('failed');
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => committed).toBe(true);
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
        await expect(llm.locator('#llma-input')).toBeEditable();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(second);
        await send(llm, 'after lost response');
        await expect(lastAssistant(llm)).toContainText('Correct project after reconciliation.');
    }
    finally { await llm.unroute('**/API/LLMAssistantSetThreadWorkspace'); }
});

test('a workspace response missing its saved workspace is reconciled rather than treated as default', async ({ llm }) => {
    let first = await makeWorkspace(llm, `malformed-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `malformed-b-${Date.now().toString(36)}`);
    let id = await makeCodeChat(llm, 'Malformed workspace response', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    let committed = false, reads = 0;
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        expect((await response.json()).success).toBe(true);
        committed = true;
        await route.fulfill({ json: { success: true } });
    });
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (committed && route.request().postDataJSON().threadId == id) reads++;
        await route.continue();
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => reads).toBeGreaterThan(0);
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
        await expect(llm.locator('#llma-input')).toBeEditable();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(second);
    }
    finally {
        await llm.unroute('**/API/LLMAssistantSetThreadWorkspace');
        await llm.unroute('**/API/LLMAssistantGetThread');
    }
});

test('a lost workspace response plus failed reconciliation blocks sending until the chat is reopened', async ({ llm }) => {
    let first = await makeWorkspace(llm, `unknown-a-${Date.now().toString(36)}`);
    let second = await makeWorkspace(llm, `unknown-b-${Date.now().toString(36)}`);
    let id = await makeCodeChat(llm, 'Unconfirmed workspace chat', first);
    await reopen(llm);
    await showProjects(llm);
    await project(llm, first).locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
    await setScenarios([turn('before unknown one', [], 'First answer.'), turn('before unknown two', [], 'Second answer.')]);
    await send(llm, 'before unknown one');
    await expect(lastAssistant(llm)).toContainText('First answer.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    await send(llm, 'before unknown two');
    await expect(lastAssistant(llm)).toContainText('Second answer.');
    await expect(llm.locator('#llma-send-btn')).toBeVisible();
    let committed = false, failedReads = 0, branchWrites = 0;
    await llm.route('**/API/LLMAssistantSetActiveLeaf', async route => { branchWrites++; await route.continue(); });
    await llm.route('**/API/LLMAssistantSetThreadWorkspace', async route => {
        let response = await route.fetch();
        expect((await response.json()).success).toBe(true);
        committed = true;
        await route.abort('failed');
    });
    await llm.route('**/API/LLMAssistantGetThread', async route => {
        if (committed && route.request().postDataJSON().threadId == id) {
            failedReads++;
            await route.fulfill({ json: { success: false, error: 'Thread temporarily unavailable' } });
        }
        else await route.continue();
    });
    try {
        await llm.locator('#llma-workspace-select').selectOption(second);
        await expect.poll(() => failedReads).toBeGreaterThan(0);
        await expect(llm.locator('#llma-input')).not.toBeEditable();
        await expect(llm.locator('#llma-send-btn')).toBeDisabled();
        await expect(llm.locator('#llma-workspace-select')).toBeDisabled();
        let firstReply = llm.locator('.llma-msg-row.assistant').first();
        await firstReply.hover();
        await firstReply.getByRole('button', { name: 'Branch from here' }).click();
        expect(branchWrites).toBe(0);
        await expect(llm.locator('.llma-toast')).toContainText('Reopen this chat');
        expect((await mockRequests()).filter(r => JSON.stringify(r.messages).includes('unconfirmed project turn'))).toHaveLength(0);
        await llm.unroute('**/API/LLMAssistantGetThread');
        await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(second);
        await expect(llm.locator('#llma-input')).toBeEditable();
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.workspace).toBe(second);
    }
    finally {
        await llm.unroute('**/API/LLMAssistantSetThreadWorkspace');
        await llm.unroute('**/API/LLMAssistantGetThread');
        await llm.unroute('**/API/LLMAssistantSetActiveLeaf');
    }
});

test('a revoked project root stays visible as unavailable and cannot silently fall back', async ({ llm }) => {
    test.skip(!(await api(llm, 'LLMAssistantGetWorkspaces')).canManageRoots, 'This user cannot manage shared workspace roots.');
    let dir = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-project-root-'));
    let id = `project-test-${Date.now().toString(36)}`;
    let workspace = `root:${id}`;
    try {
        let saved = await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: dir, label: 'Temporary shared checkout' });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
        let threadId = await makeCodeChat(llm, 'Revoked project chat', workspace);
        expect((await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id })).success).toBe(true);
        await reopen(llm);
        await showProjects(llm);
        let missing = project(llm, workspace);
        await expect(missing).toContainText('Unavailable workspace');
        await expect(missing.locator('.llma-project-new')).toHaveCount(0);
        await expect(missing.locator(`.llma-thread-item[data-id="${threadId}"]`)).toHaveCount(1);
        await missing.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(workspace);
        expect((await api(llm, 'LLMAssistantListWorkspaceFiles', { threadId })).success).toBe(false);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId })).thread.workspace).toBe(workspace);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        if (fs.existsSync(dir)) fs.rmdirSync(dir);
    }
});

test('a code session stays nested under its parent project and inherits its workspace', async ({ llm }) => {
    let workspace = await makeWorkspace(llm, `sessions-${Date.now().toString(36)}`);
    let parent = await makeCodeChat(llm, 'Project parent', workspace);
    await enableSessionTools(llm);
    try {
        await setScenarios([{ match: 'project child', rounds: [{ text: 'Child finished.' }] }]);
        let result = await api(llm, 'LLMAssistantExecuteTool', { toolId: 'session_start', threadId: parent, expectedWorkspace: workspace, arguments: { title: 'Project child', prompt: 'project child', model: 'mock-model' } });
        expect(result.success, JSON.stringify(result)).toBe(true);
        expect(result.result.success, JSON.stringify(result)).toBe(true);
        let child = result.result.id;
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: child })).thread.sessionStatus, { timeout: 30_000 }).toBe('done');
        let saved = (await api(llm, 'LLMAssistantGetThread', { threadId: child })).thread;
        expect(saved.parentThreadId).toBe(parent);
        expect(saved.workspace).toBe(workspace);
        await reopen(llm);
        await showProjects(llm);
        await expect(project(llm, workspace).locator(`.llma-thread-item[data-id="${parent}"]`)).toHaveCount(1);
        await expect(project(llm, workspace).locator(`.llma-thread-item[data-id="${child}"][data-depth="1"]`)).toHaveCount(1);
        await expect(chat(llm, child)).toHaveCount(1);
    }
    finally { await resetSessionTools(llm); }
});
