import { test, expect, config } from '../lib/live';

test('two compactions preserve the original ticket across twenty chat turns', async ({ live }) => {
    if (process.env.LLMA_LIVE_ENDURANCE !== '1') {
        live.skip('Set LLMA_LIVE_ENDURANCE=1 to run the twenty-turn test.');
    }
    test.setTimeout(config.idleTimeoutMs + 24 * config.turnTimeoutMs);
    await live.whenIdle();
    let threadId = await live.createChat('endurance', { tools: false, autoEnhance: 'off' });
    let previous = 0;
    for (let i = 1; i <= 20; i++) {
        let message = i == 1 ? 'The delivery ticket is ORCHID-742. Reply OK.'
            : i == 20 ? 'What was the original delivery ticket ID? Reply with the ID only.'
            : 'Checkpoint ' + i + ' passed. Reply only OK.';
        let reply = await live.chatTurn(threadId, message, { estimate: 5000, maxTokens: Math.min(180, config.maxReplyTokens) });
        live.expectFinished(reply);
        expect(reply.visible.trim()).not.toBe('');
        expect(reply.toolCalls).toEqual([]);
        expect(reply.frames.some(f => f.compactionFailed)).toBe(false);
        if (i == 10 || i == 18) {
            live.reserve(2, 16000);
            let result = await live.client.ok('LLMAssistantCompactThread', { threadId, model: config.chatModel }, config.turnTimeoutMs);
            expect(result.compacted).toBe(true);
            expect(result.compaction.messageCount).toBeGreaterThan(previous);
            previous = result.compaction.messageCount;
            expect(result.compaction.summary).toContain('ORCHID-742');
            live.note('Compacted through message ' + previous + ' after turn ' + i);
        }
        if (i == 20) {
            expect(reply.visible).toContain('ORCHID-742');
            expect((await live.savedReply(threadId)).content).toContain('ORCHID-742');
        }
    }
});
