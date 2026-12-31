using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.LLMs;

/// <summary>The extension's self-contained LLM request shape, handed to an <see cref="ILLMProvider"/>.
/// <para>Originally subclassed SwarmUI core's <c>LLMParamInput</c>; it's now standalone so the
/// extension builds against the upstream skeleton (whose <c>LLMParamInput</c> is intentionally
/// minimal). Per-message media lives on <see cref="LLMMessage.Media"/> so providers can emit
/// multimodal content blocks message-by-message.</para></summary>
public class ExtendedLLMInput
{
    /// <summary>The sampling defaults every request falls back to: the field initializers below, the chat endpoints' parameter
    /// resolution, and the local engine's fallbacks all read these, so they cannot drift apart.</summary>
    public const double DefaultTemperature = 1.0;

    /// <summary>Default max response tokens.</summary>
    public const int DefaultMaxTokens = 4096;

    /// <summary>Default nucleus sampling cutoff.</summary>
    public const double DefaultTopP = 0.9;

    /// <summary>The most recent user message text (convenience mirror of the last user turn).</summary>
    public string UserMessage;

    /// <summary>The model id to use, or null/empty to let the dispatcher pick.</summary>
    public string Model;

    /// <summary>Effective system prompt (also mirrored into the first <see cref="Messages"/> entry).</summary>
    public string SystemPrompt;

    /// <summary>Full conversation handed to the provider, including the system message.</summary>
    public List<LLMMessage> Messages = [];

    /// <summary>Sampling temperature.</summary>
    public double Temperature = DefaultTemperature;

    /// <summary>Max response tokens.</summary>
    public int MaxTokens = DefaultMaxTokens;

    /// <summary>Only inherited limits can use a checkpoint's shorter default. A caller can explicitly request 4096.</summary>
    internal bool UseDefaultReplyLimit;

    /// <summary>Nucleus sampling cutoff.</summary>
    public double TopP = DefaultTopP;

    /// <summary>Pinned seed, or -1 for "let the provider pick". Only honored by providers that support it.</summary>
    public long Seed = -1;

    /// <summary>Whether to stream output.</summary>
    public bool Stream = true;

    /// <summary>The originating user session (for per-user keys / permission-scoped tool runs).</summary>
    public Session RequestSession;

    /// <summary>Pin the request to a specific backend instance (GPU/device), or -1 to let the dispatcher
    /// pick the first backend that owns the model. Used by compare mode to route each lane to a chosen
    /// device when the same model is advertised by more than one backend.</summary>
    public int BackendId = -1;

    /// <summary>Device to run on within the chosen backend ("cpu", "cuda:0", …), or null for the backend's
    /// default. Lets one local backend serve a model on GPU or CPU per request, so compare lanes on
    /// different devices generate concurrently. Ignored by backends that don't do local device placement.</summary>
    public string Device;

    /// <summary>Tools offered to the model for this request; every provider sends them natively (the local engine renders them with the
    /// model's own chat template, or writes the Hermes tool prompt for a template without a tools slot).</summary>
    public List<JObject> Tools { get; set; } = [];

    /// <summary>Local catalog for this turn only. Never serialized to the provider.</summary>
    internal Services.ToolDiscovery Discovery;

    /// <summary>When set, the user explicitly requested this tool id: OpenAI-compatible endpoints get a forced
    /// <c>tool_choice</c>, and the local engine states the choice in the prompt and restricts its parser to that tool. Round one only.</summary>
    public string ForceToolId;

    /// <summary>Sets the model's chat-template <c>enable_thinking</c> variable (Qwen3-family reasoning-block
    /// toggle), mirroring <see cref="HartsyInference.Engine.Requests.TextRequest.EnableThinking"/> exactly:
    /// null leaves it undefined so the template falls back to its own default, today's behavior for every
    /// existing caller, none of which set this. Only <see cref="Backends.HartsyLocalLLMProvider"/> currently
    /// honors it; ignored by a provider/template without a thinking slot.</summary>
    public bool? EnableThinking;

    /// <summary>Optional per-request local reasoning effort, with an absent value inheriting backend settings.</summary>
    public string ThinkingEffort;

    /// <summary>Recurrent-block passes for a looped (latent-recurrent) model such as NVIDIA Nemotron Dory (1 fastest, 4 most
    /// accurate, from the same weights), mirroring <see cref="HartsyInference.Engine.Requests.TextRequest.Loops"/>: null
    /// leaves the checkpoint's default (or the local backend's <c>RecurrentLoops</c> setting) in force. Only
    /// <see cref="Backends.HartsyLocalLLMProvider"/> honors it; every other provider and every non-looped model ignores it.</summary>
    public int? Loops;

    /// <summary>Which conversation this request continues (eg <c>thread:{threadId}</c>), so a provider that keeps
    /// per-conversation state can find it again next turn; null (the default) for one-off calls such as titles,
    /// prompt enhancement or a tool's own caption request. Set only by the conversational routes in
    /// <see cref="WebAPI.ChatEndpoints"/>. Only <see cref="Backends.HartsyLocalLLMProvider"/> reads it, to key the
    /// engine's prefix-KV reuse (scoped there by the calling user and the model); every other provider ignores it
    /// and never sends it anywhere.</summary>
    public string ConversationId;

    /// <summary>Creates an ExtendedLLMInput from a user message and optional system prompt.</summary>
    public static ExtendedLLMInput Create(string userMessage, string systemPrompt = null, string model = null)
    {
        ExtendedLLMInput input = new()
        {
            UserMessage = userMessage,
            Model = model,
            SystemPrompt = systemPrompt
        };
        if (!string.IsNullOrEmpty(systemPrompt))
        {
            input.Messages.Add(new LLMMessage() { Role = LLMRoles.System, Content = systemPrompt });
        }
        input.Messages.Add(new LLMMessage() { Role = LLMRoles.User, Content = userMessage });
        return input;
    }

    /// <summary>Creates an ExtendedLLMInput from a full conversation history. A file a message names under the output folder is read only where <paramref name="user"/> may view it.</summary>
    public static ExtendedLLMInput CreateFromHistory(List<ChatMessageData> messages, string systemPrompt = null, string model = null, User user = null, int toolReplayChars = ToolConstants.MaxReplayedResultTextChars)
    {
        ExtendedLLMInput input = new()
        {
            Model = model,
            SystemPrompt = systemPrompt
        };
        if (!string.IsNullOrEmpty(systemPrompt))
        {
            input.Messages.Add(new LLMMessage() { Role = LLMRoles.System, Content = systemPrompt });
        }
        foreach (ChatMessageData msg in messages)
        {
            string llmRole = msg.Role.ToLowerInvariant() switch
            {
                Roles.User => LLMRoles.User,
                Roles.Assistant => LLMRoles.Assistant,
                Roles.System => LLMRoles.System,
                _ => LLMRoles.User
            };
            if (llmRole == LLMRoles.Assistant && (msg.Rounds is { Count: > 0 } || msg.ToolCalls is { Count: > 0 }))
            {
                AddToolTurns(input, msg, toolReplayChars);
                continue;
            }
            input.Messages.Add(new LLMMessage()
            {
                Role = llmRole,
                Content = msg.Content,
                Media = Services.MediaResolver.ResolveForLLM(msg.Media, user)
            });
        }
        if (messages.Count > 0)
        {
            input.UserMessage = messages[^1].Content;
        }
        return input;
    }

    /// <summary>Replays a saved assistant turn that made tool calls, in the order it happened. A reply saved with its
    /// <see cref="ChatMessageData.Rounds"/> replays round by round: each round's prose, its calls, then their results. A reply
    /// saved without rounds replays all its calls as one turn, then its prose. Each result is replayed as the exact text the model read when the call
    /// saved it, cut to <paramref name="toolReplayChars"/> (the profile's cap; <see cref="ToolConstants.MaxReplayedResultTextChars"/> by default). A result
    /// that only has its parsed value is cut to the smaller of that cap and <see cref="ToolConstants.MaxReplayedToolResultChars"/>, with a stand-in when none was recorded.</summary>
    private static void AddToolTurns(ExtendedLLMInput input, ChatMessageData msg, int toolReplayChars)
    {
        Dictionary<string, JObject> calls = [];
        foreach (JObject call in msg.ToolCalls ?? [])
        {
            string id = call["id"]?.ToString() ?? "";
            calls.TryAdd(id, call);
        }
        if (msg.Rounds is { Count: > 0 } rounds)
        {
            foreach (JObject round in rounds)
            {
                string text = round["text"]?.ToString() ?? "";
                List<JObject> roundCalls = [];
                foreach (JToken id in round["toolCallIds"] as JArray ?? [])
                {
                    if (calls.TryGetValue(id?.ToString() ?? "", out JObject call))
                    {
                        roundCalls.Add(call);
                    }
                }
                if (roundCalls.Count > 0)
                {
                    AddCallTurn(input, text, roundCalls, toolReplayChars);
                }
                else if (!string.IsNullOrWhiteSpace(text))
                {
                    input.Messages.Add(new LLMMessage() { Role = LLMRoles.Assistant, Content = text });
                }
            }
            return;
        }
        AddCallTurn(input, "", [.. calls.Values], toolReplayChars);
        if (!string.IsNullOrWhiteSpace(msg.Content))
        {
            input.Messages.Add(new LLMMessage() { Role = LLMRoles.Assistant, Content = msg.Content });
        }
    }

    /// <summary>One assistant turn that made calls (with the prose that came before them), then one tool result per call.</summary>
    private static void AddCallTurn(ExtendedLLMInput input, string text, List<JObject> calls, int toolReplayChars)
    {
        input.Messages.Add(new LLMMessage()
        {
            Role = LLMRoles.Assistant,
            Content = text ?? "",
            ToolCalls = [.. calls.Select(c => new JObject
            {
                ["id"] = c["id"]?.ToString() ?? "",
                ["name"] = c["name"]?.ToString() ?? "",
                ["arguments"] = LLMMessageMapping.ArgumentsOrRaw(c["arguments"]),
            })],
        });
        foreach (JObject call in calls)
        {
            string resultText = ReplayedResultText(call, toolReplayChars);
            input.Messages.Add(new LLMMessage()
            {
                Role = LLMRoles.Tool,
                Content = resultText,
                ToolCallId = call["id"]?.ToString() ?? "",
                Name = call["name"]?.ToString() ?? "",
            });
        }
    }

    /// <summary>The text a saved call's result goes back to the model as. A call saved with the exact text the model was shown
    /// (<see cref="Services.ToolTurnRunner.ToolResultTextKey"/>) replays it verbatim, so the conversation the engine already holds stays a
    /// byte-identical prefix and a later turn prefills only what is new; past <see cref="ToolConstants.MaxReplayedResultTextChars"/> the
    /// same text is cut with the marker (the cut is deterministic, so the prefix re-stabilizes from there). A call saved before that (or run
    /// by hand) is re-serialized and cut to <see cref="ToolConstants.MaxReplayedToolResultChars"/>, as before; one with no result gets a stand-in.</summary>
    internal static string ReplayedResultText(JObject call, int toolReplayChars = ToolConstants.MaxReplayedResultTextChars)
    {
        int limit = call[Services.ToolTurnRunner.ToolResultTextKey]?.Type == JTokenType.String
            ? toolReplayChars : Math.Min(toolReplayChars, ToolConstants.MaxReplayedToolResultChars);
        return Cut(SavedResultText(call), limit);
    }

    /// <summary>The complete saved payload, before replay limits.</summary>
    internal static string SavedResultText(JObject call)
    {
        if (call[Services.ToolTurnRunner.ToolResultTextKey] is JValue { Type: JTokenType.String } exact)
        {
            return exact.ToString();
        }
        return call["result"] is { Type: not JTokenType.Null } result
            ? result.Type == JTokenType.String ? result.ToString() : result.ToString(Newtonsoft.Json.Formatting.None)
            : NoResultStandIn;
    }

    /// <summary>The characters a request with these instructions, messages and tool definitions carries: what <see cref="Services.Context.TokenCalibrationService"/>
    /// measures a model's tokens against. <paramref name="extra"/> adds messages a round appends to the input.</summary>
    internal long SentChars(IEnumerable<LLMMessage> extra = null)
    {
        // The prompt is counted once: when the messages already hold it as their system message, it is not counted again.
        long chars = Messages.Any(m => m.Role == LLMRoles.System) ? 0 : SystemPrompt?.Length ?? 0;
        foreach (LLMMessage message in Messages.Concat(extra ?? []))
        {
            chars += CharsOf(message);
        }
        return chars + Services.ContextWindowService.ToolDefinitionChars(Tools);
    }

    /// <summary>The characters one message adds to a request: its text and its calls.</summary>
    private static long CharsOf(LLMMessage message)
    {
        long chars = (message.Content?.Length ?? 0) + (message.ToolCallId?.Length ?? 0) + (message.Name?.Length ?? 0);
        foreach (JObject call in message.ToolCalls ?? [])
        {
            chars += call.ToString(Newtonsoft.Json.Formatting.None).Length;
        }
        return chars;
    }

    /// <summary>The characters <see cref="ReplayedResultText"/> produces for <paramref name="call"/>, without building the string: the
    /// context estimates (<see cref="Services.Compaction.CompactionPlanner"/>) count what a later request really carries.</summary>
    internal static int ReplayedResultChars(JObject call, int toolReplayChars = ToolConstants.MaxReplayedResultTextChars)
    {
        if (call[Services.ToolTurnRunner.ToolResultTextKey] is JValue { Type: JTokenType.String } exact)
        {
            return CutLength(exact.ToString().Length, toolReplayChars);
        }
        int length = call["result"] is { Type: not JTokenType.Null } result
            ? result.Type == JTokenType.String ? result.ToString().Length : result.ToString(Newtonsoft.Json.Formatting.None).Length
            : NoResultStandIn.Length;
        return CutLength(length, Math.Min(toolReplayChars, ToolConstants.MaxReplayedToolResultChars));
    }

    /// <summary>The stand-in result text of a call that recorded none.</summary>
    private const string NoResultStandIn = "{\"success\":false,\"error\":\"no result recorded\"}";

    /// <summary>The marker a cut result text ends with.</summary>
    private const string TruncatedMarker = "...[truncated]";

    /// <summary><paramref name="text"/> cut to <paramref name="maxChars"/> with <see cref="TruncatedMarker"/> when longer.</summary>
    private static string Cut(string text, int maxChars) => text.Length > maxChars ? text[..maxChars] + TruncatedMarker : text;

    /// <summary>The length <see cref="Cut"/> gives a text of <paramref name="length"/> characters.</summary>
    private static int CutLength(int length, int maxChars) => length > maxChars ? maxChars + TruncatedMarker.Length : length;

    /// <summary>A copy of this input for one more model round: the same settings and conversation, the given messages appended, and the given forced tool.</summary>
    public ExtendedLLMInput CloneForRound(IEnumerable<LLMMessage> appended, string forceToolId)
    {
        ExtendedLLMInput copy = (ExtendedLLMInput)MemberwiseClone();
        copy.Messages = [.. Messages, .. appended];
        copy.ForceToolId = forceToolId;
        return copy;
    }

    /// <summary>Creates an ExtendedLLMInput from an already-parsed conversation (eg
    /// <see cref="Hartsy.Extensions.LLMAssistant.WebAPI.ChatEndpoints.LLMAssistantVoiceTurnWS"/>'s optional
    /// <c>messages</c> request field, oldest first). Prepends <paramref name="systemPrompt"/> as a new leading
    /// system message unless <paramref name="messages"/> already opens with one; the same rule
    /// <c>HartsyInference.LLM.Generation.PromptBuilder.WithSystemPrompt</c> applies at the engine's own
    /// prompt-build layer, kept here too so this type's own invariant (see <see cref="SystemPrompt"/>'s doc:
    /// mirrored into <see cref="Messages"/>[0]) never ends up carrying two system turns into
    /// <see cref="Backends.HartsyLocalLLMProvider.BuildRequestAsync"/>, which trusts that invariant completely
    /// (it never sets <c>TextRequest.SystemPrompt</c>, on purpose; see that method's own comment). When
    /// <paramref name="messages"/> already opens with a system turn, <em>that turn's own content</em>, not
    /// <paramref name="systemPrompt"/>, is what gets mirrored into <see cref="SystemPrompt"/>, since the
    /// caller's own system message is what will actually reach the model.</summary>
    public static ExtendedLLMInput CreateFromMessages(List<LLMMessage> messages, string systemPrompt = null, string model = null)
    {
        List<LLMMessage> effective = messages is { Count: > 0 } ? [.. messages] : [];
        bool opensWithSystem = effective.Count > 0 && effective[0].Role == LLMRoles.System;
        if (!opensWithSystem && !string.IsNullOrEmpty(systemPrompt))
        {
            effective.Insert(0, new LLMMessage() { Role = LLMRoles.System, Content = systemPrompt });
        }
        return new ExtendedLLMInput()
        {
            Model = model,
            SystemPrompt = opensWithSystem ? effective[0].Content : systemPrompt,
            Messages = effective,
            // The last USER turn, not messages[^1] -- the conversation's own last entry may be a tool result or
            // an assistant turn (eg a client replaying history right after an earlier native tool call).
            UserMessage = effective.LastOrDefault(m => m.Role == LLMRoles.User)?.Content
        };
    }
}

/// <summary>A single message in a conversation, used by the chat endpoint when reconstructing
/// LLM input from saved thread history.</summary>
public class ChatMessageData
{
    /// <summary>The message's chat role (user/assistant/system).</summary>
    public string Role { get; set; }
    /// <summary>The message text.</summary>
    public string Content { get; set; }
    /// <summary>The message's persisted id within its thread.</summary>
    public string Id { get; set; }
    /// <summary>Media URLs persisted on the saved message (eg user-attached images). Built into
    /// <see cref="LLMMessage.Media"/> when the chat endpoint constructs the LLM input.</summary>
    public List<LLMMediaAttachment> Media { get; set; }
    /// <summary>Tool calls an assistant message made, each <c>{id, name, arguments, result}</c>; null for a plain turn.</summary>
    public List<JObject> ToolCalls { get; set; }
    /// <summary>The message's rounds in order, each <c>{text, toolCallIds}</c>, so a replay keeps each round's prose and calls
    /// together; null when the message was saved without them.</summary>
    public List<JObject> Rounds { get; set; }

    /// <summary>A shallow copy: changing the copy's text or fields leaves this message as it is (the lists are shared).</summary>
    public ChatMessageData Copy() => (ChatMessageData)MemberwiseClone();
}
