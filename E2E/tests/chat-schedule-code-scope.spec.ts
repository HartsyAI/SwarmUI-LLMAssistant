import { test, expect, api, setScenarios, turn, enableCodeTools, resetCodeTools } from './fixtures';

test('a legacy Chat schedule can review its default workspace and run its Code tool', async ({ llm }, testInfo) => {
    await enableCodeTools(llm);
    let scheduleId = '';
    try {
        await setScenarios([turn('legacy chat scheduled code', [
            { name: 'code_glob', arguments: { pattern: '*' } }
        ], 'Checked the workspace.')]);
        const made = await api(llm, 'LLMAssistantSaveSchedule', { schedule: {
            title: 'Legacy Chat Code', prompt: 'legacy chat scheduled code', model: 'mock-model', assistantId: 'default',
            trigger: { kind: 'every', everyMinutes: 60 }, enabled: false, approvalMode: 'ask', toolIds: ['code_glob']
        } });
        expect(made.success, JSON.stringify(made)).toBe(true);
        scheduleId = made.id;
        const before = await api(llm, 'LLMAssistantRunSchedule', { scheduleId });
        expect(before.started).toBe(false);
        expect(before.reason).toContain('review');
        await llm.locator('#llma-tasks-btn').click();
        const row = llm.locator(`#llma-schedules-list li[data-schedule-id="${scheduleId}"]`);
        await expect(row).toContainText('needs review');
        await row.screenshot({ path: testInfo.outputPath('chat-schedule-review.png') });
        llm.once('dialog', async dialog => { expect(dialog.message()).toContain('default'); await dialog.accept(); });
        await row.getByRole('button', { name: 'Review folders' }).click();
        await expect(row.getByRole('button', { name: 'Review folders' })).toHaveCount(0);
        const started = await api(llm, 'LLMAssistantRunSchedule', { scheduleId });
        expect(started.started, JSON.stringify(started)).toBe(true);
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetThread', { threadId: started.threadId })).thread?.sessionStatus).toBe('done');
        const child = (await api(llm, 'LLMAssistantGetThread', { threadId: started.threadId })).thread;
        expect(child.mode).toBe('chat');
        expect(child.scopeToken).toBeTruthy();
        const call = child.messages.flatMap((m: any) => m.toolCalls || []).find((c: any) => c.name === 'code_glob');
        expect(call?.result?.success, JSON.stringify(call)).toBe(true);
    }
    finally {
        if (scheduleId) await api(llm, 'LLMAssistantDeleteSchedule', { scheduleId });
        await resetCodeTools(llm);
    }
});
