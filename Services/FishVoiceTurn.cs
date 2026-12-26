using System.IO;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.PromptStyles;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.Services;
using HartsyInference.LLM.ChatTemplates;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>One in-process spoken turn. The host owns the model and keeps the audio available until the turn ends.</summary>
public static class FishVoiceTurn
{
    private const string ModelId = "fishaudio/realtime1-mini-thinker";

    /// <summary>Stream a complete 16 kHz mono utterance to an interactive voice sink. The caller supplies the
    /// authenticated session and cancels on interruption or disconnect. Keep the Thinker exclusive to this turn.</summary>
    /// <remarks>The optional transcript contains earlier visible user and assistant turns, excluding the new audio.
    /// Only text is replayed. System instructions and offered tools are resolved for the current session.</remarks>
    public static async Task<ToolTurnOutcome> RunAsync(Session session, string assistantId, FishThinkerReplyService thinker,
        ReadOnlyMemory<float> samples, VoiceWsSink sink, CancellationToken cancel, IReadOnlyList<TextMessage> transcript = null)
    {
        ArgumentNullException.ThrowIfNull(session?.User);
        ArgumentNullException.ThrowIfNull(thinker);
        ArgumentNullException.ThrowIfNull(sink);
        if (samples.IsEmpty)
        {
            throw new ArgumentException("The microphone turn was empty.", nameof(samples));
        }
        cancel.ThrowIfCancellationRequested();
        JObject settings = SettingsService.GetMergedSettings(session.User);
        assistantId = ChatEndpoints.ResolveAssistantId(assistantId, () => AssistantService.GetActiveAssistantId(settings, session.User));
        List<JObject> enabled = AssistantResolver.Resolve(assistantId, session.User, settings).ToolsEnabled
            ? ToolRegistryService.GetEnabledTools(assistantId, settings, session.User)
            : [];
        ExtendedLLMInput input = new() { RequestSession = session, Model = ModelId };
        ChatEndpoints.AttachTools(input, enabled, session, assistantId, forceToolId: null);
        string system = ChatEndpoints.ResolveInstructionForRequest(InstructionIds.Chat, assistantId, settings, session.User);
        system = (await LlmAddendumService.ApplyUnvariedAsync(system, session, settings, assistantId, ModelId,
            LlmAddendumService.TasksFor(input.Tools.Count > 0))).Prompt;
        FishThinkerReplyOptions options = new() { History = History(system, transcript) };
        return await RunResolvedAsync(input, assistantId, sink, options,
            (round, text, token) => thinker.Generate([samples], round, text, token), cancel);
    }

    internal static List<ChatMessage> History(string system, IReadOnlyList<TextMessage> transcript)
    {
        List<ChatMessage> history = [];
        if (!string.IsNullOrWhiteSpace(system)) history.Add(ChatMessage.System(system));
        foreach (TextMessage turn in transcript ?? [])
        {
            if (string.IsNullOrWhiteSpace(turn.Content)) continue;
            if (turn.Role == TextRole.User) history.Add(ChatMessage.User(turn.Content));
            else if (turn.Role == TextRole.Assistant) history.Add(ChatMessage.Assistant(turn.Content));
        }
        return history;
    }

    internal static Task<ToolTurnOutcome> RunResolvedAsync(ExtendedLLMInput input, string assistantId, VoiceWsSink sink,
        FishThinkerReplyOptions options, Func<FishThinkerReplyOptions, Action<string>, CancellationToken, FishThinkerReply> generate,
        CancellationToken cancel, Func<NativeToolCall, CancellationToken, Task<JObject>> dispatch = null)
    {
        // The seed holds only the offers. The spoken turn and its history go through Thinker on every round.
        HashSet<(string, string)> proposed = [];
        ToolTurnContext context = new()
        {
            Session = input.RequestSession,
            AssistantId = assistantId,
            ApprovalMode = ApprovalModes.Ask,
            Dispatch = dispatch,
            VoiceRound = (request, ct) => LLMChunkStream.FromFrames((send, token) => ProduceAsync(request, send, token), ct)
        };
        return ToolTurnRunner.RunAsync(input, context, sink, cancel);

        async Task ProduceAsync(TextRequest request, Func<JObject, Task> send, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!sink.IsOpen)
            {
                await send(new JObject { ["stopReason"] = "cancelled" });
                return;
            }
            FishThinkerReplyOptions round = options.WithToolRound(request.Tools ?? [], request.Messages);
            FishThinkerReply reply = generate(round, text =>
            {
                token.ThrowIfCancellationRequested();
                send(new JObject { ["chunk"] = text }).GetAwaiter().GetResult();
            }, token);
            token.ThrowIfCancellationRequested();
            if (!sink.IsOpen)
            {
                await send(new JObject { ["stopReason"] = "cancelled" });
                return;
            }
            if (reply.ReachedTokenLimit)
            {
                await send(new JObject { ["stopReason"] = "length" });
                return;
            }
            if (reply.Malformed || reply.TruncatedCall)
            {
                throw new InvalidDataException("Thinker returned an incomplete or malformed tool response.");
            }
            foreach (ChatToolCall call in reply.Proposals)
            {
                if (!proposed.Add((call.Name, call.ArgumentsJson)))
                {
                    throw new InvalidDataException("Thinker repeated a tool call in the same spoken turn.");
                }
            }
            foreach (ChatToolCall call in reply.Proposals)
            {
                token.ThrowIfCancellationRequested();
                await send(new JObject
                {
                    ["native_tool_call"] = new JObject { ["id"] = call.Id, ["name"] = call.Name, ["arguments"] = call.ArgumentsJson }
                });
            }
        }
    }
}
