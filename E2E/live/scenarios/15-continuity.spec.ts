import { test, expect, config } from '../lib/live';

// Use an invented name, no files, no tools and no persistent memories. Check the
// visible reply only so a model cannot pass by mentioning the name in reasoning.
test('a harbor master keeps the corrected ship name across two separate chats', async ({ live }) => {
    test.setTimeout(config.idleTimeoutMs + 5 * config.turnTimeoutMs + 120_000);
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
    let correction = await live.chatTurn(id, 'We have officially renamed my ship to Amber Gull. Confirm the new name in one sentence.');
    live.expectFinished(correction);
    expect(correction.visible).toMatch(/amber\s+gull/i);
    expect(correction.toolCalls).toEqual([]);
    // A different chat on the same model must not replace the first ship's identity.
    let other = await live.createChat('second harbor', { tools: false, autoEnhance: 'off' });
    expect(other).not.toBe(id);
    let visitor = await live.chatTurn(other, 'Play the harbor master. My ship is called Violet Tern. Reply with the ship name only.');
    live.expectFinished(visitor);
    expect(visitor.toolCalls).toEqual([]);
    expect(visitor.visible).toMatch(/violet\s+tern/i);
    expect(visitor.visible).not.toMatch(/silver\s+kestrel|amber\s+gull/i);
    let final = await live.chatTurn(id, 'Harbor master, what is the current name on my ship? Only give the current name.');
    live.expectFinished(final);
    expect(final.toolCalls).toEqual([]);
    for (let text of [final.visible, (await live.savedReply(id)).content]) {
        expect(text).toMatch(/amber\s+gull/i);
        expect(text).not.toMatch(/silver\s+kestrel|violet\s+tern/i);
    }
});
