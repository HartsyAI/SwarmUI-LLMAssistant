import { test, expect, mockRequests } from './fixtures';

test('Tools finds List Files by name or folder without sending the draft', async ({ llm }) => {
    let draft = llm.locator('#llma-input');
    let before = await mockRequests();
    await draft.fill('A draft I want to keep');
    let open = llm.locator('#llma-tools-btn');
    await open.click();
    let search = llm.getByRole('combobox', { name: 'Find tools, commands or skills' });
    await expect(search).toBeFocused();
    await search.fill('zzzz-missing');
    await expect(llm.locator('#llma-tool-popup')).toContainText('No matching');
    await search.press('Enter');
    await expect(draft).toHaveValue('A draft I want to keep');
    await search.fill('folder');
    let list = llm.getByRole('option').filter({ hasText: '/file_list' });
    await expect(list).toContainText('assistant folder');
    await search.press('Escape');
    await expect(open).toBeFocused();
    await open.click();
    await search.fill('list files');
    await expect(list).toContainText('List Files');
    await search.press('Enter');
    await expect(llm.locator('#llma-tool-form')).toContainText('/file_list');
    await expect(draft).toHaveValue('A draft I want to keep');
    expect(await mockRequests()).toEqual(before);
});

test('the access panel distinguishes the model route from tool access and returns focus', async ({ llm }) => {
    await llm.setViewportSize({ width: 360, height: 800 });
    let info = llm.locator('.llma-access-info');
    let dialog = llm.getByRole('dialog', { name: 'Where your message goes' });
    await info.click();
    await expect(dialog).toContainText('Local API');
    await expect(dialog).toContainText('may forward');
    await expect(dialog).toContainText('Web Search');
    expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
    await llm.keyboard.press('Escape');
    await expect(info).toBeFocused();
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(info).toContainText('Tools off');
    await info.click();
    await expect(dialog).toContainText('Local API');
    await expect(dialog).not.toContainText('Web Search');
    await dialog.getByRole('button', { name: 'Close' }).click();
    await expect(dialog).toHaveCount(0);
});

test('the first click turns Code tools off even if the assistant disables its own tools', async ({ llm }) => {
    await llm.route('**/API/LLMAssistantGetAssistants', async route => {
        let response = await route.fetch();
        let body = await response.json();
        for (let assistant of body.assistants) {
            assistant._effectiveToolsEnabled = false;
            assistant.toolsEnabled = false;
        }
        await route.fulfill({ response, json: body });
    });
    await llm.evaluate(() => (window as any).llmaLoadAssistants());
    let toggle = llm.locator('#llma-tools-toggle-btn');
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
    await llm.locator('label[for="llma-mode-code"]').click();
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    await expect(llm.locator('#llma-tool-access')).toHaveAttribute('title', /Code tools are disabled/);
    await expect(llm.locator('#llma-tool-access')).toHaveText('No external tools listed');
    await llm.evaluate(() => {
        let state = (0, eval)('LLMAState');
        state.tools.find((tool: any) => tool.id == 'code_bash').enabled = true;
        (window as any).llmaUpdateToolsToggleBtn();
    });
    await expect(llm.locator('#llma-tool-access')).toContainText('External tools');
    await expect(llm.locator('#llma-tool-access')).toHaveAttribute('title', /Code tools available/);
    await expect(llm.locator('#llma-tool-access')).not.toHaveAttribute('title', /Web Search/);
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
    await expect(llm.locator('#llma-tool-access')).toHaveText('Tools off');
});
