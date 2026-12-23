import { test, expect, api } from './fixtures';

const ids = ['code_read', 'code_write', 'code_edit', 'code_glob', 'code_grep', 'code_bash'];

async function toolsTab(page: import('@playwright/test').Page) {
    await page.locator('#llma-settings-btn').click();
    await page.locator('.llma-modal-tab[data-tab="tools"]').click();
    await expect(page.locator('.llma-tool-enable[data-tool-id="code_read"]')).toBeAttached();
}

test('rapid tool toggles remain ordered and reopening waits for pending writes', async ({ llm }, testInfo) => {
    let originals = (await api(llm, 'LLMAssistantGetTools')).tools.filter((t: any) => ids.includes(t.id));
    expect(originals).toHaveLength(ids.length);
    await toolsTab(llm);
    let initial = new Map<string, boolean>();
    for (let id of ids) initial.set(id, await llm.locator(`.llma-tool-enable[data-tool-id="${id}"]`).isChecked());
    let release!: () => void;
    let gate = new Promise<void>(resolve => release = resolve);
    let seen: string[] = [];
    let reads = 0;
    await llm.route('**/API/LLMAssistantGetTools', async route => { reads++; await route.continue(); });
    await llm.route('**/API/LLMAssistantSaveTool', async route => {
        let body = route.request().postDataJSON();
        let tool = typeof body.tool === 'string' ? JSON.parse(body.tool) : body.tool;
        seen.push(tool.id);
        if (tool.id === ids[0] && seen.filter(id => id === ids[0]).length === 1) await gate;
        await route.continue();
    });
    try {
        let first = llm.locator(`.llma-tool-enable[data-tool-id="${ids[0]}"]`);
        await first.setChecked(!initial.get(ids[0]));
        await expect.poll(() => seen.filter(id => id === ids[0]).length).toBe(1);
        await first.setChecked(!!initial.get(ids[0]));
        await first.setChecked(!initial.get(ids[0]));
        for (let id of ids.slice(1)) await llm.locator(`.llma-tool-enable[data-tool-id="${id}"]`).setChecked(!initial.get(id));
        await expect.poll(() => seen.length).toBe(ids.length);
        expect(seen.filter(id => id === ids[0])).toHaveLength(1);
        await llm.locator('#llma-settings-close').click();
        await toolsTab(llm);
        expect(reads).toBe(0);
        await llm.screenshot({ path: testInfo.outputPath('pending-toggles.png') });
        release();
        await expect.poll(() => seen.filter(id => id === ids[0]).length).toBe(3);
        await expect.poll(async () => {
            let tools = (await api(llm, 'LLMAssistantGetTools')).tools;
            return ids.every(id => tools.find((t: any) => t.id === id)?.enabled === !initial.get(id));
        }).toBe(true);
        await llm.locator('#llma-settings-close').click();
        await toolsTab(llm);
        for (let id of ids) await expect(llm.locator(`.llma-tool-enable[data-tool-id="${id}"]`)).toHaveJSProperty('checked', !initial.get(id));
    }
    finally {
        release();
        await llm.unroute('**/API/LLMAssistantGetTools');
        await llm.unroute('**/API/LLMAssistantSaveTool');
        for (let tool of originals) await api(llm, 'LLMAssistantSaveTool', { tool, scope: tool._scope === 'shared' ? 'shared' : 'personal' });
    }
});

for (let failure of ['server', 'network']) {
    test(`${failure} failure reports the error and restores the saved tool state`, async ({ llm }) => {
        await toolsTab(llm);
        let toggle = llm.locator('.llma-tool-enable[data-tool-id="code_read"]');
        let before = await toggle.isChecked();
        await llm.route('**/API/LLMAssistantSaveTool', async route => {
            if (failure === 'network') await route.abort('failed');
            else await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: false, error: 'Test save failed' }) });
        });
        try {
            await toggle.setChecked(!before);
            await expect(llm.locator('.llma-toast')).toContainText('Could not save tool');
            await expect(llm.locator('.llma-tool-enable[data-tool-id="code_read"]')).toHaveJSProperty('checked', before);
            let tools = (await api(llm, 'LLMAssistantGetTools')).tools;
            expect(tools.find((t: any) => t.id === 'code_read').enabled).toBe(before);
        }
        finally {
            await llm.unroute('**/API/LLMAssistantSaveTool');
        }
    });
}
