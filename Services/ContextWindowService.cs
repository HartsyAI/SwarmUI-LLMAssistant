using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>How many tokens a conversation may hold. The window is what the user set, else what the model's listing says
/// (<see cref="LLMModelInfo.ContextLength"/>: a GGUF header, a checkpoint config, or the endpoint's own field), else unknown (0),
/// and an unknown window is never guessed: callers show counts without a percentage and do not compact on their own.</summary>
public static class ContextWindowService
{
    /// <summary>The window in tokens for <paramref name="model"/>, or 0 when neither the settings nor the model say.
    /// A chat or model profile takes precedence over the global context window and the model's advertised figure.</summary>
    public static int Resolve(LLMModelInfo model, JObject settings, JObject thread = null)
    {
        int profileWindow = ContextProfileService.Resolve(model?.Id, settings, thread).ContextWindow;
        if (profileWindow > 0)
        {
            return profileWindow;
        }
        int overrideTokens = (settings?["parameters"] as JObject)?.Value<int?>("contextWindow") ?? 0;
        if (overrideTokens > 0)
        {
            return overrideTokens;
        }
        return model is { ContextLength: > 0 } ? model.ContextLength : 0;
    }

    /// <summary>Reuse an already allocated local cache when an image job just competed for memory, or the model
    /// needed an upload retry. Allocations can grow, so never substitute this for the advertised or user-set window.
    /// Unknown windows, ambiguous slots, manual settings and ordinary text chats retain the usual policy.</summary>
    internal static int ResidentTarget(LLMModelInfo model, JObject settings, ModelContextProfile profile, List<JObject> path)
    {
        if (model is not { Provider: "hartsy-local", IsLoaded: true, ResidentKvTokens: > 0 }
            || model.ContextLength <= model.ResidentKvTokens || !profile.AutoCompact || profile.ContextWindow > 0
            || (settings?["parameters"] as JObject)?.Value<int?>("contextWindow") > 0)
        {
            return 0;
        }
        bool imageJob = path.TakeLast(Math.Max(2, profile.KeepRecentMessages)).Any(message =>
            message["toolCalls"] is JArray calls && calls.OfType<JObject>().Any(call => call.Value<string>("name") == ToolConstants.GenerateImage));
        return imageJob || model.RetriedUpload ? model.ResidentKvTokens : 0;
    }

    /// <summary>A token count for <paramref name="text"/> from its length alone (about four characters a token), for the places that cannot
    /// ask a tokenizer. Counts the text as it would be sent, so it is a little low for code and a little high for prose.</summary>
    public static int EstimateTokens(string text) => string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);

    /// <summary>Estimate the tool payload from the same function schemas the remote provider sends. Local templates can format them differently.</summary>
    public static long ToolDefinitionChars(IEnumerable<JObject> tools)
    {
        JArray definitions = Backends.RemoteOpenAILLMProvider.BuildOpenAITools(tools ?? []);
        return definitions.Count == 0 ? 0 : definitions.ToString(Newtonsoft.Json.Formatting.None).Length;
    }
}
