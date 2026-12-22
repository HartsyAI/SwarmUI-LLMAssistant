import { test, expect, send, lastAssistant } from './fixtures';

for (let outcome of ['success', 'failure', 'skipped', 'cancel'] as const) {
    test(`automatic shortening status advances on ${outcome}`, async ({ llm }) => {
        let socket: import('@playwright/test').WebSocketRoute | undefined;
        await llm.routeWebSocket(/LLMAssistantSendMessageWS/, ws => {
            socket = ws;
            ws.onMessage(() => ws.send(JSON.stringify({ compacting: true })));
        });
        await send(llm, `shortening status ${outcome}`);
        let status = lastAssistant(llm).locator('.llma-load-status-text');
        await expect(status).toHaveText('Shortening the chat so the reply fits…');
        expect(socket).toBeTruthy();
        if (outcome == 'success') {
            socket!.send(JSON.stringify({ compaction: { upToMessageId: 'test-anchor', summary: 'summary', messageCount: 1 } }));
            await expect(status).toHaveText('Processing prompt');
        }
        else if (outcome == 'failure') {
            socket!.send(JSON.stringify({ compactionFailed: 'test failure' }));
            await expect(status).toHaveText('Processing prompt');
        }
        else if (outcome == 'skipped') {
            socket!.send(JSON.stringify({ compactionSkipped: true }));
            await expect(status).toHaveText('Processing prompt');
        }
        await llm.locator('#llma-stop-btn').click();
        await expect(llm.locator('#llma-send-btn')).toBeVisible();
        await expect(status).toHaveCount(0);
    });
}
