import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';
import { test, expect, config, MAX_ROUNDS, PROMPT_ALLOWANCE, roughTokens, speed, thinkingOf } from '../lib/live';
import type { Approval, TurnResult } from '../lib/live';
import { unloadOwnChatModel } from '../lib/server';
import { readState } from '../lib/state';

// The model as a daily coding assistant, end to end through the extension's own routes, in the order a working session uses it: the model is
// listed and loads, a plain reply streams, thinking comes apart from the answer, a coding task takes several tool calls with their results fed
// back, a long pasted file is answered with timing, an image is asked about, a reply is stopped, a new chat starts clean, and the model unloads.
// Each step is its own test, so the report has one line per step; a step that cannot run here is skipped with the reason. Written for
// Qwen4-35B-A3B on the local engine (see docs/QWEN4-E2E.md), but any chat model the suite accepts can run it.

/** Room for a thinking reply: Qwen4 reasons for hundreds to thousands of tokens before it answers. */
const THINKING_REPLY = 4096;
/** The long-context step's prompt, about 20,000 tokens of code at four characters a token. */
const LONG_PROMPT_CHARS = 80_000;
const NEEDLE = 7319;

const here = path.dirname(fileURLToPath(import.meta.url));

/** A note with the step's timing and rate, and the usage it reported. */
function timingNote(result: TurnResult): string {
    return `${result.seconds.toFixed(1)}s, ${speed(result)}, usage ${JSON.stringify(result.done?.usage ?? 'not reported')}.`;
}

test('1. the model is listed', async ({ live }) => {
    let info = await live.modelInfo();
    expect(info, `${config.chatModel} is in the model list`).not.toBeNull();
    let meta = info.metadata ?? {};
    live.note(`Provider ${info.provider}, family ${info.family ?? 'not listed'}, context ${info.context_length ?? 'not listed'}, quantization ${info.quantization ?? 'not listed'}, `
        + `vision ${meta.vision ?? 'no'}, loaded ${info.is_loaded === true}${meta.placement ? ` (${meta.placement})` : ''}, devices ${meta.devices ?? 'not listed'}, `
        + `engine ${meta.engine ?? 'not listed'}.`);
    if (config.expectEngine) {
        expect(String(meta.engine ?? ''), `the engine is the pinned build (LLMA_LIVE_EXPECT_ENGINE=${config.expectEngine})`).toContain(config.expectEngine);
    }
});

test('2. a plain reply streams, and the model is then loaded', async ({ live }) => {
    await live.whenIdle();
    let before = (await live.modelInfo())?.is_loaded === true;
    let threadId = await live.createChat('plain', { tools: false });
    let result = await live.chatTurn(threadId, 'In two short sentences, say what a unit test is for.', { maxTokens: 300 });
    live.expectFinished(result);
    expect(result.chunks, 'the reply came in pieces').toBeGreaterThan(1);
    expect(result.visible.length, 'visible text').toBeGreaterThan(0);
    let after = await live.modelInfo();
    live.note(`${before ? 'Already loaded before the step' : `Loaded by this step: the first text came ${result.firstChunkSeconds?.toFixed(1)}s after sending, the load included`}. `
        + `Now loaded ${after?.is_loaded === true}${after?.metadata?.placement ? ` as ${after.metadata.placement} (${after.metadata.placement_reason ?? ''})` : ''}.`);
    if (after?.provider === 'hartsy-local' && String(after.id).toLowerCase().endsWith('.gguf') && String(after.metadata?.device ?? '').startsWith('cuda')) {
        expect(after.is_loaded, 'the local engine lists the model as loaded').toBe(true);
    }
});

test('3. thinking streams apart from the answer', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('thinking', { tools: false });
    let result = await live.chatTurn(threadId, 'A train leaves at 14:05 and arrives at 16:50. How long is the trip? Answer in one line.',
        { thinking: true, maxTokens: THINKING_REPLY, timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(result);
    let reasoning = thinkingOf(result.text);
    live.note(`Reasoning ${reasoning.length} characters, answer: "${result.visible.slice(0, 160)}". ${timingNote(result)}`);
    expect(reasoning.length, 'the reasoning streamed inside a think block').toBeGreaterThan(0);
    expect(result.visible.length, 'an answer after the reasoning').toBeGreaterThan(0);
    expect(result.visible, 'no think tag in the answer').not.toContain('<think>');
    expect(result.done.stopReason ?? null, 'the answer was not cut off').not.toBe('length');
    expect(result.visible, 'the answer is 2 h 45 min').toMatch(/2\s*(h|hours?)\W*(and\s*)?45|2:45|165\s*min/i);
});

test('4. a coding task takes two or more tool calls, each result fed back', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('coding agent', { tools: true });
    // Code mode brings the workspace tools when they are switched on (Settings > Tools); otherwise SwarmUI's docs tool stands in.
    let codeMode = await live.client.call('LLMAssistantSetThreadMode', { threadId, mode: 'code' });
    let offered = await live.offeredTools(threadId);
    live.refuseUnaskedMcp(offered);
    let code = codeMode?.success !== false && offered.includes('code_write') && offered.includes('code_read');
    let file = `llma_live_${live.runId}.py`;
    let approve = (approval: Approval): 'allow' | 'deny' => {
        if (['code_read', 'code_glob', 'code_grep'].includes(approval.name)) {
            return 'allow';
        }
        // The one file this step asks for, in the chat's own workspace; anything else is denied.
        return approval.name === 'code_write' && approval.arguments?.path === file ? 'allow' : 'deny';
    };
    let task = code
        ? `Use your workspace tools, one step at a time. First create the file ${file} containing exactly this Python code:\n\ndef add(a, b):\n    return a + b\n\n`
            + `Then read ${file} back with the read tool, and tell me in one sentence how many lines it has.`
        : 'Use the swarm_docs tool, one step at a time: first call it with action "list", then call it with action "read" for one of the listed documents, '
            + 'then tell me that document\'s first heading in one sentence.';
    if (!code) {
        if (!offered.includes('swarm_docs')) {
            live.skip('Neither the code tools (code_write, code_read) nor swarm_docs are offered to this chat; switch them on in Settings > Tools.');
        }
        live.note('The code tools are not offered (switch code_write and code_read on in Settings > Tools to use them), so swarm_docs stands in.');
    }
    let result: TurnResult;
    try {
        result = await live.chatTurn(threadId, task, {
            maxTokens: 2048, approve, requests: MAX_ROUNDS, estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 2048), timeoutMs: config.turnTimeoutMs * 2
        });
        live.note(`Calls: ${result.toolCalls.map(c => `${c.name}(${JSON.stringify(c.arguments).slice(0, 120)})`).join(', ') || 'none'}. `
            + `Approvals: ${result.approvals.map(a => `${a.name} ${a.decision}`).join(', ') || 'none'}. Answer: "${result.visible.slice(0, 200)}". ${timingNote(result)}`);
        live.expectFinished(result);
        expect(result.toolCalls.length, 'two or more tool calls').toBeGreaterThanOrEqual(2);
        expect(result.toolResults.length, 'a result for each call').toBeGreaterThanOrEqual(2);
        expect(result.done.usage?.rounds ?? 0, 'the model answered after the results').toBeGreaterThan(2);
        expect(result.stoppedForRounds, 'the turn ended on its own').toBe(false);
        expect(result.visible.length, 'a final answer').toBeGreaterThan(0);
        if (code) {
            expect(result.toolCalls.map(c => c.name), 'it wrote and then read the file').toEqual(expect.arrayContaining(['code_write', 'code_read']));
            let written = await live.client.call('LLMAssistantReadWorkspaceFile', { threadId, path: file });
            expect(String(written.content ?? ''), 'the file holds the function').toContain('def add');
            expect(result.visible, 'the answer counts two lines').toMatch(/\b(2|two)\b/i);
        }
        else {
            expect(result.toolCalls.filter(c => c.name === 'swarm_docs').map(c => c.arguments?.action), 'list, then read').toEqual(expect.arrayContaining(['list', 'read']));
        }
    }
    finally {
        if (code) {
            // The file goes as it came: the chat's change record deletes what the assistant created.
            let reverted = await live.client.call('LLMAssistantRevertWorkspaceChange', { threadId, path: file }).catch((error: Error) => ({ error: error.message }));
            live.note(`Revert of ${file}: ${JSON.stringify(reverted).slice(0, 200)}.`);
            if (!String(reverted?.error ?? '').includes('nothing to put back')) {
                expect.soft(reverted?.success, `the file was put back (else ${file} may remain in the chat's workspace)`).toBe(true);
            }
        }
    }
});

/** About <paramref name="chars"/> characters of this repository's own source, with one line in the middle that the question asks about. */
function pastedCode(chars: number): string {
    let root = path.resolve(here, '..', '..', '..');
    let files = ['Services', 'WebAPI', 'Backends', 'LLMs'].flatMap(dir => fs.existsSync(path.join(root, dir))
        ? fs.readdirSync(path.join(root, dir)).filter(f => f.endsWith('.cs')).sort().map(f => path.join(root, dir, f)) : []);
    let parts: string[] = [];
    let total = 0;
    let needlePlaced = false;
    for (let file of files) {
        if (total >= chars) {
            break;
        }
        let text = fs.readFileSync(file, 'utf8').slice(0, chars - total);
        parts.push(`// ===== ${path.relative(root, file).replace(/\\/g, '/')} =====\n${text}`);
        total += text.length;
        if (!needlePlaced && total >= chars / 2) {
            parts.push(`// ===== Settings/RetryPolicy.cs =====\npublic static class RetryPolicy\n{\n    public const int MaxBackoffMilliseconds = ${NEEDLE};\n}\n`);
            needlePlaced = true;
        }
    }
    return parts.join('\n\n');
}

test('5. a long pasted file (about 20k tokens) is answered, with timing', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('long context', { tools: false });
    let code = pastedCode(LONG_PROMPT_CHARS);
    let message = `Here is part of a C# codebase.\n\n\`\`\`csharp\n${code}\n\`\`\`\n\nWhat is the value of RetryPolicy.MaxBackoffMilliseconds? Reply with the number only.`;
    let result = await live.chatTurn(threadId, message, { maxTokens: 64, estimate: roughTokens(message) + PROMPT_ALLOWANCE.plain + 64, timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(result);
    let prompt = result.done?.usage?.promptTokens ?? 0;
    let prefill = prompt > 0 && result.firstChunkSeconds ? `, about ${(prompt / result.firstChunkSeconds).toFixed(0)} prompt tokens/s to the first text` : '';
    live.note(`${message.length} characters sent, ${prompt} prompt tokens${prefill}. Answer: "${result.visible.slice(0, 80)}". ${timingNote(result)}`);
    expect(prompt, 'the prompt is about 20k tokens').toBeGreaterThan(15_000);
    expect(result.visible, 'the value from the middle of the file').toContain(String(NEEDLE));
});

/** A follow-up turn reuses the conversation when its time to the first output is at most this share of the first turn's (or {@link REUSE_FLOOR_S}, whichever is
 * larger). Measured on the box with the engine that keeps a conversation's state (#1786): a ~31k-token chat took about 75 s to its first text, its follow-up 0.38 s. */
const REUSE_SHARE = 0.1;
const REUSE_FLOOR_S = 5;

test('5b. follow-up turns of the long chat, one with a tool round, reuse its prefix', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('prefix reuse', { tools: true });
    let offered = await live.offeredTools(threadId);
    live.refuseUnaskedMcp(offered);
    if (!offered.includes('swarm_docs')) {
        live.skip('swarm_docs is not offered to this chat, and turn 3 needs a tool round (Settings > Tools).');
    }
    let engine = (await live.modelInfo())?.metadata?.engine ?? 'not listed';
    let code = pastedCode(LONG_PROMPT_CHARS);
    let first = await live.chatTurn(threadId, `Here is part of a C# codebase.\n\n\`\`\`csharp\n${code}\n\`\`\`\n\nWhat is the value of RetryPolicy.MaxBackoffMilliseconds? Reply with the number only, and call no tool.`,
        { maxTokens: 64, requests: MAX_ROUNDS, estimate: roughTokens(code) + PROMPT_ALLOWANCE.tools + 128, timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(first);
    let second = await live.chatTurn(threadId, 'Which class holds that constant? Reply with the class name only, and call no tool.',
        { maxTokens: 64, requests: MAX_ROUNDS, estimate: roughTokens(code) + PROMPT_ALLOWANCE.tools + 256, timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(second);
    // Not forced: the engine writes a forced tool into the system turn, which changes the start of the prompt (and so this turn would reuse nothing by design).
    let third = await live.chatTurn(threadId, 'Call the swarm_docs tool with action "list", then tell me in one sentence how many documents there are.',
        { maxTokens: 512, requests: MAX_ROUNDS, estimate: MAX_ROUNDS * (roughTokens(code) + PROMPT_ALLOWANCE.tools + 512), timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(third);
    let line = (name: string, r: TurnResult) => `${name}: ${r.done?.usage?.promptTokens ?? '?'} prompt tokens (${r.done?.usage?.cachedTokens ?? 0} reused), `
        + `${r.done?.usage?.rounds ?? 1} round(s), first output after ${r.firstChunkSeconds?.toFixed(2)}s, whole turn ${r.seconds.toFixed(1)}s`;
    live.note(`Engine ${engine}. ${line('Turn 1', first)}. ${line('Turn 2', second)}. ${line('Turn 3', third)}.`);
    expect(first.visible, 'turn 1 answers from the middle of the file').toContain(String(NEEDLE));
    expect(second.visible, 'turn 2 names the class').toContain('RetryPolicy');
    expect(third.toolCalls.map(c => c.name), 'turn 3 made its tool round').toContain('swarm_docs');
    let bound = Math.max(REUSE_FLOOR_S, REUSE_SHARE * (first.firstChunkSeconds ?? 0));
    let reused = (r: TurnResult) => (r.firstChunkSeconds ?? Infinity) <= bound;
    if (!config.expectPrefixReuse && !reused(second) && !reused(third)) {
        live.skip(`Engine ${engine} reused nothing (turn 2 ${second.firstChunkSeconds?.toFixed(1)}s, turn 3 ${third.firstChunkSeconds?.toFixed(1)}s to the first output, against `
            + `${first.firstChunkSeconds?.toFixed(1)}s for turn 1): it keeps no conversation state for this model. With an engine that does (HartsyInference #1786 and later), `
            + 'set LLMA_LIVE_EXPECT_PREFIX_REUSE=1 so this fails instead.');
    }
    expect(second.firstChunkSeconds, `turn 2 reaches its first output within ${bound.toFixed(1)}s (${REUSE_SHARE * 100}% of turn 1's, or ${REUSE_FLOOR_S}s)`).toBeLessThanOrEqual(bound);
    expect(third.firstChunkSeconds, `turn 3 reaches its first output within ${bound.toFixed(1)}s`).toBeLessThanOrEqual(bound);
});

/** A 64 x 64 PNG, red on the left half and blue on the right. */
function twoColourPng(): Buffer {
    let size = 64;
    let rows: Buffer[] = [];
    for (let y = 0; y < size; y++) {
        let row = Buffer.alloc(1 + size * 3);
        for (let x = 0; x < size; x++) {
            row.set(x < size / 2 ? [220, 20, 20] : [20, 40, 220], 1 + x * 3);
        }
        rows.push(row);
    }
    let crcTable = Array.from({ length: 256 }, (_, n) => {
        let c = n;
        for (let k = 0; k < 8; k++) {
            c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
        }
        return c >>> 0;
    });
    let crc = (data: Buffer) => {
        let c = 0xffffffff;
        for (let byte of data) {
            c = crcTable[(c ^ byte) & 0xff] ^ (c >>> 8);
        }
        return (c ^ 0xffffffff) >>> 0;
    };
    let chunk = (type: string, data: Buffer) => {
        let body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
        let length = Buffer.alloc(4);
        length.writeUInt32BE(data.length);
        let check = Buffer.alloc(4);
        check.writeUInt32BE(crc(body));
        return Buffer.concat([length, body, check]);
    };
    let header = Buffer.alloc(13);
    header.writeUInt32BE(size, 0);
    header.writeUInt32BE(size, 4);
    header.set([8, 2, 0, 0, 0], 8);
    return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', header), chunk('IDAT', zlib.deflateSync(Buffer.concat(rows))), chunk('IEND', Buffer.alloc(0))]);
}

test('6. an image question is answered', async ({ live }) => {
    let info = await live.modelInfo();
    if (info?.metadata?.vision !== 'true') {
        live.skip(`${config.chatModel} is not listed as taking images (for Qwen4 the mmproj-*.gguf must sit in the model's folder).`);
    }
    await live.whenIdle();
    // Tools stay on, as in a coding chat: a model whose image route takes none gets the question without them.
    let threadId = await live.createChat('image', { tools: true });
    let messageId = `live-${live.runId}-image`;
    let upload = await live.client.ok('LLMAssistantUploadChatImage', { threadId, messageId, imageData: `data:image/png;base64,${twoColourPng().toString('base64')}` });
    let result = await live.chatTurn(threadId, 'What two colours does this image show, and which is on the left? Answer in one sentence.',
        { maxTokens: 300, media: [{ url: upload.url, mediaType: upload.mediaType }], userMessageId: messageId, requests: MAX_ROUNDS, estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 1500) });
    live.note(`Answer: "${result.visible.slice(0, 200)}". Calls: ${result.toolCalls.map(c => c.name).join(', ') || 'none'}. ${timingNote(result)}`);
    live.expectFinished(result);
    expect(result.visible.toLowerCase(), 'it names red').toContain('red');
    expect(result.visible.toLowerCase(), 'it names blue').toContain('blue');
});

test('7. Stop ends a streaming reply soon after', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('stop', { tools: false });
    let stoppedAt = 0;
    let stopReply: any = null;
    let result = await live.chatTurn(threadId, 'Write a long Python module with twenty small, documented utility functions.', {
        maxTokens: 4000,
        onChunk: async count => {
            if (count === 20) {
                stoppedAt = Date.now();
                stopReply = await live.stop(threadId);
            }
        }
    });
    expect(stoppedAt, 'the reply had at least 20 chunks').toBeGreaterThan(0);
    let endedAfter = (Date.now() - stoppedAt) / 1000;
    live.note(`Ended ${endedAfter.toFixed(1)}s after Stop, ${result.chunks} chunks, stopReason ${result.done?.stopReason ?? 'none'}.`);
    expect(stopReply?.cancelled, 'the stop found the reply').toBe(true);
    expect(result.errors).toEqual([]);
    expect(result.done?.stopReason, 'the turn ended as stopped').toBe('cancelled');
    expect(endedAfter, 'it ended soon after').toBeLessThan(15);
    let saved = await live.savedReply(threadId);
    expect(saved?.rawContent?.length ?? 0, 'the partial reply was saved').toBeGreaterThan(0);
});

test('8. a new chat right after answers on its own, with nothing of the others', async ({ live }) => {
    await live.whenIdle();
    let threadId = await live.createChat('fresh', { tools: false });
    let result = await live.chatTurn(threadId, 'What is 17 + 25? Reply with the number only.', { maxTokens: 64 });
    live.note(`Answer: "${result.visible}". ${timingNote(result)}`);
    live.expectFinished(result);
    expect(result.visible, 'the sum').toContain('42');
    // Words only the earlier chats used: a reply that carries them came from stale state.
    expect(result.visible.toLowerCase(), 'nothing of the earlier chats').not.toMatch(/retrypolicy|lighthouse|utility|train|red|blue/);
    let saved = (await live.client.ok('LLMAssistantGetThread', { threadId })).thread.messages ?? [];
    expect(saved.filter((m: any) => m.role === 'user').length, 'the chat holds only its own message').toBe(1);
});

test('9. the model unloads', async ({ live }) => {
    let state = readState();
    if (!state?.usedLlm) {
        live.skip('No step used the model, so there is nothing of this run to unload.');
    }
    let done = await unloadOwnChatModel(live.client);
    live.note(done ?? 'Nothing was loaded.');
    if (!done?.startsWith('Unloaded')) {
        live.skip(`Not unloaded here: ${done ?? 'nothing was loaded'}`);
    }
    let info = await live.modelInfo();
    expect(info?.is_loaded, 'the model is listed as not loaded').not.toBe(true);
});
