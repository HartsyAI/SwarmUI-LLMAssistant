import { test, expect, api, setScenarios } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

test('a code task preserves its approved root and requires review after retargeting', async ({ llm }, testInfo) => {
    const first = fs.mkdtempSync(path.join(os.tmpdir(), 'task-scope-first-'));
    const second = fs.mkdtempSync(path.join(os.tmpdir(), 'task-scope-second-'));
    const id = 'task-scope-' + Date.now().toString(36);
    let taskId = '';
    try {
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: first, label: 'Task root' })).success).toBe(true);
        await setScenarios([{ match: 'check scope task', rounds: [{ text: 'Task complete.' }] }]);
        const saved = await api(llm, 'LLMAssistantSaveSchedule', { schedule: {
            title: 'Scoped task', prompt: 'check scope task', model: 'mock-model', approvalMode: 'ask', enabled: false,
            task: { mode: 'independent', workspace: 'root:' + id, triggers: [{ kind: 'manual' }] }
        } });
        expect(saved.success, JSON.stringify(saved)).toBe(true);
        taskId = saved.id;
        const unreviewed = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: taskId });
        expect(unreviewed.started, JSON.stringify(unreviewed)).toBe(false);
        await llm.locator('#llma-tasks-btn').click();
        const row = llm.locator(`#llma-schedules-list li[data-schedule-id="${taskId}"]`);
        await expect(row).toContainText('needs review');
        llm.once('dialog', async dialog => {
            expect(dialog.message()).toContain(path.basename(first));
            await dialog.accept();
        });
        await row.getByRole('button', { name: 'Review folders' }).click();
        await expect(row.getByRole('button', { name: 'Review folders' })).toHaveCount(0);
        const before = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: taskId });
        expect(before.success, JSON.stringify(before)).toBe(true);
        expect(before.started, JSON.stringify(before)).toBe(true);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: before.threadId })).thread?.sessionStatus).toBe('done');
        expect((await api(llm, 'LLMAssistantSaveWorkspaceRoot', { id, path: second, label: 'Retargeted task root' })).success).toBe(true);
        const blocked = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: taskId });
        expect(blocked.started, JSON.stringify(blocked)).toBe(false);
        expect(JSON.stringify(blocked)).toContain('review');
        const current = (await api(llm, 'LLMAssistantGetSchedules')).schedules.find((s: any) => s.id === taskId);
        expect((await api(llm, 'LLMAssistantSaveSchedule', { schedule: { ...current, title: 'Scoped task edited' } })).success).toBe(true);
        expect((await api(llm, 'LLMAssistantRunSchedule', { scheduleId: taskId })).started).toBe(false);
        await llm.locator('#llma-task-refresh').click();
        await expect(row).toContainText('needs review');
        await expect(row.getByText(/needs review/)).toHaveCount(1);
        await row.screenshot({ path: testInfo.outputPath('task-scope-review.png') });
        llm.once('dialog', async dialog => {
            expect(dialog.message()).toContain(path.basename(second));
            await dialog.accept();
        });
        await row.getByRole('button', { name: 'Review folders' }).click();
        await expect(row.getByRole('button', { name: 'Review folders' })).toHaveCount(0);
        const after = await api(llm, 'LLMAssistantRunSchedule', { scheduleId: taskId });
        expect(after.success, JSON.stringify(after)).toBe(true);
        expect(after.started, JSON.stringify(after)).toBe(true);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: after.threadId })).thread?.sessionStatus).toBe('done');
    }
    finally {
        if (taskId) await api(llm, 'LLMAssistantDeleteSchedule', { scheduleId: taskId });
        await api(llm, 'LLMAssistantDeleteWorkspaceRoot', { id });
        fs.rmSync(first, { recursive: true, force: true });
        fs.rmSync(second, { recursive: true, force: true });
    }
});
