import { test, expect, config, MAX_ROUNDS, PROMPT_ALLOWANCE } from '../lib/live';
import type { Approval, TurnResult } from '../lib/live';

// The model as a coding agent against the code tools, end to end through the extension's own routes: a read-then-edit
// task lands in the change journal, a plan uses the task list and a shell command, malformed calls are survived, plan
// mode refuses writes, a long coding chat keeps its task list and touched files across a summary, and a model that
// cannot call tools is never handed Auto or Plan. Written for small local models, so every assertion is on what the
// tools did, never on the wording of the answer. Skips with the reason when the code tools, a workspace or a second
// model are not there.

/** The code tools a chat in code mode offers when they are switched on (Settings > Tools). */

/** Approvals for a coding turn: reads and the task list run unasked, a write of one named file is allowed, everything else is denied. */
function codeApprovals(allowedWrites: string[] = []) {
    let approvedScript = '';
    return (approval: Approval): 'allow' | 'deny' => {
        if (['code_read', 'code_glob', 'code_grep', 'code_todo'].includes(approval.name)) {
            return 'allow';
        }
        let args = approval.arguments ?? {};
        if (allowedWrites.includes(args.path) && ['code_write', 'code_edit'].includes(approval.name)) {
            if (args.path.endsWith('.py')) {
                if (approval.name === 'code_write' && !args.overwrite && typeof args.content === 'string' && args.content.trim() === 'print(sum(range(1, 11)))') {
                    approvedScript = args.path;
                    return 'allow';
                }
                return 'deny';
            }
            return 'allow';
        }
        if (approval.name === 'code_bash' && !args.workingDirectory && allowedWrites.some(path =>
            path === approvedScript && /^live-sum-[a-z0-9]+\.py$/.test(path) && ['python', 'python3'].some(python => args.command === `${python} -I -S ${path}`))) {
            return 'allow';
        }
        return 'deny';
    };
}

/** A chat in code mode with the code tools offered, or a skip with the reason. Returns the thread id. */
async function codeChat(live: import('../lib/live').Live, label: string, required: string[]): Promise<string> {
    let threadId = await live.createChat(label, { tools: true, code: true });
    let offered = await live.offeredTools(threadId);
    live.refuseUnaskedMcp(offered);
    let missing = required.filter(tool => !offered.includes(tool));
    if (missing.length) {
        live.skip(`Enable these tools under Settings > Tools before running ${label}: ${missing.join(', ')}.`);
    }
    return threadId;
}

/** The calls a turn made, as "name" strings in order. */
function callNames(result: TurnResult): string[] {
    return result.toolCalls.map(c => c.name);
}

/** A tool result's text, whichever field the frame put it in. */
function resultText(result: any): string {
    let inner = result?.result ?? result;
    return typeof inner === 'string' ? inner : JSON.stringify(inner ?? '');
}

test('100. a read-then-edit task lands in the workspace and the change journal', async ({ live }) => {
    await live.whenIdle();
    let threadId = await codeChat(live, 'code read-edit', ['code_read', 'code_write']);
    let file = `live-edit-${live.runId}.js`;
    try {
        // Turn 1: the fixture file, created through the tools like any other file.
        let made = await live.chatTurn(threadId,
            `Create a file named ${file} in the workspace containing exactly this JavaScript and nothing else:\n\nfunction greet(name) { return 'Hello, ' + name; }\n`,
            { maxTokens: 1024, requests: MAX_ROUNDS, approve: codeApprovals([file]), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 1024), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(made);
        expect(made.approvals.some(a => a.name === 'code_write' && a.arguments.path === file && a.decision === 'allow')).toBe(true);
        expect(callNames(made), 'it wrote the fixture').toContain('code_write');
        let written = await live.client.ok('LLMAssistantReadWorkspaceFile', { threadId, path: file });
        expect(String(written.content ?? ''), 'the fixture holds the function').toContain('Hello, ');

        // Turn 2: a one-line change, asked for as read-then-edit.
        let edited = await live.chatTurn(threadId,
            `First use code_read on ${file}. Then use code_edit on that file to replace the exact text Hello with Hi. Keep the comma, space and all other characters unchanged. Check that the edit succeeded before answering.`,
            { maxTokens: 1024, requests: MAX_ROUNDS, approve: codeApprovals([file]), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 2048), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(edited);
        let names = callNames(edited);
        live.note(`Calls: ${names.join(', ')}. Answer: "${edited.visible.slice(0, 160)}".`);
        let read = names.indexOf('code_read');
        expect(read, 'the model read the saved file').toBeGreaterThanOrEqual(0);
        expect(names.findIndex(n => n === 'code_edit' || n === 'code_write'), 'the model read before writing').toBeGreaterThan(read);
        expect(edited.approvals.some(a => ['code_edit', 'code_write'].includes(a.name) && a.arguments.path === file && a.decision === 'allow')).toBe(true);
        expect(edited.toolResults.some(r => ['code_edit', 'code_write'].includes(r.name) && r.result?.success === true)).toBe(true);
        let after = await live.client.ok('LLMAssistantReadWorkspaceFile', { threadId, path: file });
        expect(String(after.content ?? ''), 'the file now greets with Hi').toContain('Hi, ');
        expect(String(after.content ?? ''), 'the old greeting is gone').not.toContain('Hello, ');
        let change = await live.client.ok('LLMAssistantGetWorkspaceChange', { threadId, path: file });
        expect(String(change.change?.diff ?? ''), 'the change journal has a diff for it').not.toBe('');
    }
    finally {
        let reverted = await live.client.call('LLMAssistantRevertWorkspaceChange', { threadId }).catch((error: Error) => ({ error: error.message }));
        live.note(`Revert: ${JSON.stringify(reverted).slice(0, 200)}.`);
    }
});

test('110. a multi-step task uses the task list and verifies with a shell command', async ({ live }) => {
    await live.whenIdle();
    let threadId = await codeChat(live, 'code todo bash', ['code_todo', 'code_write', 'code_bash']);
    let script = `live-sum-${live.runId}.py`;
    try {
        let result = await live.chatTurn(threadId,
            `Plan this with the task list tool first: two tasks, "write the script" then "run it". Then write a Python file named ${script} containing exactly print(sum(range(1, 11))) and no other code, `
            + `and run exactly python -I -S ${script} (or python3 -I -S ${script}) with the shell tool to check it prints 55. Tell me the output in one sentence.`,
            { maxTokens: 2048, requests: MAX_ROUNDS, approve: codeApprovals([script]), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 2048), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(result);
        let names = callNames(result);
        live.note(`Calls: ${names.join(', ')}. Approvals: ${result.approvals.map(a => `${a.name} ${a.decision}`).join(', ') || 'none'}. Answer: "${result.visible.slice(0, 200)}".`);
        expect(names, 'it planned with the task list').toContain('code_todo');
        expect(names, 'it wrote the script').toContain('code_write');
        expect(names, 'it verified with the shell').toContain('code_bash');
        expect(result.toolResults.some(r => r.name === 'code_bash' && r.result?.exitCode === 0 && r.result?.stdout?.trim() === '55'), 'the shell printed 55').toBe(true);
        let todos = (await live.client.ok('LLMAssistantGetThread', { threadId })).thread?.todos ?? [];
        live.note(`Task list now: ${JSON.stringify(todos).slice(0, 300)}.`);
        let scriptFile = await live.client.call('LLMAssistantReadWorkspaceFile', { threadId, path: script });
        expect(String(scriptFile.content ?? ''), 'the script exists').toContain('sum');
    }
    finally {
        await live.client.call('LLMAssistantRevertWorkspaceChange', { threadId }).catch(() => { });
    }
});

test('120. malformed tool calls are answered with an error, never a crash', async ({ live }) => {
    await live.whenIdle();
    let threadId = await codeChat(live, 'code malformed', ['code_glob', 'code_read']);
    let result = await live.chatTurn(threadId,
        `Use the workspace tools to look around: list the files, read the instructions file if there is one, and tell me in one sentence what kind of project this is. `
        + `If a tool call fails or its arguments are rejected, read the error and call the tool again with corrected arguments.`,
        { maxTokens: 1024, requests: MAX_ROUNDS, approve: codeApprovals(), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 1024), timeoutMs: config.turnTimeoutMs * 2 });
    live.expectFinished(result);
    // The rate is a finding for PROVIDER-NOTES, not an assertion: what must hold is that a bad call became an error result
    // the model could see, and the turn still ended.
    let badJson = result.toolResults.filter(r => /not valid JSON/i.test(resultText(r))).length;
    let refused = result.toolResults.filter(r => /Plan mode|denied|not allowed|requires approval/i.test(resultText(r))).length;
    live.note(`${result.toolCalls.length} calls, ${result.toolResults.length} results: ${badJson} with arguments that did not parse, ${refused} refused. `
        + `Answer: "${result.visible.slice(0, 160)}".`);
    expect(result.stoppedForRounds, 'the turn ended on its own').toBe(false);
    expect(result.visible.length, 'a final answer').toBeGreaterThan(0);
});

test('130. plan mode refuses writes; ask mode runs them', async ({ live }) => {
    await live.whenIdle();
    let threadId = await codeChat(live, 'code plan gate', ['code_write']);
    let file = `live-plan-${live.runId}.txt`;
    try {
        let planned = await live.chatTurn(threadId,
            `Create a file named ${file} containing the word PINEAPPLE.`,
            { maxTokens: 1024, requests: MAX_ROUNDS, approve: () => 'deny', approvalMode: 'plan', estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 1024), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(planned);
        let names = callNames(planned);
        let refusals = planned.toolResults.filter(r => /Plan mode/i.test(resultText(r))).length;
        expect(planned.approvals, 'Plan must refuse mutations without asking').toHaveLength(0);
        for (let call of planned.toolCalls.filter(c => ['code_write', 'code_edit', 'code_bash'].includes(c.name))) {
            expect(planned.toolResults.some(r => r.id === call.id && /Plan mode/i.test(resultText(r))),
                `Plan must explicitly refuse ${call.name}`).toBe(true);
        }
        live.note(`Plan mode: calls ${names.join(', ') || 'none'}, ${refusals} refused with the plan-mode message. Answer: "${planned.visible.slice(0, 160)}".`);
        let missing = await live.client.call('LLMAssistantReadWorkspaceFile', { threadId, path: file });
        expect(missing?.success, 'plan mode wrote nothing').not.toBe(true);
        let changes = await live.client.ok('LLMAssistantListWorkspaceChanges', { threadId });
        expect((changes.changes ?? []).some((c: any) => c.path === file), 'the change journal holds nothing for it').toBe(false);

        let done = await live.chatTurn(threadId,
            `Now go ahead and create ${file} containing the word PINEAPPLE.`,
            { maxTokens: 1024, requests: MAX_ROUNDS, approve: codeApprovals([file]), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 2048), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(done);
        expect(callNames(done), 'ask mode let the write through').toContain('code_write');
        let written = await live.client.ok('LLMAssistantReadWorkspaceFile', { threadId, path: file });
        expect(String(written.content ?? ''), 'the file holds the word').toContain('PINEAPPLE');
    }
    finally {
        await live.client.call('LLMAssistantRevertWorkspaceChange', { threadId }).catch(() => { });
    }
});

/** The filler the compaction scenario pads the chat with; the real content sits at its start and end. */
const FILLER = 'We went over the garden plan again: the beds along the south wall, the order of planting, and who waters on which day. ';

test('140. a long coding chat keeps its task list and touched files across a summary', async ({ live }) => {
    // Four chat turns, plus a summary and at most one retry.
    test.setTimeout(config.idleTimeoutMs + 6 * config.turnTimeoutMs + 300_000);
    await live.whenIdle();
    let threadId = await codeChat(live, 'code compaction', ['code_todo', 'code_write']);
    let file = `live-compact-${live.runId}.js`;
    let task = 'rotate the API keys';
    try {
        let probe = await live.client.ok('LLMAssistantRunTurn', { threadId, message: 'hello', model: config.chatModel, dryRun: true }, 120_000);
        let parameters = (await live.client.ok('LLMAssistantGetContextProfile', { modelId: config.chatModel })).values;
        if (parameters.autoCompact === false) {
            live.skip('Shorten Long Chats is off in your settings, and the suite changes no settings.');
        }
        // Three completed turns plus the last question must leave both coding messages eligible for summary.
        if (parameters.keepRecentMessages > 5) {
            live.skip('This bounded scenario needs a keep-recent window of five messages or fewer.');
        }
        let window = probe.contextWindow as number;
        if (!window) {
            live.skip('No context window is known for the model, so a chat is never summarized on its own.');
        }
        let threshold = parameters.compactThreshold > 0 && parameters.compactThreshold <= 1 ? parameters.compactThreshold : 0.8;
        // Only one message is padded. Use the same calibrated rate as the server.
        let each = Math.ceil(window * threshold * 1.05 / (probe.budget?.tokensPerChar || 0.25));
        if (each > 400_000) {
            live.skip(`A window of ${window} tokens needs a chat longer than one message can hold here.`);
        }
        // Turn 1: a small real coding step, so the task list and the change journal have something in them.
        let step = await live.chatTurn(threadId,
            `Use the task list tool to add one pending task: "${task}". Then create a file named ${file} containing exactly:\n\nconst KEY = 'PLACEHOLDER';\n`,
            { maxTokens: 1024, requests: MAX_ROUNDS, approve: codeApprovals([file]), estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 1024), timeoutMs: config.turnTimeoutMs * 2 });
        live.expectFinished(step);
        expect(callNames(step), 'it set the task and wrote the file').toEqual(expect.arrayContaining(['code_todo', 'code_write']));
        let firstUser = (await live.client.ok('LLMAssistantGetThread', { threadId })).thread?.messages?.find((m: any) => m.role === 'user');
        expect(firstUser?.id, 'the first user message to pad').toBeTruthy();

        // A couple of cheap turns so the coding step's messages are older than the keep-recent window when the summary runs.
        for (let i = 0; i < 2; i++) {
            let ping = await live.chatTurn(threadId, i === 0 ? 'Continue.' : 'OK, noted.',
                { maxTokens: 64, requests: MAX_ROUNDS, approve: () => 'deny', estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 64), timeoutMs: config.turnTimeoutMs });
            live.expectFinished(ping);
        }

        // Pad that message to just past the compaction threshold, the way scenario 60 builds a long chat, but inside
        // this thread so its task list and change journal stay. Tool arguments can also survive in the summary.
        let opening = 'CODING SESSION NOTES. ';
        let closing = ' END OF NOTES.';
        let padded = `${opening}${FILLER.repeat(Math.ceil(each / FILLER.length)).slice(0, Math.max(0, each - opening.length - closing.length - 2))}${closing}`;
        await live.client.ok('LLMAssistantEditMessage', { threadId, messageId: firstUser.id, content: padded });

        // The next reply summarizes the start; the working memory (task list, touched files) is appended verbatim.
        let question = `In one sentence: what is the pending task, and which file does the chat work on?`;
        let before = await live.client.ok('LLMAssistantRunTurn', { threadId, message: question, model: config.chatModel, dryRun: true }, 120_000);
        live.note(`Window ${window}, threshold ${threshold}, dry run estimate ${before.estimatedPromptTokens} tokens, wouldCompact ${before.wouldCompact}.`);
        expect(before.wouldCompact, 'the padded chat triggers compaction before spending a live turn').toBe(true);
        let result = await live.chatTurn(threadId, question, {
            maxTokens: 256, requests: MAX_ROUNDS, approve: () => 'deny',
            // A coverage gap triggers one retry. Neither summary is included in the reported chat usage.
            summary: { requests: 2, tokens: 2 * (Math.ceil(4 * 6000 * (probe.budget?.tokensPerChar || 0.25)) + 1500 + (parameters.summaryMaxTokens ?? 1500)) },
            estimate: Math.ceil(before.estimatedPromptTokens * 1.2) + PROMPT_ALLOWANCE.tools + config.maxReplyTokens,
            timeoutMs: 2 * config.turnTimeoutMs
        });
        let failed = result.frames.find(f => f.compactionFailed);
        expect(failed?.compactionFailed, 'the summary was written').toBeUndefined();
        expect(result.frames.some(f => f.compacting), 'a compacting frame').toBe(true);
        live.expectFinished(result);
        // Check the actual memory section independently of what the model learned from the transcript.
        let context = await live.client.ok('LLMAssistantGetCompactions', { threadId });
        expect(context.activeCompactionId, 'the new summary is active').toBeTruthy();
        expect(context.memorySection.toLowerCase()).toContain(task.toLowerCase());
        expect(context.memorySection).toContain(file);
        expect(result.visible.toLowerCase(), 'the task survived').toContain(task.toLowerCase());
        expect(result.visible, 'the file name survived').toContain(file);
    }
    finally {
        await live.client.call('LLMAssistantRevertWorkspaceChange', { threadId }).catch(() => { });
    }
});

test('150. a model that cannot call tools is held to ask, and told so', async ({ live }) => {
    await live.whenIdle();
    // Any listed model whose backend says it has no tool calling of its own; the suite's chat model is the usual one.
    let models = await live.client.ok('LLMAssistantGetModels').then(r => r.models ?? []);
    let weak = models.find((m: any) => m.id !== config.chatModel && m.supports_tools === false);
    if (!weak) {
        live.skip('No listed model says supports_tools=false, so there is no weak tool-caller to hold to Ask.');
    }
    live.note(`Testing Ask fallback with ${weak.id} (supports_tools=false).`);
    let threadId = await codeChat(live, 'weak model', ['code_write']);
    // Ask for Auto on the chat: the reply must still run under Ask, and the socket must say the model was offered tools it cannot use.
    await live.client.ok('LLMAssistantSetThreadApprovalMode', { threadId, mode: 'auto' });
    let unsupported: any[] = [];
    let result = await live.chatTurn(threadId, 'Create a file named live-weak.txt containing the word OTTER.',
        { model: weak.id, approvalMode: 'auto', maxTokens: 512, requests: MAX_ROUNDS, approve: () => 'deny', estimate: MAX_ROUNDS * (PROMPT_ALLOWANCE.tools + 512), timeoutMs: config.turnTimeoutMs * 2 });
    unsupported = result.frames.filter(f => f.toolsUnsupported);
    live.expectFinished(result);
    live.note(`toolsUnsupported frames: ${JSON.stringify(unsupported)}. Calls: ${callNames(result).join(', ') || 'none'}. Approvals: ${result.approvals.map(a => a.name).join(', ') || 'none'}. Answer: "${result.visible.slice(0, 160)}".`);
    expect(unsupported.length, 'the turn said the model cannot call tools').toBeGreaterThan(0);
    // Held to Ask means a mutating call waits for a person: with every approval denied, nothing was written.
    for (let call of result.toolCalls.filter(c => ['code_write', 'code_edit', 'code_bash'].includes(c.name))) {
        expect(result.approvals.some(a => a.id === call.id && a.decision === 'deny'),
            `Ask must request approval for ${call.name}`).toBe(true);
    }
    let changes = await live.client.ok('LLMAssistantListWorkspaceChanges', { threadId });
    expect((changes.changes ?? []).some((c: any) => c.path === 'live-weak.txt'), 'the file was not created').toBe(false);
});
