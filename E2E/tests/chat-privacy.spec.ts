import { test, expect, send, lastAssistant, setScenarios, mockRequests, setMode } from './fixtures';

test('new chats start in Ask and identify external tools even before a call', async ({ llm }) => {
    let badge = llm.locator('#llma-tool-access');
    await expect(badge).toContainText('External tools');
    await expect(badge).toHaveAttribute('title', /Web Search/);
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(badge).toHaveText('Tools off');
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(badge).toContainText('External tools');
    await setMode(llm, 'auto');
    await llm.evaluate(() => (window as any).llmaStartChatWithAssistant('default'));
    await expect(llm.locator('#llma-approval-ask')).toBeChecked();
    await setScenarios([{ match: 'search test', rounds: [
        { toolCalls: [{ name: 'web_search', arguments: { query: '' } }] }, { text: 'Skipped.' }
    ] }]);
    await send(llm, 'search test');
    let row = llm.locator('.llma-tool-approval');
    await expect(row).toContainText('Web Search');
    await row.locator('button[data-decision="deny"]').click();
    await expect(lastAssistant(llm)).toContainText('Skipped.');
});

test('model images stay inert in streaming Markdown, HTML and reasoning', async ({ llm }) => {
    let attempts: string[] = [];
    await llm.route('https://example.invalid/**', route => {
        attempts.push(route.request().url());
        return route.abort();
    });
    let reply = '<think>![thought](https://example.invalid/one)</think>![sample](https://example.invalid/two)\n\n<img src="https://example.invalid/three">\n\nDone.';
    await setScenarios([{ match: 'show sample', rounds: [{ text: reply, chunkDelayMs: 5 }] }]);
    await send(llm, 'show sample');
    await expect(lastAssistant(llm)).toContainText('Done.');
    let link = lastAssistant(llm).locator('a[href="https://example.invalid/two"]');
    await expect(link).toContainText('example.invalid');
    await expect(link).toHaveAttribute('rel', /noreferrer/);
    await expect(lastAssistant(llm).locator('img[src*="example.invalid"]')).toHaveCount(0);
    expect(attempts).toEqual([]);
    let html = await llm.evaluate(() => (window as any).llmaRenderMarkdown('![local](View/local/raw/a.png)'));
    expect(html).toContain('src="View/local/raw/a.png"');
});

test('the first request offers docs as a short definition without any tool result', async ({ llm }) => {
    await setScenarios([{ match: 'quiet lake', rounds: [{ text: 'Still water.' }] }]);
    await send(llm, 'quiet lake');
    await expect(lastAssistant(llm)).toContainText('Still water.');
    let body = (await mockRequests()).find(r => r.messages?.some((m: any) => m.content === 'quiet lake'));
    let docs = body.tools.find((t: any) => t.function.name === 'swarm_docs');
    expect(docs.function.description).toContain('For SwarmUI help');
    expect(body.messages.some((m: any) => m.role === 'tool')).toBe(false);
    await llm.locator('#llma-instructions-btn').click();
    await llm.locator('.llma-inspect-tools summary').click();
    await expect(llm.locator('.llma-inspect-tools dt').filter({ hasText: 'swarm_docs' })).toHaveCount(1);
    await expect(llm.locator('.llma-inspect-tools dl')).toContainText(docs.function.description);
});

test('KV pressure gives a recovery hint and retains the engine figures', async ({ llm }) => {
    let message = 'A context of 11,264 tokens needs 0.7 GiB of KV cache (F16) and the device has 0.2 GiB free.';
    await setScenarios([
        { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: 'Earlier edits.' }] },
        { match: 'earlier edit', rounds: [{ text: 'Previous image.' }] },
        { match: 'edit again', rounds: [{ error: { status: 500, message } }] }
    ]);
    await llm.locator('#llma-tools-toggle-btn').click();
    for (let i = 0; i < 3; i++) {
        await send(llm, 'earlier edit ' + i);
        await expect(lastAssistant(llm)).toContainText('Previous image.');
        await expect(llm.locator('#llma-stop-btn')).toBeHidden();
    }
    await send(llm, 'edit again');
    let error = llm.locator('.llma-msg-error');
    await expect(error).toContainText('/compact');
    await expect(error).toContainText(message);
    await llm.locator('.llma-msg-compact').click();
    await expect(llm.locator('.llma-compaction-text')).toContainText('Earlier edits.');
    expect((await mockRequests()).filter(r => r.messages.at(-1)?.content === 'edit again')).toHaveLength(1);
});
