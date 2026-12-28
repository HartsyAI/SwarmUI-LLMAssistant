using System.IO;
using System.Text.Json;
using HartsyInference.Engine;
using HartsyInference.LLM.GlmLoop;
using HartsyInference.LLM.Hy4Flash;
using HartsyInference.LLM.Ling33Flash;
using HartsyInference.ModelAssets.Checkpoints;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Expose the host text routes only on a CPU backend with an explicit per-load budget.</summary>
internal static class StreamingText
{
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
            || info.IndexPath is null || info.TokenizerPath is null)
        {
            return false;
        }
        return HfCheckpointDirectory.WeightFiles(info.Root).Count > 0;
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
