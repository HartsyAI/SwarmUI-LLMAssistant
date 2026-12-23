import { test, expect, api, mockRequests } from './fixtures';

test('task setup explains both opt-ins and leaves activation under user control', async ({ llm }, testInfo) => {
    await llm.locator('#llma-tasks-btn').click();
    const hint = llm.locator('#llma-task-chat-settings p');
    await expect(hint).toBeVisible();
    await expect(hint).toContainText('model that supports tools');
    await expect(hint).toContainText('Create a task (task_create) in Settings → Tools');
    await expect(hint).toContainText('Settings → Assistants');
    await expect(hint).toContainText('Enabled Tools and save your assistant');
    await expect(hint).toContainText('wrench in chat is crossed out, click it to enable tool calling');
    await hint.click();
    await expect(llm.locator('#llma-task-auto')).not.toBeChecked();
    expect((await api(llm, 'LLMAssistantGetTools')).tools.find((t: any) => t.id === 'task_create').enabled).toBe(false);
    expect((await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant.enabledToolIds).not.toContain('task_create');
    await llm.locator('#llma-task-browser').screenshot({ path: testInfo.outputPath('task-chat-setup.png') });

    // Simulate the client permission view of a user who can schedule manually but cannot use chat tools.
    await llm.evaluate(() => (window as any).permissions.updateFrom(['llm_schedules']));
    await llm.locator('#llma-task-refresh').click();
    await expect(hint).toBeHidden();
    await expect(llm.locator('#llma-task-auto')).toBeHidden();
    await expect(llm.locator('#llma-schedules-add')).toBeVisible();
});

test('a task store error is shown and disables task changes', async ({ llm }) => {
    await llm.route('**/API/LLMAssistantGetSchedules', async route => {
        let body = route.request().postDataJSON();
        if (body.summaryOnly) {
            await route.continue();
        }
        else {
            await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: false, error: 'Your saved task list is invalid. No task changes were made; contact an administrator or restore the task data from a backup.' }) });
        }
    });
    await llm.locator('#llma-tasks-btn').click();
    await expect(llm.locator('#llma-schedules-list')).toContainText('Your saved task list is invalid');
    await expect(llm.locator('#llma-schedules-list')).toContainText('restore the task data from a backup');
    await expect(llm.locator('#llma-task-controls')).toBeHidden();
    await expect(llm.locator('#llma-task-chat-settings')).toBeHidden();
    await llm.unroute('**/API/LLMAssistantGetSchedules');
});

test('task template previews both branches, saves without running, then edits and pauses', async ({ llm }) => {
    await llm.locator('#llma-tasks-btn').click();
    await llm.locator('#llma-task-template').selectOption('batch');
    await expect(llm.locator('#llma-task-mode')).toHaveValue('silent');
    await expect(llm.locator('#llma-sched-enabled')).not.toBeChecked();
    let preview = llm.locator('#llma-sched-preview-out');
    await llm.locator('#llma-sched-preview').click();
    await expect(preview).toContainText('Branch 1 · notify');
    await llm.locator('#llma-task-facts').fill('{"event":{"count":0}}');
    await llm.locator('#llma-sched-preview').click();
    await expect(preview).toContainText('Branch 2 · skip');
    expect((await api(llm, 'LLMAssistantGetSchedules')).schedules).toHaveLength(0);
    await llm.locator('#llma-sched-enabled').check();
    await llm.locator('#llma-sched-save').click();
    let row = llm.locator('#llma-schedules-list li');
    await expect(row).toContainText('Announce image batches');
    await row.locator('.llma-schedule-edit').click();
    await expect(llm.locator('.llma-task-action')).toHaveCount(2);
    await llm.locator('.llma-task-trigger').selectOption('manual');
    await llm.locator('#llma-sched-title').fill('Batch <test>');
    await llm.locator('#llma-sched-save').click();
    await expect(row).toContainText('Batch <test>');
    await row.locator('.llma-schedule-switch').uncheck();
    await expect(row).toContainText('Off');
    let [saved] = (await api(llm, 'LLMAssistantGetSchedules')).schedules;
    expect(saved.task.triggers).toEqual([{kind: 'manual'}]);
    expect(saved.task.branches).toHaveLength(2);
    expect(saved.enabled).toBe(false);
    expect(await mockRequests()).toHaveLength(0);
});

test('advanced editor adds triggers, grouped conditions, state and limits and keeps them on reopen', async ({ llm }) => {
    await llm.locator('#llma-tasks-btn').click();
    await llm.locator('#llma-schedules-add').click();
    await llm.locator('#llma-sched-title').fill('Track messages');
    await llm.locator('#llma-sched-every').fill('30');
    await llm.locator('#llma-sched-kind').selectOption('advanced');
    let editor = llm.locator('#llma-task-advanced');
    await editor.getByRole('button', { name: '+ Trigger' }).click();
    await editor.getByRole('button', { name: '+ If' }).click();
    await editor.getByLabel('Condition', {exact:true}).selectOption('all');
    await editor.getByRole('button', { name: '+ Condition' }).click();
    await editor.getByLabel('Field', {exact:true}).last().fill('event.count');
    await editor.getByLabel('Operator', {exact:true}).last().selectOption('gte');
    await editor.getByLabel('Value', {exact:true}).last().fill('1');
    await editor.locator('.llma-task-action').selectOption('increment');
    await editor.getByLabel('Key', {exact:true}).fill('received');
    await editor.getByLabel('Total runs').fill('3');
    await llm.locator('#llma-sched-preview').click();
    await expect(llm.locator('#llma-sched-preview-out')).toContainText('Branch 1 · increment');
    await llm.locator('#llma-sched-save').click();
    let row = llm.locator('#llma-schedules-list li');
    await expect(row).toContainText('Track messages');
    let [saved] = (await api(llm, 'LLMAssistantGetSchedules')).schedules;
    expect(saved.task.triggers).toMatchObject([{kind:'every',everyMinutes:30}, {kind:'event',event:'message'}]);
    expect(saved.task.branches[0].when.all[1]).toEqual({field:'event.count',op:'gte',value:1});
    await row.locator('.llma-schedule-edit').click();
    await expect(editor.getByLabel('Total runs')).toHaveValue('3');
    await expect(editor.getByLabel('Key', {exact:true})).toHaveValue('received');
    await llm.locator('#llma-sched-cancel').click();
    try {
        await llm.locator('#llma-task-pause').click();
        await expect(llm.locator('#llma-task-paused')).toBeVisible();
        await llm.locator('#llma-task-pause').click();
        await expect(llm.locator('#llma-task-paused')).toBeHidden();
    }
    finally {
        await api(llm, 'LLMAssistantSaveSchedule', { paused: false });
    }
});

test('simple tasks keep their compact timer editor and existing schedules keep their format', async ({ llm }) => {
    let original = { title: 'Legacy', prompt: 'Existing', enabled: false, trigger: {kind: 'every', everyMinutes: 45}, toolIds: [] };
    expect((await api(llm, 'LLMAssistantSaveSchedule', {schedule: original})).success).toBe(true);
    await llm.locator('#llma-tasks-btn').click();
    await llm.locator('#llma-schedules-list .llma-schedule-edit').click();
    await expect(llm.locator('#llma-sched-every')).toHaveValue('45');
    await llm.locator('#llma-sched-title').fill('Earlier schedule');
    await llm.locator('#llma-sched-save').click();
    await expect(llm.locator('#llma-schedules-list')).toContainText('Earlier schedule');
    await llm.locator('#llma-schedules-add').click();
    await llm.locator('#llma-sched-title').fill('New timer');
    await llm.locator('#llma-sched-prompt').fill('Review changes');
    await llm.locator('#llma-sched-every').fill('30');
    await llm.locator('#llma-sched-save').click();
    await llm.locator('#llma-schedules-list li', {hasText:'New timer'}).locator('.llma-schedule-edit').click();
    await expect(llm.locator('#llma-sched-kind')).toHaveValue('every');
    await expect(llm.locator('#llma-sched-every')).toHaveValue('30');
    let [legacy, timer] = (await api(llm, 'LLMAssistantGetSchedules')).schedules;
    expect(legacy.task).toBeUndefined();
    expect(timer.task).toMatchObject({mode: 'independent', triggers: [{kind: 'every', everyMinutes: 30}]});
});
