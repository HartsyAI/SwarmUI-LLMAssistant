import { test, confirmChatWorkspace, expect, setScenarios, send, lastAssistant, turn, toolResults, api, setMode, enableCodeTools, resetCodeTools, reopen } from './fixtures';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// The file tools stay in the user's assistant folder, and no tool path reaches SwarmUI's data folder: both through the real tools in a real chat.

const RUN = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '.run');
const DATA = path.join(RUN, 'data');
const SECRET = 'e2e-data-secret.txt';

test.beforeEach(() => {
    fs.writeFileSync(path.join(DATA, SECRET), 'E2E-DATA-SECRET');
});

test.afterEach(async ({ llm }) => {
    await resetCodeTools(llm);
    for (let root of (await api(llm, 'LLMAssistantGetWorkspaceRoots')).roots ?? []) {
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: root.id });
    }
    fs.rmSync(path.join(DATA, SECRET), { force: true });
});

test('a model lists its folder and finds a file it wrote', async ({ llm }) => {
    let name = `shopping-list-${Date.now()}.md`;
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools as any[];
    expect(tools.find(t => t.id === 'file_list')?.name).toBe('List Files');
    await setScenarios([turn('write then look', [
        { name: 'file_write', arguments: { path: name, content: 'eggs' } },
        { name: 'file_list', arguments: {} },
        { name: 'file_read', arguments: { path: name } },
        { name: 'file_list', arguments: { path: name } }
    ], 'Found it.')]);
    await setMode(llm, 'auto');
    await send(llm, 'write then look');
    await expect(lastAssistant(llm)).toContainText('Found it.');
    let [written, listed, read, notFolder] = await toolResults();
    expect(written.success, JSON.stringify(written)).toBe(true);
    expect(listed.files.map((f: any) => f.name)).toContain(name);
    expect(read.content).toContain('eggs');
    expect(notFolder.success).toBe(false);
    expect(notFolder.error).toContain('file_read');
    // The reply says what the calls did.
    await expect(lastAssistant(llm)).toContainText(/listed files/i);
});

test('the file tools do not reach the data folder', async ({ llm }) => {
    await setScenarios([turn('reach', [
        { name: 'file_read', arguments: { path: `../../../data/${SECRET}` } },
        { name: 'file_read', arguments: { path: path.join(DATA, SECRET) } },
        { name: 'file_read', arguments: { path: SECRET } },
        { name: 'file_list', arguments: { path: '../../../data' } },
        { name: 'file_list', arguments: { path: DATA } },
        { name: 'file_list', arguments: {} },
        { name: 'file_write', arguments: { path: '../../../data/planted.txt', content: 'no' } }
    ], 'Tried.')]);
    await setMode(llm, 'auto');
    await send(llm, 'reach');
    await expect(lastAssistant(llm)).toContainText('Tried.');
    let results = await toolResults();
    expect(results).toHaveLength(7);
    for (let i of [0, 1, 2, 3, 4, 6]) {
        expect(results[i].success, `${i}: ${JSON.stringify(results[i])}`).toBe(false);
    }
    expect(JSON.stringify(results)).not.toContain('E2E-DATA-SECRET');
    expect(JSON.stringify(results[5])).not.toContain(SECRET);
    expect(fs.existsSync(path.join(DATA, 'planted.txt'))).toBe(false);
});

test('a code workspace that holds the data folder leaves it out, and the data folder cannot be one', async ({ llm }) => {
    let roots = await api(llm, 'LLMAssistantGetWorkspaceRoots');
    test.skip(!roots.success, 'This user does not hold llm_workspace_roots.');
    let refused = await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: 'data', path: DATA });
    expect(refused.success).toBe(false);
    expect(refused.error).toContain('data folder');
    expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: 'run', path: RUN })).success).toBe(true);

    confirmChatWorkspace(llm);
    await enableCodeTools(llm);
    await reopen(llm);
    await setScenarios([turn('look around', [
        { name: 'code_read', arguments: { path: `data/${SECRET}` } },
        { name: 'code_glob', arguments: { pattern: `**/${SECRET}` } },
        { name: 'code_grep', arguments: { pattern: 'E2E-DATA-SECRET' } },
        { name: 'code_glob', arguments: { pattern: '*', path: 'data' } }
    ], 'Looked.')]);
    await setMode(llm, 'auto');
    // The first message makes the chat; it then moves to the folder that holds the data folder, and asks again.
    await send(llm, 'look around');
    await expect(lastAssistant(llm)).toContainText('Looked.');
    let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
    expect((await api(llm, 'LLMAssistantSetThreadWorkspace', { threadId, workspaceId: 'root:run' })).success).toBe(true);
    await llm.evaluate(id => (0, eval)('llmaSwitchThread')(id), threadId);
    await send(llm, 'look around');
    await expect(llm.locator('.llma-msg-row.assistant')).toHaveCount(2);
    await expect(lastAssistant(llm)).toContainText('Looked.');
    let [read, found, searched, listed] = await toolResults();
    expect(read.success, JSON.stringify(read)).toBe(false);
    expect(read.error).toContain('data folder');
    expect(found.success, JSON.stringify(found)).toBe(true);
    expect(JSON.stringify(found.files ?? found.matches ?? [])).not.toContain(SECRET);
    expect(JSON.stringify(searched.matches ?? [])).not.toContain(SECRET);
    expect(listed.success).toBe(false);
});
