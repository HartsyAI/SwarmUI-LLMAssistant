import { test, expect, api, reopen, send, lastAssistant, setScenarios, setMode, enableCodeToolsGlobally, resetCodeTools, mockRequests, toolResults } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test.setTimeout(180_000);
function removeLink(link: string) { if (process.platform === 'win32') fs.rmdirSync(link); else fs.unlinkSync(link); }

for (const phase of ['model', 'approval'] as const) {
    test(`a Code tool refuses a junction retarget during ${phase}`, async ({ llm }) => {
        const base = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-junction-scope-'));
        const first = path.join(base, 'first'), second = path.join(base, 'second'), link = path.join(base, 'checkout');
        fs.mkdirSync(first); fs.mkdirSync(second);
        fs.symlinkSync(first, link, process.platform === 'win32' ? 'junction' : 'dir');
        const rootId = 'junction-' + Date.now().toString(36), workspace = 'root:' + rootId;
        try {
            expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id: rootId, path: link, label: 'Linked checkout' })).success).toBe(true);
            const created = await api(llm, 'LLMAssistantCreateThread', { mode: 'code', workspaceId: workspace, title: 'Junction scope test' });
            expect(created.success, JSON.stringify(created)).toBe(true);
            const id = created.thread.id;
            expect((await api(llm, 'LLMAssistantBindLegacyWorkspace', { threadId: id, expectedWorkspace: workspace, expectedCandidateScope: created.thread.scopeCandidate })).success).toBe(true);
            await enableCodeToolsGlobally(llm);
            await reopen(llm);
            await llm.locator('label[for="llma-mode-code"]').click();
            await llm.locator(`.llma-thread-item[data-id="${id}"] .llma-thread-name`).click();
            await setMode(llm, phase === 'model' ? 'auto' : 'ask');
            await setScenarios([{ match: `junction ${phase}`, rounds: [
                { delayMs: phase === 'model' ? 7000 : 0, toolCalls: [{ name: 'code_write', arguments: { path: 'should-not-exist.txt', content: 'unsafe' } }] },
                { text: 'Turn finished.' }
            ] }]);
            await send(llm, `junction ${phase}`);
            if (phase === 'model') {
                await expect.poll(async () => (await mockRequests()).some(r => JSON.stringify(r).includes(`junction ${phase}`))).toBe(true);
            } else {
                await expect(llm.locator('.llma-tool-approval').last()).toBeVisible();
            }
            removeLink(link);
            fs.symlinkSync(second, link, process.platform === 'win32' ? 'junction' : 'dir');
            if (phase === 'approval') await llm.locator('.llma-tool-approval').last().locator('[data-decision="allow"]').click();
            await expect(lastAssistant(llm)).toContainText('Turn finished.');
            const results = await toolResults();
            expect(results[0].success).toBe(false);
            expect(results[0].error).toMatch(/workspace changed|workspace.*review/i);
            expect(fs.existsSync(path.join(first, 'should-not-exist.txt'))).toBe(false);
            expect(fs.existsSync(path.join(second, 'should-not-exist.txt'))).toBe(false);
        } finally {
            await expect.poll(async () => (await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id: rootId })).success, { timeout: 30_000 }).toBe(true);
            await resetCodeTools(llm);
            removeLink(link);
            fs.rmdirSync(first);
            fs.rmdirSync(second);
            fs.rmdirSync(base);
        }
    });
}
