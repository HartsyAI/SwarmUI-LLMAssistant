import { test, expect, api, enableCodeTools, reopen, resetCodeTools } from './fixtures';

// A model whose backend says it cannot call tools (mock-model-b) cannot use Auto or Plan with tools offered. The Auto and Plan choices are
// greyed out with a tooltip, a banner says why, the chat sits in Ask, and the server makes the same call for every turn.

test.beforeEach(async ({ llm }) => {
    await enableCodeTools(llm);
    await reopen(llm);
});

test.afterEach(async ({ llm }) => {
    await resetCodeTools(llm);
});

test('a model that cannot call tools greys out Auto and Plan with a reason, shows a banner, and sits in Ask', async ({ llm }) => {
    await llm.locator('#llma-model-select').selectOption('mock-model-b');
    await expect(llm.locator('#llma-approval-ask')).toBeChecked();
    await expect(llm.locator('#llma-approval-auto')).toBeDisabled();
    await expect(llm.locator('#llma-approval-plan')).toBeDisabled();
    await expect(llm.locator('label[for="llma-approval-auto"]')).toHaveAttribute('title', /cannot call tools/);
    await expect(llm.locator('label[for="llma-approval-plan"]')).toHaveAttribute('title', /cannot call tools/);
    await expect(llm.locator('#llma-tools-banner')).toBeVisible();
    await expect(llm.locator('#llma-tools-banner')).toContainText('mock-model-b cannot call tools');
});

test('Auto and Plan come back when a model that can call tools is picked, and the banner goes', async ({ llm }) => {
    await llm.locator('#llma-model-select').selectOption('mock-model-b');
    await expect(llm.locator('#llma-tools-banner')).toBeVisible();
    await llm.locator('#llma-model-select').selectOption('mock-model');
    await expect(llm.locator('#llma-approval-auto')).toBeEnabled();
    await expect(llm.locator('#llma-approval-plan')).toBeEnabled();
    await expect(llm.locator('#llma-tools-banner')).toBeHidden();
    await expect(llm.locator('label[for="llma-approval-auto"]')).toHaveAttribute('title', 'Run tools without asking');
});

test('the server makes the same call: a turn for a model that cannot call tools runs in Ask, whatever mode was asked for', async ({ llm }) => {
    let auto = await api(llm, 'LLMAssistantRunTurn', { message: 'hello', model: 'mock-model-b', approvalMode: 'auto', dryRun: true });
    expect(auto).toMatchObject({ success: true, dryRun: true, approvalMode: 'ask' });
    let plan = await api(llm, 'LLMAssistantRunTurn', { message: 'hello', model: 'mock-model-b', approvalMode: 'plan', dryRun: true });
    expect(plan).toMatchObject({ success: true, approvalMode: 'plan' });
    // A model that can call tools keeps the mode asked for.
    let capable = await api(llm, 'LLMAssistantRunTurn', { message: 'hello', model: 'mock-model', approvalMode: 'auto', dryRun: true });
    expect(capable).toMatchObject({ success: true, approvalMode: 'auto' });
});

test('a chat with tool calling turned off offers no tools, so Auto and Plan stay open even on a model that cannot call tools', async ({ llm }) => {
    await llm.locator('#llma-model-select').selectOption('mock-model-b');
    await expect(llm.locator('#llma-approval-auto')).toBeDisabled();
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(llm.locator('#llma-approval-auto')).toBeEnabled();
    await expect(llm.locator('#llma-approval-plan')).toBeEnabled();
    await expect(llm.locator('#llma-tools-banner')).toBeHidden();
    // Turning tool calling back on offers the tools again, so the choices are greyed again.
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(llm.locator('#llma-approval-auto')).toBeDisabled();
    await expect(llm.locator('#llma-tools-banner')).toBeVisible();
});
