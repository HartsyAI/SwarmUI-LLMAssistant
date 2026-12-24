import { test, expect, api, reopen, send, lastAssistant, setScenarios, turn, setMode, enableCodeTools, resetCodeTools } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';

test.setTimeout(180_000);

test.afterEach(async ({ llm }) => { await resetCodeTools(llm); });

test('ordinary Chat without Code tools sends without a workspace confirmation', async ({ llm }) => {
    let dialogs = 0;
    llm.on('dialog', async dialog => { dialogs++; await dialog.dismiss(); });
    await setScenarios([turn('ordinary roleplay test', [], 'The scene continues.')]);
    await send(llm, 'ordinary roleplay test');
    await expect(lastAssistant(llm)).toContainText('The scene continues.');
    expect(dialogs).toBe(0);
});

test('Chat with enabled Code tools confirms once before running a code call', async ({ llm }) => {
    await enableCodeTools(llm);
    await reopen(llm);
    await setMode(llm, 'ask');
    await setScenarios([turn('chat code test', [{ name: 'code_write', arguments: { path: 'chat-code.txt', content: 'confirmed' } }], 'Saved.')]);
    let message = '';
    llm.once('dialog', async dialog => { message = dialog.message(); await dialog.accept(); });
    await send(llm, 'chat code test');
    await expect.poll(() => message).toContain('Confirm the exact folders');
    await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
    await llm.locator('.llma-tool-approval').last().locator('[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('Saved.');
    const chats = await api(llm, 'LLMAssistantGetThreads');
    const id = chats.threads[0].id;
    const thread = (await api(llm, 'LLMAssistantGetThread', { threadId: id })).thread;
    expect(thread.mode).toBe('chat');
    expect(thread.scopeToken).toBeTruthy();
});

test('Chat can explicitly recover old change history before a code write', async ({ llm }) => {
    await enableCodeTools(llm);
    const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Chat with old history', mode: 'chat' });
    const threadId = created.thread.id;
    const output = path.resolve(process.cwd(), '.run', 'output');
    const candidates = [output, ...fs.readdirSync(output, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => path.join(output, e.name))];
    const userOutput = candidates.find(dir => fs.existsSync(path.join(dir, 'llm_assistant', 'workspaces', 'default')));
    expect(userOutput).toBeTruthy();
    const root = path.join(userOutput!, 'llm_assistant', 'workspaces', 'default');
    const folder = path.join(userOutput!, 'llm_assistant', 'changes', threadId);
    fs.mkdirSync(folder, { recursive: true });
    fs.writeFileSync(path.join(root, 'old.txt'), 'after\n');
    const baseline = '1-' + crypto.randomBytes(16).toString('hex') + '.bin';
    fs.writeFileSync(path.join(folder, baseline), 'before\n');
    const hash = (s: string) => crypto.createHash('sha256').update(s).digest('hex').toUpperCase();
    const original = JSON.stringify({ workspace: 'user:default', total: 7, files: { 'old.txt': { path: 'old.txt', existed: true,
        baseline, baselineHash: hash('before\n'), lastHash: hash('after\n') } } });
    fs.writeFileSync(path.join(folder, 'journal.json'), original);
    await reopen(llm);
    await llm.locator(`.llma-thread-item[data-id="${threadId}"] .llma-thread-name`).click();
    await setMode(llm, 'ask');
    await setScenarios([turn('recover chat then write', [{ name: 'code_write', arguments: { path: 'new.txt', content: 'new' } }], 'Written after recovery.')]);
    llm.once('dialog', dialog => dialog.accept());
    await send(llm, 'recover chat then write');
    const dialog = llm.locator('.llma-legacy-journal-dialog');
    await expect(dialog).toContainText(root);
    await expect(dialog).toContainText('old.txt');
    await dialog.locator('input[type=checkbox]').check();
    await dialog.getByRole('button', { name: 'Confirm and recover history' }).click();
    await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
    await llm.locator('.llma-tool-approval').last().locator('[data-decision="allow"]').click();
    await expect(lastAssistant(llm)).toContainText('Written after recovery.');
    expect(fs.readFileSync(path.join(root, 'old.txt'), 'utf8')).toBe('after\n');
    expect(fs.readFileSync(path.join(root, 'new.txt'), 'utf8')).toBe('new');
    const backup = fs.readdirSync(folder).find(file => /^journal\.legacy-.*\.json$/.test(file));
    expect(fs.readFileSync(path.join(folder, backup!), 'utf8')).toBe(original);
});

test('converted Chat code tools reject a retargeted root and stale direct callers', async ({ llm }) => {
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-chat-first-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-chat-second-'));
    const id = 'chat-scope-' + Date.now().toString(36), workspace = 'root:' + id;
    fs.writeFileSync(path.join(first, 'file.txt'), 'first');
    fs.writeFileSync(path.join(second, 'file.txt'), 'second');
    try {
        await enableCodeTools(llm);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: first, label: 'Chat root' })).success).toBe(true);
        const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', mode: 'code', workspaceId: workspace });
        const threadId = created.thread.id;
        const bound = await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate });
        expect(bound.success, JSON.stringify(bound)).toBe(true);
        const codeScope = bound.thread.scopeToken;
        expect((await api(llm, 'LLMAssistantSetThreadMode', { threadId, mode: 'chat', expectedMode: 'code', expectedWorkspace: workspace, expectedScope: codeScope })).success).toBe(true);
        const initial = await api(llm, 'LLMAssistantPreviewChatCodeScope', { threadId, expectedWorkspace: workspace, expectedScope: '' });
        expect(initial.needsConfirmation, JSON.stringify(initial)).toBe(true);
        const confirmed = await api(llm, 'LLMAssistantBindChatCodeScope', { threadId, expectedWorkspace: workspace, expectedScope: '', expectedCandidateScope: initial.scopeCandidate });
        expect(confirmed.success, JSON.stringify(confirmed)).toBe(true);
        const old = confirmed.scopeToken;
        let call = await api(llm, 'LLMAssistantExecuteTool', { threadId, toolId: 'code_read', arguments: { path: 'file.txt' }, expectedWorkspace: workspace, expectedScope: old });
        expect(call.result.success, JSON.stringify(call)).toBe(true);
        expect(call.result.content).toContain('first');
        await setScenarios([
            turn('headless scoped read', [{ name: 'code_read', arguments: { path: 'file.txt' } }], 'Read scoped.'),
            turn('headless unscoped read', [{ name: 'code_read', arguments: { path: 'file.txt' } }], 'Read attempted.')
        ]);
        const headless = await api(llm, 'LLMAssistantRunTurn', { threadId, model: 'mock-model', message: 'headless scoped read', expectedWorkspace: workspace, expectedScope: old });
        expect(headless.success, JSON.stringify(headless)).toBe(true);
        expect(headless.toolCalls[0].result.success, JSON.stringify(headless)).toBe(true);
        const unscoped = await api(llm, 'LLMAssistantRunTurn', { threadId, model: 'mock-model', message: 'headless unscoped read' });
        expect(unscoped.success, JSON.stringify(unscoped)).toBe(true);
        expect(unscoped.toolCalls[0].result.success, JSON.stringify(unscoped)).toBe(false);
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: second, label: 'Chat root' })).success).toBe(true);
        call = await api(llm, 'LLMAssistantExecuteTool', { threadId, toolId: 'code_read', arguments: { path: 'file.txt' }, expectedWorkspace: workspace, expectedScope: old });
        expect(call.success === false || call.result?.success === false).toBe(true);
        const preview = await api(llm, 'LLMAssistantPreviewChatCodeScope', { threadId, expectedWorkspace: workspace, expectedScope: old });
        expect(preview.needsConfirmation, JSON.stringify(preview)).toBe(true);
        expect(path.basename(preview.folders[0].path).toLowerCase()).toBe(path.basename(second).toLowerCase());
        expect(fs.readFileSync(path.join(preview.folders[0].path, 'file.txt'), 'utf8')).toBe('second');
        const rebound = await api(llm, 'LLMAssistantBindChatCodeScope', { threadId, expectedWorkspace: workspace, expectedScope: old, expectedCandidateScope: preview.scopeCandidate });
        expect(rebound.success, JSON.stringify(rebound)).toBe(true);
        call = await api(llm, 'LLMAssistantExecuteTool', { threadId, toolId: 'code_read', arguments: { path: 'file.txt' }, expectedWorkspace: workspace, expectedScope: old });
        expect(call.success === false || call.result?.success === false).toBe(true);
        call = await api(llm, 'LLMAssistantExecuteTool', { threadId, toolId: 'code_read', arguments: { path: 'file.txt' }, expectedWorkspace: workspace, expectedScope: rebound.scopeToken });
        expect(call.result.success, JSON.stringify(call)).toBe(true);
        expect(call.result.content).toContain('second');
    } finally {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});
