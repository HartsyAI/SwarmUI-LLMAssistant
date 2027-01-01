using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.ToolCalling;
using ToolDefinition = HartsyInference.Engine.Requests.ToolDefinition;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Hooks;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Who a turn is for and where it is saved. The three injection points (<see cref="ResolveProvider"/>, <see cref="Dispatch"/>,
/// <see cref="Persist"/>) default to the live host and exist so the runner can be driven in tests.</summary>
public sealed class ToolTurnContext
{
    /// <summary>The workspace identity confirmed by the caller, or a trusted background session's saved identity.</summary>
    public string ExpectedScope;
    /// <summary>The caller, for tool permissions and the thread.</summary>
    public Session Session;

    /// <summary>The thread the reply belongs to; null for a turn that is not saved (voice).</summary>
    public string ThreadId;

    /// <summary>The assistant whose tool allowlist applies.</summary>
    public string AssistantId;

    /// <summary>The client's id for the reply message, when it chose one.</summary>
    public string ClientMessageId;

    /// <summary>Compare-mode column index; -1 for a single reply.</summary>
    public int Lane = -1;

    /// <summary>The user turn a compare reply hangs off, so lanes are siblings.</summary>
    public string ParentMessageId;

    /// <summary>Tags the reply as part of a compare group.</summary>
    public string CompareGroupId;

    /// <summary>The compute device the model ran on, stored in the reply's meta.</summary>
    public string DeviceLabel;

    /// <summary>History omitted by the configured message limit and by window fitting, respectively.</summary>
    public int MessageLimitOmitted, WindowOmitted;

    /// <summary>Whether the reply becomes the thread's active leaf (only lane 0 does in compare mode).</summary>
    public bool SetActiveLeaf = true;

    /// <summary>Model rounds allowed for one turn.</summary>
    public int MaxRounds = ToolLoop.DefaultMaxRounds;

    /// <summary>How tool calls are approved this turn. See <see cref="ApprovalPolicy"/>.</summary>
    public string ApprovalMode = ApprovalPolicy.DefaultMode;

    /// <summary>Provider lookup for the request (defaults to <see cref="LLMDispatcher.GetProvider"/>).</summary>
    public Func<ExtendedLLMInput, Task<ILLMProvider>> ResolveProvider;

    /// <summary>Runs one tool call and returns its result object (defaults to <see cref="ToolExecutorService.ExecuteTool"/>).</summary>
    public Func<NativeToolCall, CancellationToken, Task<JObject>> Dispatch;

    /// <summary>Saves the finished reply (defaults to the thread store; a turn without a thread saves nothing).</summary>
    public Action<JObject> Persist;

    /// <summary>A turn-scoped audio model consumes the tool loop's messages directly, without a text provider.</summary>
    internal Func<TextRequest, CancellationToken, IAsyncEnumerable<TextChunk>> VoiceRound;

    /// <summary>Optional task budget. Reserve before each provider round, then settle against reported usage.</summary>
    internal Schedules.TaskBudget Budget;
}

/// <summary>What a finished turn produced: its visible text, why it ended, whether the round limit cut it, and its tool events.</summary>
/// <remarks><see cref="SpokenText"/> is the visible text alone (no reasoning), for speech; <see cref="Rounds"/> is each round's
/// <c>{text, toolCallIds}</c>, in order; <see cref="RoundLimit"/> is the loop's limit detail (<c>max_rounds=8</c>) when it cut the turn;
/// <see cref="Error"/> is the provider's message when the turn stopped on an error; <see cref="Usage"/> is what the turn cost in tokens, or null
/// when the provider reported none.</remarks>
public sealed record ToolTurnOutcome(string FullText, string StopReason, bool Truncated, string Reason, JArray ToolEvents, string SpokenText = null, JArray Rounds = null,
    string RoundLimit = null, string Error = null, LLMUsage Usage = null)
{
    /// <summary>The engine stopped on an error and nothing was said aloud or written: its message is what the user gets.</summary>
    public bool SilentFailure => StopReason == "error" && string.IsNullOrWhiteSpace(SpokenText) && !string.IsNullOrEmpty(Error);
}

/// <summary>Where a turn's events go: a chat socket, a voice socket, or a collector. <see cref="IsOpen"/> stops forwarding when the
/// client has gone; the turn still finishes and saves.</summary>
public interface IToolTurnSink
{
    /// <summary>False once the client is gone; nothing more is forwarded.</summary>
    bool IsOpen { get; }

    /// <summary>Visible text.</summary>
    Task Chunk(string text);

    /// <summary>A new model round begins (round 2 and later).</summary>
    Task Iteration(int round);

    /// <summary>Reasoning text, as the model's think block streams it.</summary>
    Task Reasoning(string text);

    /// <summary>The think block ended (before visible text, a call, or the turn's end).</summary>
    Task ReasoningEnd();

    /// <summary>A backend status phase (for example <c>queued</c>).</summary>
    Task Status(string phase);

    /// <summary>A tool call the model made: <c>{id, name, arguments}</c>.</summary>
    Task ToolCall(JObject call);

    /// <summary>A tool's result: <c>{id, name, result}</c>.</summary>
    Task ToolResult(JObject result);

    /// <summary>A call the turn never ran (the round limit, an error or a stop), with its stand-in result: <c>{id, name, result}</c>.</summary>
    Task ToolNotRun(JObject result);

    /// <summary>Whether the user on the other end can answer an approval request. A sink that cannot (a headless voice call, a collector) makes a
    /// call that needs approval fail with an explanation instead of waiting for an answer that will never come.</summary>
    bool CanApprove => false;

    /// <summary>A tool call is waiting for the user's approval: <c>{approvalId, id, name, arguments, risk, mode}</c>. The answer comes back
    /// through <c>LLMAssistantResolveToolApproval</c>, not through this sink.</summary>
    Task ToolApproval(JObject request) => Task.CompletedTask;

    /// <summary>Whether the client shows what a running tool prints (a command's output) as it happens. A sink that does not leaves the output to the call's result.</summary>
    bool StreamsToolOutput => false;

    /// <summary>Some of what a running tool printed: <c>{id, name, stream, text}</c> (stream is <c>stdout</c> or <c>stderr</c>). Sent before the call's result.</summary>
    Task ToolOutput(JObject output) => Task.CompletedTask;

    /// <summary>The turn ended.</summary>
    Task Done(ToolTurnOutcome outcome);
}

/// <summary>The one chat loop: streams each model round through the provider, runs the tool calls it makes through the engine's
/// <see cref="ToolLoop"/>, forwards events to a sink and saves the reply. A turn with no tools is a single round with the same events.</summary>
public static class ToolTurnRunner
{
    /// <summary>The key of a saved tool call's exact result text, as the model read it.</summary>
    public const string ToolResultTextKey = "resultText";

    /// <summary>Tool markup a model may still write as text; stripped from the saved reply's <c>content</c>.</summary>
    private static readonly Regex ToolTagRegex = new(@"<tool_call>[\s\S]*?</tool_call>|<tool_result\b[^>]*>[\s\S]*?</tool_result>", RegexOptions.Compiled);

    /// <summary>Runs one turn and returns its outcome. Sends the sink's events as they happen and saves the reply, including a partial
    /// reply when the turn is stopped.</summary>
    public static async Task<ToolTurnOutcome> RunAsync(ExtendedLLMInput input, ToolTurnContext ctx, IToolTurnSink sink, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(sink);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(Program.GlobalProgramCancel, ct);
        DateTime startTime = DateTime.UtcNow;
        System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
        ILLMProvider provider = ctx.VoiceRound is null ? await (ctx.ResolveProvider ?? LLMDispatcher.GetProvider)(input) : null;
        ToolTurnContext resolved = WithDefaults(ctx, input.Model, sink);
        StringBuilder fullText = new();
        StringBuilder spokenText = new();
        ThinkSpanFilter speech = new();
        StringBuilder roundText = new();
        List<string> roundCallIds = [];
        JArray toolEvents = [];
        JArray rounds = [];
        LLMUsage usage = new();
        // Requests sent to the model, and those that reported their usage before any Stop: fewer reports than requests means the counts are short.
        int requests = 0;
        int reports = 0;
        string stopReason = null;
        bool truncated = false;
        string roundLimit = null;
        string error = null;
        Exception failure = null;
        bool pendingIteration = false;
        bool inReasoning = false;
        int round = 1;
        bool runsTools = input.Tools is { Count: > 0 };
        ReasoningReplay replay = new();
        async Task AppendText(string text)
        {
            fullText.Append(text);
            roundText.Append(text);
            spokenText.Append(speech.Feed(text));
            await sink.Chunk(text ?? "");
        }
        void CloseRound()
        {
            if (roundText.Length > 0 || roundCallIds.Count > 0)
            {
                rounds.Add(new JObject { ["text"] = roundText.ToString(), ["toolCallIds"] = new JArray(roundCallIds) });
            }
            roundText.Clear();
            roundCallIds.Clear();
        }
        // The size in characters of the request the current round sent, so the usage it reports can calibrate the model's tokens (see TokenCalibrationService).
        long roundChars = input.SentChars();
        try
        {
            requests = runsTools ? 0 : 1;
            if (!runsTools)
            {
                ctx.Budget?.Reserve(input);
            }
            IAsyncEnumerable<TextChunk> chunks = runsTools
                ? ToolLoop.Create(ctx.VoiceRound ?? MakeRoundStream(input, provider, replay, size => { requests++; roundChars = size; }, ctx.Budget),
                    SeedRequest(input), new HostToolDispatcher(resolved, input), new ToolLoopOptions { MaxRounds = resolved.MaxRounds }).RunAsync(linked.Token)
                : ctx.VoiceRound?.Invoke(SeedRequest(input), linked.Token) ?? provider.StreamAsync(input, linked.Token);
            await foreach (TextChunk chunk in chunks.WithCancellation(linked.Token))
            {
                if (chunk.Kind is TextChunkKind.Chunk or TextChunkKind.Reasoning or TextChunkKind.NativeToolCall && pendingIteration)
                {
                    pendingIteration = false;
                    CloseRound();
                    round++;
                    await sink.Iteration(round);
                }
                if (chunk.Kind != TextChunkKind.Reasoning && inReasoning)
                {
                    inReasoning = false;
                    fullText.Append("</think>");
                    roundText.Append("</think>");
                    await sink.ReasoningEnd();
                }
                if (chunk.Kind == TextChunkKind.NativeToolCall
                    || (chunk.Kind is TextChunkKind.Chunk or TextChunkKind.Reasoning or TextChunkKind.Result && !string.IsNullOrEmpty(chunk.Text)))
                {
                    usage.FirstOutputMs ??= elapsed.ElapsedMilliseconds;
                }
                switch (chunk.Kind)
                {
                    case TextChunkKind.Chunk:
                        await AppendText(chunk.Text);
                        break;
                    case TextChunkKind.Result when !runsTools && fullText.Length == 0 && !string.IsNullOrEmpty(chunk.Text):
                        // A reply that streamed no text, reasoning included, is shown and saved from its final result; the tool loop does this for its own rounds.
                        await AppendText(chunk.Text);
                        break;
                    case TextChunkKind.Reasoning:
                        if (!inReasoning)
                        {
                            inReasoning = true;
                            fullText.Append("<think>");
                            roundText.Append("<think>");
                        }
                        fullText.Append(chunk.Text);
                        roundText.Append(chunk.Text);
                        replay.Add(chunk.Text ?? "");
                        await sink.Reasoning(chunk.Text ?? "");
                        break;
                    case TextChunkKind.NativeToolCall when chunk.ToolCall is { } call:
                        roundCallIds.Add(call.Id);
                        toolEvents.Add(new JObject { ["id"] = call.Id, ["name"] = call.Name, ["arguments"] = LLMMessageMapping.ArgumentsOrRaw(new JValue(call.Arguments)), ["result"] = null });
                        await sink.ToolCall(new JObject { ["id"] = call.Id, ["name"] = call.Name, ["arguments"] = LLMMessageMapping.ArgumentsOrRaw(new JValue(call.Arguments)) });
                        break;
                    case TextChunkKind.ToolResult when chunk.ToolCall is { } done:
                        JObject result = ParseObject(chunk.Text);
                        foreach (JObject entry in toolEvents.OfType<JObject>().Where(e => e["id"]?.ToString() == done.Id))
                        {
                            entry["result"] = result;
                            // The exact text the model was given, which later turns replay byte for byte (see ExtendedLLMInput.ReplayedResultText): re-serializing the
                            // parsed object can change it (dates, number forms, escapes), and any change ends the engine's reusable prefix there.
                            entry[ToolResultTextKey] = chunk.Text ?? "";
                        }
                        await sink.ToolResult(new JObject { ["id"] = done.Id, ["name"] = done.Name, ["result"] = result });
                        pendingIteration = true;
                        break;
                    case TextChunkKind.Status when chunk.Status is { Phase: ToolLoop.RoundLimitPhase }:
                        truncated = true;
                        roundLimit = chunk.Text is { } limit && limit.StartsWith(ToolLoop.RoundLimitPrefix, StringComparison.Ordinal)
                            ? limit[ToolLoop.RoundLimitPrefix.Length..]
                            : chunk.Text;
                        break;
                    case TextChunkKind.Status when chunk.Status is { } status:
                        await sink.Status(status.Phase);
                        break;
                    case TextChunkKind.Usage when chunk.Usage is { } reported:
                        usage.Add(reported, roundChars);
                        ctx.Budget?.Settle(usage.LastPromptTokens, usage.LastCompletionTokens);
                        // A report that arrives after a Stop is what the endpoint had counted so far.
                        reports += linked.IsCancellationRequested ? 0 : 1;
                        break;
                    case TextChunkKind.StopReason:
                        stopReason = ToStopReason(chunk.Stop);
                        if (chunk.Stop == StopReason.Error)
                        {
                            error = chunk.Text;
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // A Stop (or the socket closing) landed mid-turn: keep what was produced rather than dropping it.
            stopReason ??= "cancelled";
        }
        catch (Exception ex)
        {
            // A failure mid-turn keeps what ran: it is saved below, then rethrown for the caller to report.
            failure = ex;
            stopReason = "error";
            error = ex.Message;
            Logs.Error($"[LLMAssistant] Tool turn failed: {ex.Message}");
        }
        if (inReasoning)
        {
            inReasoning = false;
            fullText.Append("</think>");
            roundText.Append("</think>");
            await sink.ReasoningEnd();
        }
        CloseRound();
        // A call the loop never ran gets a result: the client closes its bubble, and a later
        // turn never sees an orphan tool use.
        bool unoffered = !runsTools && !linked.IsCancellationRequested && stopReason is null or "tool_call";
        foreach (JObject entry in toolEvents.OfType<JObject>().Where(e => e["result"] is null or { Type: JTokenType.Null }))
        {
            JObject stub = new()
            {
                ["success"] = false,
                // No result of its own: the chat then offers no manual Retry, as the call may never have been allowed to run.
                ["unfinished"] = true,
                ["error"] = failure is not null ? "The turn failed before this tool could run."
                    : truncated ? "The round limit was reached before this tool could run."
                    : unoffered ? "The model requested a tool, but no tools were offered for this turn. Nothing ran. Check Settings > Tools and the chat's Tools switch."
                    : "The turn was stopped before this tool finished.",
            };
            entry["result"] = stub;
            await sink.ToolNotRun(new JObject { ["id"] = entry["id"]?.ToString(), ["name"] = entry["name"]?.ToString(), ["result"] = stub });
        }
        spokenText.Append(speech.Flush());
        usage.TurnMs = elapsed.ElapsedMilliseconds;
        usage.Incomplete = usage.Any && (reports < requests || stopReason == "error");
        // A reply whose counts are whole teaches the model's tokenizer rate (the last round's prompt tokens over what that round sent).
        if (usage.Any && !usage.Incomplete && usage.LastSentChars > 0)
        {
            TokenCalibrationService.Observe(input.RequestSession?.User, input.Model, usage.LastPromptTokens, usage.LastSentChars);
        }
        ToolTurnOutcome outcome = new(fullText.ToString(), truncated ? null : stopReason, truncated, truncated ? "max_iterations" : null, toolEvents,
            spokenText.ToString(), rounds, roundLimit, error, usage.Any ? usage : null);
        if (fullText.Length > 0 || toolEvents.Count > 0)
        {
            JObject message = BuildMessage(outcome, input.Model, startTime, ctx, outcome.Truncated ? "tool_round_limit" : outcome.StopReason);
            // Two compare lanes can both request Auto on backends with different memory policies.
            if (ctx.Lane >= 0 && input.BackendId >= 0)
            {
                message["meta"]!["backendId"] = input.BackendId;
            }
            resolved.Persist(message);
        }
        if (failure is not null)
        {
            // The caller sends the error frame; a done frame after it would replace that error in the chat.
            ExceptionDispatchInfo.Throw(failure);
        }
        if (sink.IsOpen)
        {
            await sink.Done(outcome);
        }
        return outcome;
    }

    /// <summary>The message a finished turn saves. The text is scrubbed of tool markup and lone surrogates.</summary>
    public static JObject BuildMessage(ToolTurnOutcome outcome, string model, DateTime startTime, ToolTurnContext ctx, string stopReason)
    {
        string raw = StripLoneSurrogates(outcome.FullText);
        string clean = ToolTagRegex.Replace(raw ?? "", "").Trim();
        JObject meta = new()
        {
            ["model"] = model ?? "",
            ["genTime"] = Math.Round((DateTime.UtcNow - startTime).TotalSeconds, 2),
            ["truncated"] = outcome.Truncated,
            ["reason"] = outcome.Reason,
            // "length" = the provider cut the reply off at the max-tokens cap rather than a natural stop.
            ["stopReason"] = stopReason,
        };
        if (!string.IsNullOrEmpty(ctx.DeviceLabel))
        {
            meta["device"] = ctx.DeviceLabel;
        }
        if (ctx.MessageLimitOmitted > 0)
        {
            meta["messageLimitOmitted"] = ctx.MessageLimitOmitted;
        }
        if (ctx.WindowOmitted > 0)
        {
            meta["windowOmitted"] = ctx.WindowOmitted;
        }
        if (outcome.Error is not null)
        {
            meta["error"] = outcome.Error;
        }
        if (outcome.Usage is { Any: true })
        {
            meta["usage"] = outcome.Usage.ToJson();
        }
        JObject message = new()
        {
            ["role"] = "assistant",
            ["content"] = clean,
            ["rawContent"] = raw ?? "",
            ["toolCalls"] = outcome.ToolEvents ?? [],
            ["rounds"] = outcome.Rounds ?? [],
            ["meta"] = meta,
        };
        if (!string.IsNullOrEmpty(ctx.ClientMessageId))
        {
            message["id"] = ctx.ClientMessageId;
        }
        if (!string.IsNullOrEmpty(ctx.CompareGroupId))
        {
            message["groupId"] = ctx.CompareGroupId;
        }
        if (ctx.Lane >= 0)
        {
            message["lane"] = ctx.Lane;
        }
        return message;
    }

    /// <summary>Appends a finished reply to its thread: a compare reply hangs off the user turn that asked, a normal reply goes on the
    /// active leaf. A turn with no thread saves nothing.</summary>
    public static void SaveToThread(Session session, string threadId, ToolTurnContext ctx, JObject message)
    {
        if (session?.User is null || string.IsNullOrEmpty(threadId))
        {
            return;
        }
        try
        {
            if (!string.IsNullOrEmpty(ctx.ParentMessageId))
            {
                ThreadStorageService.AppendChild(session.User, threadId, ctx.ParentMessageId, message, ctx.SetActiveLeaf);
            }
            else
            {
                ThreadStorageService.AppendMessage(session.User, threadId, message);
            }
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Failed to persist assistant message to thread {threadId}: {ex.Message}");
        }
    }

    /// <summary>A copy of <paramref name="ctx"/> with the live host's dispatch and save filled in where the caller set none.</summary>
    private static ToolTurnContext WithDefaults(ToolTurnContext ctx, string model, IToolTurnSink sink) => new()
    {
        Session = ctx.Session,
        ThreadId = ctx.ThreadId,
        AssistantId = ctx.AssistantId,
        ClientMessageId = ctx.ClientMessageId,
        Lane = ctx.Lane,
        ParentMessageId = ctx.ParentMessageId,
        CompareGroupId = ctx.CompareGroupId,
        DeviceLabel = ctx.DeviceLabel,
        SetActiveLeaf = ctx.SetActiveLeaf,
        MaxRounds = ctx.MaxRounds,
        ApprovalMode = ctx.ApprovalMode,
        ResolveProvider = ctx.ResolveProvider,
        Dispatch = ctx.Dispatch ?? DefaultDispatch(ctx, model, sink),
        Persist = ctx.Persist ?? (message => SaveToThread(ctx.Session, ctx.ThreadId, ctx, message)),
    };

    /// <summary>Runs a call through <see cref="ToolExecutorService"/>; a handler failure becomes the call's error result.</summary>
    private static Func<NativeToolCall, CancellationToken, Task<JObject>> DefaultDispatch(ToolTurnContext ctx, string model, IToolTurnSink sink)
    {
        // The gate is always there: in Auto mode it lets everything through, but a hook can still make it ask. Hooks are loaded once per turn,
        // and only for calls the model makes (a tool the user runs themselves never reaches here).
        ToolApprovalGate gate = new(ctx.ApprovalMode, ctx.Session?.User?.UserID, ctx.ThreadId, sink);
        ToolHookRunner hooks = ToolHookRunner.For(ctx.Session?.User);
        return async (call, cancel) =>
    {
        // A client that shows live output gets a pump for the call; it is drained before the result goes out, so the output always comes first.
        ToolOutputPump pump = sink.StreamsToolOutput ? new ToolOutputPump(sink, call.Id, call.Name) : null;
        try
        {
            // The model id is the turn's own model: a handler that starts a nested request (captioning) must stay on it.
            return await ToolExecutorService.ExecuteTool(call.Name, ParseObject(call.Arguments), ctx.Session, ctx.AssistantId, ctx.ThreadId, model, cancel, gate, call.Id, hooks, pump is null ? null : pump.Enqueue, ctx.ExpectedScope);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Error($"[LLMAssistant] Tool {call.Name} threw: {ex.Message}");
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
        finally
        {
            if (pump is not null)
            {
                await pump.CompleteAsync();
            }
        }
    };
    }

    /// <summary>The engine request the loop starts from: its messages stand for the conversation so far (the round streams use the
    /// extension's own messages), and it carries the offered tools and the forced one.</summary>
    private static TextRequest SeedRequest(ExtendedLLMInput input) => new()
    {
        Messages = [.. input.Messages.Select(LLMMessageMapping.ToSeedTextMessage)],
        Tools = LLMMessageMapping.ToEngineTools(input.Tools),
        ForceToolId = input.ForceToolId,
    };

    /// <summary>One model round: the input's own messages plus whatever the loop appended, through the provider's stream.</summary>
    private static Func<TextRequest, CancellationToken, IAsyncEnumerable<TextChunk>> MakeRoundStream(ExtendedLLMInput input, ILLMProvider provider,
        ReasoningReplay replay, Action<long> sending, Schedules.TaskBudget budget)
    {
        int baseCount = input.Messages.Count;
        return (request, token) =>
        {
            List<LLMMessage> appended = replay.Carry([.. request.Messages.Skip(baseCount).Select(LLMMessageMapping.FromAppendedTextMessage)]);
            // The round's request is the input plus what the loop appended, so its size is measured with the appended messages in it.
            ExtendedLLMInput next = input.CloneForRound(appended, request.ForceToolId);
            if (appended.Count > 0)
            {
                input.Discovery?.PrepareRound(next);
            }
            sending(next.SentChars());
            budget?.Reserve(next);
            return SuppressLengthStoppedCalls(provider.StreamAsync(next, token), token);
        };
    }

    /// <summary>Do not dispatch a call from a round the provider reports as cut short. The engine dispatches completed calls after
    /// the stream ends, so hold unresolved calls until the round's stop is known. Relayed tool results belong to calls a provider
    /// already ran: flush their calls before forwarding those results rather than pretending they did not run.</summary>
    internal static async IAsyncEnumerable<TextChunk> SuppressLengthStoppedCalls(IAsyncEnumerable<TextChunk> chunks,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel = default)
    {
        List<TextChunk> pending = [];
        bool stopped = false;
        await foreach (TextChunk chunk in chunks.WithCancellation(cancel))
        {
            if (chunk.Kind == TextChunkKind.NativeToolCall)
            {
                pending.Add(chunk);
                continue;
            }
            if (chunk.Kind == TextChunkKind.ToolResult)
            {
                // A provider may relay one result while another call is still open. Only release the call
                // for that result: releasing the others here could let a later Length stop dispatch them.
                int matched = pending.FindIndex(call => chunk.ToolCallIndex is int index && call.ToolCallIndex == index);
                if (matched < 0 && chunk.ToolCall is { } resultCall)
                {
                    matched = pending.FindIndex(call => (call.ToolCall?.Id ?? "") == (resultCall.Id ?? ""));
                }
                if (matched >= 0)
                {
                    TextChunk call = pending[matched];
                    pending.RemoveAt(matched);
                    yield return call;
                }
            }
            if (chunk.Kind == TextChunkKind.StopReason)
            {
                stopped = true;
                if (chunk.Stop != StopReason.Length)
                {
                    foreach (TextChunk call in pending)
                    {
                        yield return call;
                    }
                }
                pending.Clear();
            }
            yield return chunk;
        }
        // Some providers signal completion by ending the stream without a stop reason.
        if (!stopped)
        {
            foreach (TextChunk call in pending)
            {
                yield return call;
            }
        }
    }

    /// <summary>Carries each round's reasoning into the assistant turn that round made, as a think block, so the next round sees it.</summary>
    private sealed class ReasoningReplay
    {
        /// <summary>The reasoning of each finished round that made calls, in order.</summary>
        private readonly List<string> _callRounds = [];

        /// <summary>The reasoning of the round being streamed.</summary>
        private readonly StringBuilder _open = new();

        /// <summary>Whether a round has streamed, so the open round has finished by the next call of the stream.</summary>
        private bool _streamed;

        /// <summary>Adds streamed reasoning to the open round.</summary>
        public void Add(string text) => _open.Append(text);

        /// <summary>Closes the round that just finished, then prefixes each assistant turn that made calls with its round's think block.</summary>
        public List<LLMMessage> Carry(List<LLMMessage> appended)
        {
            if (_streamed)
            {
                _callRounds.Add(_open.ToString());
                _open.Clear();
            }
            _streamed = true;
            int call = 0;
            foreach (LLMMessage message in appended)
            {
                if (message.Role != LLMRoles.Assistant || message.ToolCalls is not { Count: > 0 })
                {
                    continue;
                }
                string thought = call < _callRounds.Count ? _callRounds[call] : "";
                call++;
                if (thought.Length > 0)
                {
                    message.Content = "<think>" + thought + "</think>" + message.Content;
                }
            }
            return appended;
        }
    }

    /// <summary>The wire name of a stop reason; null for a natural stop.</summary>
    private static string ToStopReason(StopReason? stop) => stop switch
    {
        StopReason.Length => "length",
        StopReason.Cancelled => "cancelled",
        StopReason.Error => "error",
        StopReason.ToolCall => "tool_call",
        _ => null,
    };

    /// <summary>Parses a JSON object, or an empty one for blank or malformed text.</summary>
    private static JObject ParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JObject();
        }
        try
        {
            return JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return new JObject();
        }
    }

    /// <summary>Removes unpaired UTF-16 surrogates that would fail to encode when the thread is saved; valid pairs are kept.</summary>
    private static string StripLoneSurrogates(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        StringBuilder sb = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
            {
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Runs the engine's tool calls through the host: the dispatch hook when set, else the executor.</summary>
    private sealed class HostToolDispatcher(ToolTurnContext ctx, ExtendedLLMInput input) : IToolDispatcher
    {
        /// <summary>Rejected matches in this turn. A different edit or successful write can still make progress.</summary>
        private readonly HashSet<string> Misses = new(StringComparer.Ordinal);

        /// <inheritdoc/>
        public IReadOnlyList<ToolDefinition> Definitions { get; } = LLMMessageMapping.ToEngineTools(input.Tools);

        /// <inheritdoc/>
        public async Task<string> InvokeAsync(NativeToolCall call, CancellationToken cancel)
        {
            // Stopped: the calls not yet run never reach the executor, so none is dispatched or charged to its rate budget.
            cancel.ThrowIfCancellationRequested();
            if (!LLMMessageMapping.TryParseArguments(call.Arguments, out _, out string problem))
            {
                // A call whose arguments did not parse never runs; the model gets the error and can call again.
                return new JObject
                {
                    ["success"] = false,
                    ["error"] = $"The arguments for {call.Name} were not valid JSON ({problem}). Call the tool again with its arguments as one JSON object.",
                }.ToString(Newtonsoft.Json.Formatting.None);
            }
            if (input.Discovery is { } discovery)
            {
                if (!discovery.Offered(call.Name))
                {
                    return new JObject { ["success"] = false, ["error"] = "Tool unavailable this round. Use find_tools first." }.ToString(Newtonsoft.Json.Formatting.None);
                }
                if (call.Name == ToolDiscovery.Id)
                {
                    return discovery.Search(ParseObject(call.Arguments)).ToString(Newtonsoft.Json.Formatting.None);
                }
            }
            string key = null;
            if (call.Name == "code_edit")
            {
                JObject args = ParseObject(call.Arguments);
                key = new JArray(args["path"], args["line"], args["oldText"]).ToString(Newtonsoft.Json.Formatting.None);
                if (Misses.Contains(key))
                {
                    return new JObject { ["success"] = false, ["error"] = "This exact match already failed. No edit ran. Use code_read and choose a smaller exact substring, or ask for help." }.ToString(Newtonsoft.Json.Formatting.None);
                }
            }
            JObject result = await ctx.Dispatch(call, cancel);
            if (key is not null && result?["reason"]?.ToString() == "text_mismatch")
            {
                Misses.Add(key);
            }
            else if (result?["success"]?.Value<bool>() == true && call.Name is "code_edit" or "code_write" or "code_bash" or "code_git")
            {
                Misses.Clear();
            }
            return (result ?? new JObject()).ToString(Newtonsoft.Json.Formatting.None);
        }
    }
}
