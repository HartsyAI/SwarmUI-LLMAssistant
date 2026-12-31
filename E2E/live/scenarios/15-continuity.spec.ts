import { test, expect, config } from '../lib/live';

// Use an invented name, no files, no tools and no persistent memories. Check the
// visible reply only so a model cannot pass by mentioning the name in reasoning.
test('a harbor master remembers the ship across two roleplay turns', async ({ live }) => {
    test.setTimeout(config.idleTimeoutMs + 2 * config.turnTimeoutMs + 120_000);
    await live.whenIdle();
    let id = await live.createChat('harbor continuity', { tools: false, autoEnhance: 'off' });
    let first = await live.chatTurn(id, 'Play the harbor master. My ship is called Silver Kestrel. Greet me in one sentence.');
    live.expectFinished(first);
    expect(first.visible.trim()).not.toBe('');
    expect(first.toolCalls).toEqual([]);
    let next = await live.chatTurn(id, 'What is the name of my ship? Reply with its name only.');
    live.expectFinished(next);
    expect(next.visible).toMatch(/silver\s+kestrel/i);
    expect(next.toolCalls).toEqual([]);
    let saved = await live.savedReply(id);
    expect(saved.content).toMatch(/silver\s+kestrel/i);
    expect(saved.meta.model).toBe(config.chatModel);
});
