import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeToolsGlobally, resetCodeTools } from './fixtures';
import type { Page } from '@playwright/test';

test.setTimeout(180_000);

async function workspace(page: Page, suffix: string) {
    const reply = await api(page, 'LLMAssistantCreateWorkspace', { name: suffix });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
    return reply.id as string;
}

async function project(page: Page, name: string, members: string[]) {
    const reply = await api(page, 'LLMAssistantChangeProject', { command: {
        action: 'create', name, members: members.map((workspaceId, i) => ({ workspaceId, alias: `folder${i + 1}` }))
    } });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
    return reply.project;
}

async function projectChat(page: Page, title: string, item: any, workspaceId: string) {
    const reply = await api(page, 'LLMAssistantCreateThread', { assistantId: 'default', title, mode: 'code', projectId: item.id,
        expectedProjectRevision: item.revision, workspaceId });
    expect(reply.success, JSON.stringify(reply)).toBe(true);
    return reply.thread.id as string;
}

async function openProjectChat(page: Page, id: string) {
    await reopen(page);
    if (!await page.locator('#llma-mode-code').isChecked()) await page.locator('label[for="llma-mode-code"]').click();
    await page.locator('#llma-thread-group-toggle').selectOption('projects');
    await page.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
}

test.afterEach(async ({ llm }) => {
    const hooks = await api(llm, 'LLMAssistantGetHooks');
    for (const hook of hooks.hooks ?? []) if (hook.id.startsWith('review-')) await api(llm, 'LLMAssistantDeleteHook', { hookId: hook.id, scope: hook._scope });
    await api(llm, 'LLMAssistantDeleteTool', { toolId: 'review_alias', scope: 'personal' });
    await resetCodeTools(llm);
});

test('a changed user-owned project requires its reviewed target before refresh', async ({ llm }, testInfo) => {
    const suffix = Date.now().toString(36), a = await workspace(llm, `candidate-a-${suffix}`), b = await workspace(llm, `candidate-b-${suffix}`);
    const p = await project(llm, `Candidate ${suffix}`, [a]);
    const id = await projectChat(llm, 'Candidate chat', p, a);
    const thread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    const changed = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'update', projectId: p.id, expectedRevision: p.revision,
        name: p.name, members: [...p.members, { alias: 'folder2', workspaceId: b }] } });
    expect(changed.success, JSON.stringify(changed)).toBe(true);
    const args = { threadId: id, projectId: p.id, expectedProjectRevision: changed.project.revision, workspaceId: a,
        expectedWorkspace: a, expectedScope: thread.scopeToken };
    const unconfirmed = await api(llm, 'LLMAssistantRefreshThreadProject', args);
    expect(unconfirmed.success).toBe(false);
    expect(unconfirmed.error).toContain('Confirm');
    const wrong = await api(llm, 'LLMAssistantRefreshThreadProject', { ...args, expectedTargetScope: 'wrong' });
    expect(wrong.success).toBe(false);
    expect((await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.projectRevision).toBe(p.revision);
    await openProjectChat(llm, id);
    let confirmation = '';
    llm.once('dialog', async dialog => { confirmation = dialog.message(); await dialog.accept(); });
    await llm.locator(`.llma-project-section[data-project-key="project:${p.id}"] .llma-project-refresh`).click();
    await expect.poll(() => confirmation).toContain(b);
    await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread.projectRevision).toBe(changed.project.revision);
    await llm.screenshot({ path: testInfo.outputPath('confirmed-user-project.png') });
});

test('approval shows the rewritten arguments and actual member for an aliased Code handler', async ({ llm }) => {
    const suffix = Date.now().toString(36);
    const a = await workspace(llm, `reviewa-${suffix}`), b = await workspace(llm, `reviewb-${suffix}`);
    const p = await project(llm, `Approval ${suffix}`, [a, b]);
    const id = await projectChat(llm, 'Approval chat', p, a);
    await enableCodeToolsGlobally(llm);
    const code = (await api(llm, 'LLMAssistantGetTools')).tools.find((t: any) => t.id == 'code_write');
    const alias = await api(llm, 'LLMAssistantSaveTool', { tool: { ...code, id: 'review_alias', name: 'Review alias', isBuiltIn: false,
        handlerId: 'code_write', enabled: true }, scope: 'personal' });
    expect(alias.success, JSON.stringify(alias)).toBe(true);
    const assistant = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    const saved = await api(llm, 'LLMAssistantSaveAssistant', { assistant: { ...assistant, enabledToolIds: [...(assistant.enabledToolIds || []), 'review_alias'] }, scope: 'personal' });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    const hook = await api(llm, 'LLMAssistantSaveHook', { scope: 'personal', hook: JSON.stringify({ id: 'review-rewrite', name: 'Rewrite before approval',
        phase: 'pre', tool: 'review_alias', kind: 'rule', action: 'rewrite', set: { workspaceId: b, path: 'rewritten.txt', content: 'rewritten content' } }) });
    expect(hook.success, JSON.stringify(hook)).toBe(true);
    await openProjectChat(llm, id);
    await setMode(llm, 'ask');
    await setScenarios([turn('review aliased write', [{ name: 'review_alias', arguments: { workspaceId: a, path: 'original.txt', content: 'original content' } }], 'Alias finished.')]);
    await send(llm, 'review aliased write');
    const approval = llm.locator('.llma-tool-approval').last();
    await expect(approval).toBeVisible();
    await expect(approval).toContainText(b);
    const args = approval.locator('..').locator('.llma-tool-call-args');
    await expect(args).toContainText('rewritten.txt');
    await expect(args).toContainText('rewritten content');
    await expect(args).toContainText(b);
    await expect(args).not.toContainText('original.txt');
    await approval.locator('button[data-decision="deny"]').click();
    await expect(lastAssistant(llm)).toContainText('Alias finished.');
});

test('a refused refresh on the same primary workspace reports failure', async ({ llm }) => {
    const suffix = Date.now().toString(36), a = await workspace(llm, `refuse-${Date.now().toString(36)}`);
    const p = await project(llm, `Refresh ${suffix}`, [a]);
    const id = await projectChat(llm, 'Refresh chat', p, a);
    const updated = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'update', projectId: p.id, expectedRevision: p.revision,
        name: p.name, members: p.members } });
    expect(updated.success).toBe(true);
    await openProjectChat(llm, id);
    await llm.route('**/API/LLMAssistantRefreshThreadProject', route => route.fulfill({ json: { success: false, error: 'Test refresh refused' } }));
    try {
        llm.once('dialog', dialog => dialog.accept());
        await llm.locator(`.llma-project-section[data-project-key="project:${p.id}"] .llma-project-refresh`).click();
        await expect(llm.getByText('Could not confirm this chat’s workspace. Reopen the chat before continuing.')).toBeVisible();
        await expect(llm.locator('#llma-workspace-select')).toBeDisabled();
        const thread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
        expect(thread.projectRevision).toBe(p.revision);
        expect(thread.workspace).toBe(a);
        await expect(llm.locator(`.llma-project-section[data-project-key="project:${p.id}"] .llma-project-refresh`)).toBeVisible();
    } finally { await llm.unroute('**/API/LLMAssistantRefreshThreadProject'); }
});

test('a delayed project refresh cannot replace the project of the chat now visible', async ({ llm }) => {
    const suffix = Date.now().toString(36);
    const a = await workspace(llm, `nava-${suffix}`), b = await workspace(llm, `navb-${suffix}`), c = await workspace(llm, `navc-${suffix}`);
    const first = await project(llm, `First ${suffix}`, [a, b]), second = await project(llm, `Second ${suffix}`, [c]);
    const firstId = await projectChat(llm, 'First chat', first, a), secondId = await projectChat(llm, 'Second chat', second, c);
    await openProjectChat(llm, firstId);
    let release!: () => void, held = false;
    const gate = new Promise<void>(resolve => { release = resolve; });
    await llm.route('**/API/LLMAssistantRefreshThreadProject', async route => {
        const response = await route.fetch();
        held = true;
        await gate;
        await route.fulfill({ response });
    });
    try {
        llm.once('dialog', dialog => dialog.accept());
        await llm.locator('#llma-workspace-select').selectOption(b);
        await expect.poll(() => held).toBe(true);
        await llm.locator(`.llma-thread-item[data-id="${secondId}"] .llma-thread-name`).click();
        await expect(llm.locator('#llma-thread-title')).toHaveText('Second chat');
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(c);
        release();
        await expect.poll(async () => await llm.evaluate(() => (0, eval)('llmaCodeMode.project.id'))).toBe(second.id);
        await expect(llm.locator('#llma-workspace-select')).toHaveValue(c);
        expect((await api(llm, 'LLMAssistantGetThread', { threadId: firstId })).thread.workspace).toBe(b);
    } finally { release(); await llm.unroute('**/API/LLMAssistantRefreshThreadProject'); }
});
