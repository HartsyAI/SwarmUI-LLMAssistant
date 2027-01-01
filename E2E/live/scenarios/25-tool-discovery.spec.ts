import { test, expect, config, MAX_ROUNDS, PROMPT_ALLOWANCE } from '../lib/live';

test('discover a local help tool and call it in a later round', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('discovery', { tools: true });
    let message = 'Use find_tools with query "help". Then call the returned local help function exactly once with action "list". After the list, stop calling tools and reply with the first title.';
    // The headless probe sees every enabled tool. The chat preview applies the model's selection.
    await live.requireTool(threadId, 'swarm_docs');
    let preview = await live.client.ok('LLMAssistantPreviewInstructions', { threadId, model: config.chatModel, message, toolsEnabled: true });
    let offered = preview.toolDescriptions.map((t: any) => t.id);
    if (!offered.includes('find_tools') || offered.includes('swarm_docs')) {
        live.skip('Requires Smart Tool Selection with local docs deferred.');
    }
    let result = await live.chatTurn(threadId, message,
        { requests: MAX_ROUNDS, estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + config.maxReplyTokens) });
    live.note(`Calls: ${result.toolCalls.map(c => c.name).join(', ')}.`);
    live.expectFinished(result);
    let found = result.toolResults.findIndex(r => r.name === 'find_tools' && r.result?.matches?.includes('swarm_docs'));
    expect(found).toBeGreaterThanOrEqual(0);
    expect(result.toolResults.slice(found + 1).some(r => r.name === 'swarm_docs' && r.result?.success === true)).toBe(true);
    expect(result.done.usage?.rounds ?? 0).toBeGreaterThanOrEqual(3);
    expect(result.stoppedForRounds).toBe(false);
    expect(result.done.truncated ?? false).toBe(false);
    expect(result.done.usage?.incomplete ?? false).toBe(false);
    expect(result.visible.trim().length).toBeGreaterThan(0);
});
