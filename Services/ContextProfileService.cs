using Hartsy.Extensions.LLMAssistant;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>The settings that decide when and how a conversation is compacted, for one model. Each value comes from the first layer that sets it, from the top:
/// a chat's own override, then the model's entry in the admin's <c>modelContext</c>, then the global <c>parameters</c>, then the built-in default.</summary>
/// <param name="AutoCompact">Whether the conversation is compacted on its own when it reaches <paramref name="CompactThreshold"/>.</param>
/// <param name="CompactThreshold">The share of the window that triggers compaction, in (0, 1].</param>
/// <param name="KeepRecentMessages">How many of the newest messages a compaction leaves as they are.</param>
/// <param name="SummaryMaxTokens">The most tokens a summary may take.</param>
/// <param name="ReserveOutputTokens">Room kept back for the reply: the history is trimmed so the request leaves it. 0 keeps none back.</param>
/// <param name="ToolReplayChars">How many characters of a tool result a later request replays.</param>
/// <param name="MemoryBudgetChars">How many characters of long-term memory notes a turn's prompt may carry.</param>
/// <param name="SmartTools">In chat, offer relevant built-in tools for recognized requests.</param>
public sealed record ModelContextProfile(bool AutoCompact, double CompactThreshold, int KeepRecentMessages, int SummaryMaxTokens,
    int ReserveOutputTokens = 0, int ToolReplayChars = ToolConstants.MaxReplayedResultTextChars, int MemoryBudgetChars = MemoryRecall.PromptBudgetChars, int ContextWindow = 0, bool SmartTools = false)
{
    /// <summary>The profile with nothing set: what every model had before per-model settings existed.</summary>
    public static ModelContextProfile Defaults { get; } = new(true, CompactionPlanner.DefaultThreshold, CompactionPlanner.KeepRecentMessages, CompactionService.SummaryMaxTokens);
}

/// <summary>Resolves a <see cref="ModelContextProfile"/> for a model and chat. Layers, lowest to highest: the built-in defaults; the global
/// <c>parameters.autoCompact</c> and <c>parameters.compactThreshold</c> (what every model used so far); an admin's per-model entry under <see cref="ModelsKey"/>
/// in the shared settings; the chat's own override under <see cref="ThreadKey"/>. A value that is out of range is ignored, so a bad entry falls back to the layer below.</summary>
public static class ContextProfileService
{
    /// <summary>The settings key of the per-model map: <c>{ "&lt;model id&gt;": { autoCompact, compactThreshold, keepRecentMessages, summaryMaxTokens, ... } }</c>. An admin's entries sit in the shared settings;
    /// a user's own entries, in their personal settings, apply to that user's chats (the profile reads the merged settings).</summary>
    public const string ModelsKey = "modelContext";

    /// <summary>The thread key of a chat's own override, with the same fields as a model's entry.</summary>
    public const string ThreadKey = "contextProfile";

    /// <summary>A model or chat-specific working window is an opt-in budget for both prompt and reply.</summary>
    internal static bool HasWorkingWindow(string modelId, JObject settings, JObject thread)
    {
        bool valid(JToken token) => token?.Type == JTokenType.Integer && token.Value<int>() is >= 1 and <= 2000000;
        return valid(thread?[ThreadKey]?["contextWindow"]) || (!string.IsNullOrEmpty(modelId) && valid(settings?[ModelsKey]?[modelId]?["contextWindow"]));
    }

    /// <summary>Reserve the actual maximum reply when a model or chat has an explicit working window.</summary>
    internal static ModelContextProfile WithReplyReservation(ModelContextProfile profile, string modelId, JObject settings, JObject thread, int maxTokens)
        => HasWorkingWindow(modelId, settings, thread) ? profile with { ReserveOutputTokens = Math.Max(profile.ReserveOutputTokens, maxTokens > 0 ? maxTokens : LLMs.ExtendedLLMInput.DefaultMaxTokens) } : profile;

    /// <summary>The profile for <paramref name="modelId"/> in <paramref name="thread"/>, given the caller's merged <paramref name="settings"/>. A null model id, settings or thread
    /// leaves that layer out.</summary>
    public static ModelContextProfile Resolve(string modelId, JObject settings, JObject thread = null)
    {
        ModelContextProfile profile = ModelContextProfile.Defaults;
        profile = Apply(profile, settings?["parameters"] as JObject, globalLayer: true);
        if (!string.IsNullOrEmpty(modelId) && settings?[ModelsKey] is JObject models && models[modelId] is JObject own)
        {
            profile = Apply(profile, own);
        }
        if (thread?[ThreadKey] is JObject chat)
        {
            profile = Apply(profile, chat);
        }
        return profile;
    }

    /// <summary>Use discovery by default only when the native local template advertises tools.
    /// Explicit chat and model choices, including false, take priority.</summary>
    internal static ModelContextProfile WithToolDefault(ModelContextProfile profile, LLMs.LLMModelInfo info, JObject modelEntry, JObject thread = null)
    {
        if (thread?[ThreadKey]?["smartTools"]?.Type == JTokenType.Boolean || modelEntry?["smartTools"]?.Type == JTokenType.Boolean)
        {
            return profile;
        }
        return profile with { SmartTools = info is { Provider: "hartsy-local", SupportsTools: true } };
    }

    /// <summary>The fields a per-model or chat entry may set, with the range each must be in. Anything outside it is dropped by <see cref="CleanEntry"/>.</summary>
    public static readonly (string Key, double Min, double Max)[] EntryFields =
    [
        ("compactThreshold", 0.0001, 1),
        ("keepRecentMessages", 1, 64),
        ("summaryMaxTokens", 200, 8000),
        ("reserveOutputTokens", 0, 131072),
        ("toolReplayChars", 200, 100000),
        ("memoryBudgetChars", 500, 100000),
        ("contextWindow", 0, 2000000),
    ];

    /// <summary>A copy of <paramref name="values"/> holding only the fields a model entry may set, each in range (<c>autoCompact</c> and <c>smartTools</c> must be booleans, the rest
    /// whole numbers except <c>compactThreshold</c>). Null values and out-of-range ones are dropped, so a bad entry can never reach the profile. The result is
    /// empty when nothing valid was given.</summary>
    public static JObject CleanEntry(JObject values)
    {
        JObject clean = [];
        if (values is null)
        {
            return clean;
        }
        if (values["autoCompact"] is JValue { Type: JTokenType.Boolean } auto)
        {
            clean["autoCompact"] = auto.Value<bool>();
        }
        if (values["smartTools"] is JValue { Type: JTokenType.Boolean } smart)
        {
            clean["smartTools"] = smart.Value<bool>();
        }
        foreach ((string key, double min, double max) in EntryFields)
        {
            if (values[key] is not JValue { Type: JTokenType.Integer or JTokenType.Float } value)
            {
                continue;
            }
            double number = value.Value<double>();
            if (number < min || number > max || (key != "compactThreshold" && number != Math.Truncate(number)))
            {
                continue;
            }
            clean[key] = key == "compactThreshold" ? new JValue(Math.Round(number, 4)) : new JValue((int)number);
        }
        return clean;
    }

    /// <summary>One layer laid over <paramref name="profile"/>. The global layer reads the existing <c>parameters</c> names; a per-model or chat layer reads the fields of <see cref="ModelContextProfile"/>.</summary>
    private static ModelContextProfile Apply(ModelContextProfile profile, JObject layer, bool globalLayer = false)
    {
        if (layer is null)
        {
            return profile;
        }
        bool auto = Bool(layer, "autoCompact") ?? profile.AutoCompact;
        double threshold = Number(layer, "compactThreshold") is double t && t > 0 && t <= 1 ? t : profile.CompactThreshold;
        int keep = profile.KeepRecentMessages;
        int summary = profile.SummaryMaxTokens;
        int reserve = profile.ReserveOutputTokens;
        int replay = profile.ToolReplayChars;
        int memory = profile.MemoryBudgetChars;
        int window = profile.ContextWindow;
        window = Integer(layer, "contextWindow") is int w && w >= 1 && w <= 2000000 ? w : window;
        if (!globalLayer)
        {
            keep = Integer(layer, "keepRecentMessages") is int k && k >= 1 && k <= 64 ? k : keep;
            summary = Integer(layer, "summaryMaxTokens") is int s && s >= 200 && s <= 8000 ? s : summary;
            reserve = Integer(layer, "reserveOutputTokens") is int r && r >= 0 && r <= 131072 ? r : reserve;
            replay = Integer(layer, "toolReplayChars") is int c && c >= 200 && c <= 100000 ? c : replay;
            memory = Integer(layer, "memoryBudgetChars") is int m && m >= 500 && m <= 100000 ? m : memory;
        }
        bool smartTools = globalLayer ? profile.SmartTools : Bool(layer, "smartTools") ?? profile.SmartTools;
        return new ModelContextProfile(auto, threshold, keep, summary, reserve, replay, memory, window, smartTools);
    }

    /// <summary>A boolean field, or null when it is missing or not a boolean.</summary>
    private static bool? Bool(JObject layer, string key) => layer[key] is JValue { Type: JTokenType.Boolean } value ? value.Value<bool>() : null;

    /// <summary>A number field, or null when it is missing or not a number.</summary>
    private static double? Number(JObject layer, string key) => layer[key] is JValue { Type: JTokenType.Float or JTokenType.Integer } value ? value.Value<double>() : null;

    /// <summary>A whole-number field, or null when it is missing or not an integer.</summary>
    private static int? Integer(JObject layer, string key) => layer[key] is JValue { Type: JTokenType.Integer } value ? value.Value<int>() : null;
}
