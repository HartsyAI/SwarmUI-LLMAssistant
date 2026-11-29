import { test, expect, setScenarios, send, lastAssistant, turn, toolResults, api, setMode } from './fixtures';

// file_list: a model finds a file it wrote, without being told its path, through the real tool in a real chat.

test('a model lists the files it can read and finds one it wrote', async ({ llm }) => {
    let name = `shopping-list-${Date.now()}.md`;
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools as any[];
    expect(tools.find(t => t.id === 'file_list')?.name).toBe('List Files');
    await setScenarios([turn('write then look', [
        { name: 'file_write', arguments: { path: name, content: 'eggs' } },
        { name: 'file_list', arguments: {} },
        { name: 'file_list', arguments: { path: name } }
    ], 'Found it.')]);
    await setMode(llm, 'auto');
    await send(llm, 'write then look');
    await expect(lastAssistant(llm)).toContainText('Found it.');
    let results = await toolResults();
    expect(results).toHaveLength(3);
    expect(results[1].success, JSON.stringify(results[1])).toBe(true);
    let written = results[1].locations.find((l: any) => l.location === 'file_write');
    expect(written.files.map((f: any) => f.name)).toContain(name);
    expect(results[2].success).toBe(false);
    expect(results[2].error).toContain('file_read');
    // The reply says what the calls did.
    await expect(lastAssistant(llm)).toContainText(/listed files/i);
});
