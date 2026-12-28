using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using HartsyInference.Engine;
using HartsyInference.Engine.Requests;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class StreamingTextTests
{
    [Theory]
    [InlineData(512, -1, 4096, 64)]
    [InlineData(2048, 4096, 128, 64)]
    [InlineData(512, 0, 32, 64)]
    [InlineData(512, 12, 4096, 12)]
    [InlineData(2048, -1, 128, 128)]
    public void WorkingWindowReservesTheSameReplyThatChatSends(int window, int requested, int saved, int expected)
    {
        LLMModelInfo model = new() { Id = "local", ContextLength = window };
        JObject parameters = new() { ["maxTokens"] = saved };
        JObject thread = new() { [ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = window } };
        Assert.Equal(4096, ChatEndpoints.ReplyTokens(model, null, -1));
        StreamingText.MarkTextOnly(model);
        int limit = ChatEndpoints.ReplyTokens(model, parameters, requested);
        ModelContextProfile profile = ContextProfileService.WithReplyReservation(ModelContextProfile.Defaults, model.Id, null, thread, limit);
        ExtendedLLMInput input = new();
        ChatEndpoints.ApplyParameters(input, parameters, 0, limit);
        Assert.Equal(expected, profile.ReserveOutputTokens);
        Assert.Equal(expected, input.MaxTokens);
        Assert.True(input.MaxTokens < window);
    }

    [Theory]
    [InlineData(512, 4096, 64)]
    [InlineData(2048, 4096, 64)]
    [InlineData(16384, 4096, 4096)]
    [InlineData(512, 1, 1)]
    [InlineData(2048, 256, 256)]
    public void ShortContextsFitTheGeneralDefaultAndKeepOtherLimits(int context, int requested, int expected)
    {
        TextRequest request = new() { Messages = [], MaxTokens = requested };
        Assert.Equal(expected, StreamingText.FitDefaultReply(request, context).MaxTokens);
        Assert.Equal(requested, request.MaxTokens);
    }

    [Fact]
    public void StreamedTextRejectsUnsupportedInputsBeforeEvictionOrMediaDecode()
    {
        ExtendedLLMInput input = new();
        Assert.Null(StreamingText.Rejection(input, "cpu"));
        Assert.NotNull(StreamingText.Rejection(input, "cuda:0"));
        input.ForceToolId = "forced";
        Assert.NotNull(StreamingText.Rejection(input, "cpu"));
        input.ForceToolId = null;
        input.Messages.Add(new() { Role = LLMRoles.User, Media = [new()] });
        Assert.NotNull(StreamingText.Rejection(input, "cpu"));
        LLMModelInfo info = new();
        StreamingText.MarkTextOnly(info);
        Assert.False(info.SupportsTools);
        Assert.Equal("false", info.Metadata["vision"]);
        Assert.Equal("false", info.Metadata["video"]);
        Assert.Equal("cpu", info.Metadata["devices"]);
    }

    [Theory]
    [InlineData("cpu", 16384, true)]
    [InlineData("cuda", 8192, false)]
    [InlineData("vulkan", 8192, false)]
    [InlineData("cpu", -1, false)]
    [InlineData("cpu", 0, false)]
    public void OnlyPositiveCpuBudgetsEnableStreaming(string device, int budget, bool enabled)
    {
        EngineOptions options = new();
        Assert.Equal(enabled, StreamingText.Configure(options, device, budget));
        long? expected = enabled ? (long)budget << 20 : null;
        Assert.Equal(expected, options.Hy4FlashStreamingBudgetBytes);
        Assert.Equal(expected, options.Ling33FlashStreamingBudgetBytes);
        Assert.Equal(expected, options.Glm54StreamingBudgetBytes);
    }

    [Theory]
    [InlineData("hy_v4_flash", "BF16", 16384)]
    [InlineData("hy_v4_flash", "INT4", 16384)]
    [InlineData("bailing_moe_v3_vl", "FP8", 2048)]
    [InlineData("glm_loop", "MXFP8", 512)]
    public void OnlyEnabledCatalogSeesIndexedTextFolders(string family, string precision, int limit)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string dir = root.CreateSubdirectory("release").FullName;
            string quant = precision == "INT4" ? """
                ,"quantization_config":{"quant_method":"compressed-tensors","config_groups":{"experts":{"weights":{"num_bits":4}}}}
                """ : "";
            File.WriteAllText(Path.Combine(dir, "config.json"), $$$"""
                {"model_type":"{{{family}}}","max_position_embeddings":131072{{{quant}}} }
                """);
            File.WriteAllText(Path.Combine(dir, "tokenizer.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "model.safetensors.index.json"), """
                {"weight_map":{"embed.weight":"a.safetensors","other.weight":"b.safetensors"}}
                """);
            File.WriteAllBytes(Path.Combine(dir, "a.safetensors"), new byte[10]);
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.WriteAllBytes(Path.Combine(dir, "b.safetensors"), new byte[12]);
            Assert.Empty(LocalModelDiscovery.Scan([root.FullName]));
            LocalModelDiscovery.Entry entry = Assert.Single(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            Assert.Equal("release", entry.Id);
            Assert.Equal(family, entry.Checkpoint.Family);
            Assert.Equal(limit, entry.Checkpoint.ContextLength);
            Assert.Equal(precision, entry.Checkpoint.Quantization);
            Assert.Equal(22L, entry.Checkpoint.SizeBytes);
            File.WriteAllBytes(Path.Combine(dir, "single.gguf"), new byte[5]);
            Assert.Null(Assert.Single(LocalModelDiscovery.ScanWithStreaming([root.FullName])).Checkpoint);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
