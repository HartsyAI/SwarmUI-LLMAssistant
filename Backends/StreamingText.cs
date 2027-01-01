using System.IO;
using System.Text.Json;
using Hartsy.Extensions.LLMAssistant.LLMs;
using HartsyInference.Engine;
using HartsyInference.Engine.Requests;
using HartsyInference.LLM.GlmLoop;
using HartsyInference.LLM.Hy4Flash;
using HartsyInference.LLM.Ling33Flash;
using HartsyInference.ModelAssets.Checkpoints;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Expose the host text routes only on a CPU backend with an explicit per-load budget.</summary>
internal static class StreamingText
{
    // Swarm sends the general 4,096-token default even on the short-context CPU routes.
    private static int DefaultReply(int context) => context is > 0 and <= ExtendedLLMInput.DefaultMaxTokens
        ? Math.Min(64, Math.Max(1, context / 2)) : ExtendedLLMInput.DefaultMaxTokens;

    internal static TextRequest FitDefaultReply(TextRequest request, int context, bool useDefault)
        => useDefault && request.MaxTokens == ExtendedLLMInput.DefaultMaxTokens
            ? request with { MaxTokens = DefaultReply(context) }
            : request;

    internal static string Rejection(ExtendedLLMInput input, string device, Func<bool> supportsSingleImage = null)
    {
        if (device != "cpu")
        {
            return "Select the CPU device for a streamed text checkpoint.";
        }
        if (input.Tools is { Count: > 0 } || !string.IsNullOrEmpty(input.ForceToolId))
        {
            return "Turn off tools for streamed text checkpoints.";
        }
        if (input.Messages?.FindLast(m => m.Role == LLMRoles.User)?.Media is { Count: > 0 } media)
        {
            if (supportsSingleImage is null)
            {
                return "Remove image and video attachments for streamed text checkpoints.";
            }
            if (media is not [{ IsVideo: false, Data.Length: > 0 }] || !supportsSingleImage())
            {
                return "This Mistral 5 checkpoint requires a supported vision encoder and one still image on the last user turn.";
            }
        }
        return null;
    }

    internal static void MarkTextOnly(LLMModelInfo info)
    {
        info.DefaultReplyTokens = DefaultReply(info.ContextLength);
        info.SupportsTools = false;
        info.Metadata["vision"] = "false";
        info.Metadata["video"] = "false";
        info.Metadata["devices"] = "cpu";
    }

    internal static bool Configure(EngineOptions options, string device, int budgetMiB)
    {
        long? bytes = device == "cpu" && budgetMiB > 0 ? (long)budgetMiB << 20 : null;
        options.Hy4FlashStreamingBudgetBytes = bytes;
        options.Ling33FlashStreamingBudgetBytes = bytes;
        options.Glm54StreamingBudgetBytes = bytes;
        return bytes.HasValue;
    }

    // Check only filenames during discovery. The engine checks the release, tensor inventory and free RAM at load time.
    internal static bool IsSupported(HfCheckpointInfo info)
    {
        if (info.ModelType is not (Hy4FlashConfig.ModelType or Ling33FlashTextModel.ModelType or GlmLoopTextModel.ModelType)
            || info.TokenizerPath is null)
        {
            return false;
        }
        IReadOnlyList<string> weights = HfCheckpointDirectory.WeightFiles(info.Root);
        if (info.IndexPath is not null)
        {
            // A stale index alongside a new packed file must never select the old shards silently.
            return weights.Count > 0 && Directory.EnumerateFiles(info.Root, "*.safetensors").Count() == weights.Count;
        }
        return weights.Count == 1 && ShardSetDiscovery.Resolve(weights[0]).Count == 1;
    }

    internal static (string Precision, int Context) Describe(HfCheckpointInfo info, int declared)
    {
        (string label, int limit) = info.ModelType switch
        {
            Hy4FlashConfig.ModelType => (HyPrecision(info.ConfigPath), 16384),
            Ling33FlashTextModel.ModelType => ("FP8", 2048),
            GlmLoopTextModel.ModelType => ("MXFP8", 512),
            _ => throw new ArgumentException("Unknown streamed text family.", nameof(info)),
        };
        return (label, declared > 0 ? Math.Min(limit, declared) : limit);
    }

    private static string HyPrecision(string configPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(configPath));
        if (!doc.RootElement.TryGetProperty("quantization_config", out JsonElement quant)
            || quant.ValueKind != JsonValueKind.Object)
        {
            return "BF16";
        }
        if (quant.TryGetProperty("config_groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty group in groups.EnumerateObject())
            {
                if (group.Value.ValueKind == JsonValueKind.Object && group.Value.TryGetProperty("weights", out JsonElement weights)
                    && weights.ValueKind == JsonValueKind.Object && weights.TryGetProperty("num_bits", out JsonElement bits)
                    && bits.ValueKind == JsonValueKind.Number && bits.TryGetInt32(out int count) && count == 4)
                {
                    return "INT4";
                }
            }
        }
        return "quantized";
    }
}
