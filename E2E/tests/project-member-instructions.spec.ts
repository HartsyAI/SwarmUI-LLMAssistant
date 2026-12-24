import { test, expect, api, reopen, send, lastAssistant, setScenarios, mockRequests, turn, enableCodeToolsGlobally, resetCodeTools } from './fixtures';
import fs from 'node:fs';
import path from 'node:path';

test.setTimeout(180_000);

test('project member instructions reach the model with distinct workspace labels', async ({ llm }) => {
    const suffix = Date.now().toString(36), firstName = `guide-a-${suffix}`, secondName = `guide-b-${suffix}`, thirdName = `guide-other-${suffix}`;
    const first = await api(llm, 'LLMAssistantCreateWorkspace', { name: firstName });
    const second = await api(llm, 'LLMAssistantCreateWorkspace', { name: secondName });
    const other = await api(llm, 'LLMAssistantCreateWorkspace', { name: thirdName });
    expect(first.success && second.success && other.success).toBe(true);
    const output = path.resolve(process.cwd(), '.run', 'output');
    const candidates = [output, ...fs.readdirSync(output, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => path.join(output, e.name))];
    const userOutput = candidates.find(dir => fs.existsSync(path.join(dir, 'llm_assistant', 'workspaces', firstName)));
    expect(userOutput).toBeTruthy();
    const base = path.join(userOutput!, 'llm_assistant', 'workspaces');
    fs.writeFileSync(path.join(base, firstName, 'AGENTS.md'), 'ALPHA INSTRUCTION FOR FIRST ROOT');
    fs.writeFileSync(path.join(base, secondName, 'CLAUDE.md'), 'BETA INSTRUCTION FOR SECOND ROOT');
    fs.writeFileSync(path.join(base, thirdName, 'AGENTS.md'), 'UNRELATED SECRET RULE');
    const saved = await api(llm, 'LLMAssistantChangeProject', { command: { action: 'create', name: `Guidance ${suffix}`, members: [
        { alias: 'alpha', workspaceId: first.id }, { alias: 'beta', workspaceId: second.id }
    ] } });
    expect(saved.success, JSON.stringify(saved)).toBe(true);
    try {
        const project = saved.project;
        const created = await api(llm, 'LLMAssistantCreateThread', { assistantId: 'default', title: 'Guidance chat', mode: 'code',
            projectId: project.id, expectedProjectRevision: project.revision, workspaceId: first.id });
        expect(created.success, JSON.stringify(created)).toBe(true);
        await enableCodeToolsGlobally(llm);
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        await llm.locator('#llma-thread-group-toggle').selectOption('projects');
        await llm.locator(`.llma-thread-item[data-id="${created.thread.id}"] .llma-thread-name`).click();
        await setScenarios([turn('check project guidance', [], 'Guidance received.')]);
        await send(llm, 'check project guidance');
        await expect(lastAssistant(llm)).toContainText('Guidance received.');
        const requests = await mockRequests();
        const request = requests.find((r: any) => (r.messages ?? []).some((m: any) => m.role == 'user' && String(m.content).includes('check project guidance')));
        const system = (request?.messages ?? []).filter((m: any) => m.role == 'system').map((m: any) => m.content).join('\n');
        expect(system).toContain(`workspaceId: ${first.id}`);
        expect(system).toContain('ALPHA INSTRUCTION FOR FIRST ROOT');
        expect(system).toContain(`workspaceId: ${second.id}`);
        expect(system).toContain('BETA INSTRUCTION FOR SECOND ROOT');
        expect(system).not.toContain('UNRELATED SECRET RULE');
    } finally {
        await api(llm, 'LLMAssistantChangeProject', { command: { action: 'delete', projectId: saved.project.id, expectedRevision: saved.project.revision } });
        await resetCodeTools(llm);
    }
});
