import { test, expect, send, lastAssistant, setScenarios, mockRequests, clearRequests, setMode, api } from './fixtures';

test('the open composer reflects an edited assistant without switching chats', async ({ llm }) => {
    await expect(llm.locator('#llma-model-destination')).toHaveText('Local API');
    let badge = llm.locator('#llma-tool-access');
    await expect(badge).toHaveAttribute('title', /Web Search/);
    await llm.route('**/API/LLMAssistantGetAssistants', async route => {
        let response = await route.fetch();
        let body = await response.json();
        for (let assistant of body.assistants) {
            assistant._effectiveToolIds = ['swarm_docs'];
        }
        await route.fulfill({ response, json: body });
    }, { times: 1 });
    await llm.evaluate(() => (window as any).llmaLoadAssistants());
    await expect(badge).toHaveText('No external tools listed');
    await expect(badge).not.toHaveAttribute('title', /Web Search/);
    await llm.evaluate(() => (window as any).llmaLoadAssistants());
    await expect(badge).toHaveAttribute('title', /Web Search/);
});

test('a first message stays in the draft until tool access is confirmed', async ({ llm }) => {
    let draft = 'private first request';
    await setScenarios([{ match: draft, rounds: [{ text: 'No tools offered.' }] }]);
    await llm.locator('#llma-tools-toggle-btn').click();
    await expect(llm.locator('#llma-tool-access')).toHaveText('Tools off');
    await llm.route('**/API/LLMAssistantCreateThread', route => route.fulfill({
        json: { success: true, thread: { id: 'unexpected', toolsEnabled: true } }
    }), { times: 1 });
    await send(llm, draft);
    await expect(llm.locator('.llma-toast')).toContainText('Could not confirm tool access');
    await expect(llm.locator('#llma-input')).toHaveValue(draft);
    expect(await mockRequests()).toHaveLength(0);
    await llm.locator('#llma-input').press('Enter');
    await expect(lastAssistant(llm)).toContainText('No tools offered.');
    let requests = (await mockRequests()).filter(r => r.messages.at(-1)?.content === draft);
    expect(requests).toHaveLength(1);
    expect(requests[0].tools ?? []).toHaveLength(0);
});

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
    await llm.locator('.llma-inspect-tools summary').filter({ hasText: 'Tool descriptions' }).click();
    await expect(llm.locator('.llma-inspect-tools dt').filter({ hasText: 'swarm_docs' })).toHaveCount(1);
    await expect(llm.locator('.llma-inspect-tools dl').filter({ hasText: 'swarm_docs' })).toContainText(docs.function.description);
});

test('Smart Tool Selection narrows an explicit image request and restores other tools next turn', async ({ llm }) => {
    let profile = { modelId: 'mock-model', scope: 'personal' };
    let previous = (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal || {};
    try {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { ...previous, smartTools: true } });
        await llm.locator('#llma-input').fill('/generate_image quiet harbor');
        await llm.locator('#llma-instructions-btn').click();
        let preview = llm.locator('details').filter({ hasText: 'Tool descriptions sent to the model' });
        await expect(preview.locator('dt')).toContainText(['generate_image']);
        let ids = await preview.locator('dt').allTextContents();
        expect(ids).not.toContain('swarm_docs');
        expect(ids).not.toContain('web_search');
        await llm.locator('#llma-inspect-close').click();
        await setScenarios([{ match: 'quiet harbor', rounds: [{ text: 'Harbor ready.' }] },
            { match: 'Explain SwarmUI backends', rounds: [{ text: 'Backend help.' }] }]);
        await send(llm, '/generate_image quiet harbor');
        await expect(lastAssistant(llm)).toContainText('Harbor ready.');
        let body = (await mockRequests()).find(r => r.messages.at(-1)?.content === 'quiet harbor');
        expect(body.tools.map((t: any) => t.function.name)).toEqual(ids);
        expect(body.tool_choice.function.name).toBe('generate_image');
        await send(llm, 'Explain SwarmUI backends');
        await expect(lastAssistant(llm)).toContainText('Backend help.');
        let next = (await mockRequests()).find(r => r.messages.at(-1)?.content === 'Explain SwarmUI backends');
        expect(next.tools.map((t: any) => t.function.name)).toContain('swarm_docs');
    }
    finally {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: previous });
    }
});

test('a large single image tool needs no discovery round', async ({ llm }) => {
    let profile = { modelId: 'mock-model', scope: 'personal' };
    let previous = (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal || {};
    let current = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: 'default' })).assistant;
    let message = 'Use generate_image for a quiet harbor';
    try {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { ...previous, smartTools: true, contextWindow: 6144 } });
        let assistant = { ...current, enabledToolIds: ['generate_image'] };
        expect((await api(llm, 'LLMAssistantSaveAssistant', { assistant, scope: 'personal' })).success).toBe(true);
        await setScenarios([{ match: message, rounds: [{ text: 'Harbor.' }] }]);
        await send(llm, message);
        await expect(lastAssistant(llm)).toContainText('Harbor.');
        let body = (await mockRequests()).find(r => r.messages.at(-1)?.content === message);
        expect(body.tools.map((t: any) => t.function.name)).toEqual(['generate_image']);
    }
    finally {
        await api(llm, 'LLMAssistantDeleteAssistant', { assistantId: 'default', scope: 'personal' });
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: previous });
    }
});

test('discovery exposes only the matched schema next round and forgets it next turn', async ({ llm }) => {
    let profile = { modelId: 'mock-model', scope: 'personal' };
    let previous = (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal || {};
    let message = 'Which help guides can you consult?';
    try {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { ...previous, smartTools: true, contextWindow: 12288 } });
        await setScenarios([
            { match: message, rounds: [
                { toolCalls: [{ name: 'find_tools', arguments: { query: 'swarm_docs' } }] },
                { toolCalls: [{ name: 'swarm_docs', arguments: { action: 'list' } }] },
                { text: 'Checked guides.' }
            ] },
            { match: 'Thank you', rounds: [{ text: 'Welcome.' }] }
        ]);
        await send(llm, message);
        await expect(lastAssistant(llm)).toContainText('Checked guides.');
        let requests = (await mockRequests()).filter(r => r.messages.some((m: any) => m.content === message));
        let names = (r: any) => r.tools.map((t: any) => t.function.name);
        expect(names(requests[0])).toContain('find_tools');
        expect(names(requests[0])).not.toContain('swarm_docs');
        expect(names(requests[1])).toContain('swarm_docs');
        expect(names(requests[1])).not.toContain('web_search');
        expect(JSON.parse(requests[1].messages.at(-1).content).matches).toEqual(['swarm_docs']);
        expect(JSON.parse(requests[2].messages.at(-1).content).success).toBe(true);
        await send(llm, 'Thank you');
        await expect(lastAssistant(llm)).toContainText('Welcome.');
        expect(names((await mockRequests()).find(r => r.messages.at(-1)?.content === 'Thank you'))).not.toContain('swarm_docs');
    }
    finally {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: previous });
    }
});

test('a search cannot authorize a same-round write or bypass Ask on the next round', async ({ llm }) => {
    let profile = { modelId: 'mock-model', scope: 'personal' };
    let previous = (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal || {};
    let message = 'Do the requested task';
    let write = { name: 'file_write', arguments: { path: 'discovery-' + Date.now() + '.txt', content: 'test' } };
    try {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { ...previous, smartTools: true, contextWindow: 12288 } });
        await setMode(llm, 'ask');
        await setScenarios([{ match: message, rounds: [
            { toolCalls: [{ name: 'find_tools', arguments: { query: 'file_write' } }, write] },
            { toolCalls: [write] },
            { text: 'No change.' }
        ] }]);
        await send(llm, message);
        await expect(llm.locator('.llma-tool-approval')).toContainText('Allow File Write?');
        let requests = (await mockRequests()).filter(r => r.messages.some((m: any) => m.content === message));
        expect(requests).toHaveLength(2);
        expect(requests[1].messages.at(-1).content).toContain('Tool unavailable this round');
        await llm.locator('.llma-tool-approval button[data-decision="deny"]').click();
        await expect(lastAssistant(llm)).toContainText('No change.');
    }
    finally {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: previous });
    }
});

test('Smart Tool Selection previews the same reduced tools that reach the model', async ({ llm }) => {
    let profile = { modelId: 'mock-model', scope: 'personal' };
    let previous = (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal || {};
    let message = 'Explain SwarmUI backends';
    try {
        await llm.locator('#llma-settings-btn').click();
        await llm.locator('.llma-modal-tab[data-tab="models"]').click();
        await llm.locator('#llma-profile-advanced > summary').click();
        await expect(llm.locator('#llma-profile-model')).toHaveValue(profile.modelId);
        await llm.locator('#llma-profile-smartTools').check();
        await llm.locator('.llma-profile-save').click();
        await expect.poll(async () => (await api(llm, 'LLMAssistantGetContextProfile', profile)).personal?.smartTools).toBe(true);
        await llm.locator('#llma-settings-close').click();
        await llm.locator('#llma-input').fill(message);
        await llm.locator('#llma-instructions-btn').click();
        let omitted = llm.locator('details').filter({ hasText: 'Tools omitted for this request' });
        await omitted.locator('summary').click();
        await expect(omitted.getByRole('listitem').filter({ hasText: 'web_search' })).toBeVisible();
        await omitted.locator('summary').focus();
        await llm.keyboard.press('Tab');
        await expect(omitted.getByRole('list')).toBeFocused();
        await expect(omitted).toContainText('Settings > Context by model > Advanced model settings');
        let preview = llm.locator('details').filter({ hasText: 'Tool descriptions sent to the model' });
        let ids = await preview.locator('dt').allTextContents();
        expect(ids).toContain('swarm_docs');
        expect(ids).not.toContain('web_search');
        await llm.locator('#llma-inspect-close').click();
        await setScenarios([{ match: message, rounds: [{ text: 'Backend explanation.' }] }]);
        await send(llm, message);
        await expect(lastAssistant(llm)).toContainText('Backend explanation.');
        let body = (await mockRequests()).find(r => r.messages.at(-1)?.content === message);
        expect(body.tools.map((t: any) => t.function.name)).toEqual(ids);
    }
    finally {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: previous });
    }
});

test('finish a failed follow-up using the saved result without tools', async ({ llm }) => {
    await setScenarios([
        { match: 'Which guides exist?', rounds: [
            { toolCalls: [{ name: 'swarm_docs', arguments: { action: 'list' } }] },
            { error: { status: 500, message: 'Prefill failed after the lookup' } }
        ] },
        { match: 'Finish the reply using', rounds: [{ text: 'The guides are available.' }] }
    ]);
    await send(llm, 'Which guides exist?');
    let finish = llm.locator('.llma-msg-finish');
    await expect(finish).toBeVisible();
    if (process.env.LLMA_SCREENSHOTS) {
        await llm.screenshot({ path: process.env.LLMA_SCREENSHOTS + '/recover.png' });
    }
    await finish.click();
    await expect(lastAssistant(llm)).toContainText('The guides are available.');
    let recovered = (await mockRequests()).find(r => r.messages.at(-1)?.content?.startsWith('Finish the reply using'));
    expect(recovered.tools ?? []).toHaveLength(0);
    expect(recovered.messages.filter((m: any) => m.role === 'tool')).toHaveLength(1);
    await expect(finish).toHaveCount(0);
});

test('prefill failures explain tool results and retain GPU and CPU figures without replaying the request', async ({ llm }) => {
    let message = 'Prefill on cuda:0 needs 5,576.06 MiB. 4,508.26 MiB available. Free 1,067.80 MiB. CPU fallback also failed. The CPU prefill phase needs 23.44 GiB of host RAM. 9.84 GiB available.';
    await setScenarios([{ match: 'read a large document', rounds: [{ error: { status: 500, message } }] }]);
    await send(llm, 'read a large document');
    let error = llm.locator('.llma-msg-error');
    await expect(error).toContainText('Not enough memory to read this request');
    await expect(error).toContainText('Large tool results');
    await expect(error).toContainText(message);
    await expect(llm.locator('.llma-msg-compact')).toHaveCount(0);
    await expect(llm.locator('.llma-msg-retry')).toBeVisible();
    expect((await mockRequests()).filter(r => r.messages.at(-1)?.content === 'read a large document')).toHaveLength(1);
});

test('host prefill can compact and retry exactly once after a successful summary', async ({ llm }) => {
    let message = 'Prefill needs 1.35 GiB of host RAM. 911.10 MiB available.';
    let profile = { modelId: 'mock-model', scope: 'personal' };
    try {
        await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { keepRecentMessages: 1 } });
        await llm.evaluate(() => (window as any).llmaLoadSettings());
        await setScenarios([
            { match: 'first draft', rounds: [{ text: 'A short draft.' }] },
            { match: 'revise draft', rounds: [{ error: { status: 500, message } }] }
        ]);
        await llm.locator('#llma-tools-toggle-btn').click();
        await send(llm, 'first draft');
        await expect(lastAssistant(llm)).toContainText('A short draft.');
        await expect(llm.locator('#llma-stop-btn')).toBeHidden();
        await send(llm, 'revise draft');
        await expect(llm.locator('.llma-msg-error')).toContainText('Free system RAM');
        await setScenarios([
            { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: 'Draft summary.' }] },
            { match: 'revise draft', rounds: [{ text: 'Revised.' }] }
        ]);
        let retry = llm.getByRole('button', { name: 'Compact and retry', exact: true });
        await expect(retry).toBeVisible();
        if (process.env.LLMA_SCREENSHOTS) {
            await llm.screenshot({ path: process.env.LLMA_SCREENSHOTS + '/prefill.png' });
        }
        await clearRequests();
        await llm.route('**/API/LLMAssistantCompactThread', route => route.fulfill({
            json: { success: false, error: 'Insufficient memory for a summary.' }
        }), { times: 1 });
        await retry.click();
        await expect(llm.locator('.llma-toast')).toContainText('Insufficient memory for a summary.');
        expect(await mockRequests()).toHaveLength(0);
        await retry.click();
        await expect(lastAssistant(llm)).toContainText('Revised.');
        let sent = (await mockRequests()).filter(r => JSON.stringify(r.messages).includes('revise draft'));
        expect(sent).toHaveLength(1);
        expect(JSON.stringify(sent[0].messages)).toContain('Draft summary.');
        expect(JSON.stringify(sent[0].messages)).not.toContain('A short draft.');
    }
    finally {
        await api(llm, 'LLMAssistantResetContextProfile', profile);
    }
});

test('KV pressure gives a recovery hint and retains the engine figures', async ({ llm }) => {
    let message = 'A context of 11,264 tokens needs 0.7 GiB of KV cache (F16) and the device has 0.2 GiB free.';
    await setScenarios([
        { regex: 'Conversation to summarize:|Summary so far:', rounds: [{ text: 'Earlier edits.' }] },
        { match: 'earlier edit', rounds: [{ text: 'Previous image.' }] },
        { match: 'edit again', rounds: [{ error: { status: 500, message } }] }
    ]);
    // Only three messages after the failure. The chat is compactable with this profile, not the default four.
    let profile = { modelId: 'mock-model', scope: 'personal' };
    try {
        expect((await api(llm, 'LLMAssistantSaveContextProfile', { ...profile, values: { keepRecentMessages: 1 } })).success).toBe(true);
        await llm.evaluate(() => (window as any).llmaLoadSettings());
        await llm.locator('#llma-tools-toggle-btn').click();
        await send(llm, 'earlier edit');
        await expect(lastAssistant(llm)).toContainText('Previous image.');
        await expect(llm.locator('#llma-stop-btn')).toBeHidden();
        await send(llm, 'edit again');
        let error = llm.locator('.llma-msg-error');
        await expect(error).toContainText('/compact');
        await expect(error).toContainText(message);
        await llm.locator('.llma-msg-compact').click();
        await expect(llm.locator('.llma-compaction-text')).toContainText('Earlier edits.');
        await expect(llm.locator('.llma-msg-compact')).toHaveCount(0);
        await expect(llm.locator('.llma-msg-retry')).toBeVisible();
        expect((await mockRequests()).filter(r => r.messages.at(-1)?.content === 'edit again')).toHaveLength(1);
    }
    finally {
        await api(llm, 'LLMAssistantResetContextProfile', profile);
    }
});

test('non-streaming voice returns enabled device actions while interactive chat stays in Ask', async ({ llm }) => {
    let tools = (await api(llm, 'LLMAssistantGetTools')).tools;
    let volume = tools.find((tool: any) => tool.id === 'set_volume');
    expect(volume).toBeDefined();
    try {
        let saved = await api(llm, 'LLMAssistantSaveTool', { tool: { ...volume, enabled: true }, scope: 'shared' });
        expect(saved.success).toBe(true);
        let action = { name: 'set_volume', arguments: { level: 42 } };
        await setScenarios([{ match: 'voice check', rounds: [{ toolCalls: [action] }, { text: 'Done.' }] }]);
        let response = await api(llm, 'LLMAssistantVoiceTurn', { message: 'voice check', model: 'mock-model', assistantId: 'default' });
        expect(response.toolCalls).toEqual([action]);
        await expect(llm.locator('#llma-approval-ask')).toBeChecked();
    }
    finally {
        await api(llm, 'LLMAssistantSaveTool', { tool: volume, scope: 'shared' });
    }
});
