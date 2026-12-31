using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using HartsyInference.Engine;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.Services;
using SwarmUI.Backends;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class StreamingTextTests
{
    [Fact]
    public void LocalGenerationClaimsDeferMemoryCleanupAndUpdateReleaseTime()
    {
        HartsyLocalLLMProvider provider = new() { Status = BackendStatus.RUNNING };
        BackendHandler.BackendData data = new() { AbstractBackend = provider };
        int unloaded = 0;
        bool Unload()
        {
            unloaded++;
            return true;
        }

        using (var first = new HartsyLocalLLMProvider.GenerationClaim(data))
        {
            using (var second = new HartsyLocalLLMProvider.GenerationClaim(data))
            {
                Assert.Equal(2, data.Usages);
                Assert.True(data.CheckIsInUseAtAll);
                Assert.False(HartsyLocalLLMProvider.FreeIdleMemory(data, Unload));
            }
            Assert.Equal(1, data.Usages);
            Assert.False(HartsyLocalLLMProvider.FreeIdleMemory(data, Unload));
            data.TimeLastRelease = -1;
        }

        Assert.Equal(0, data.Usages);
        Assert.True(data.TimeLastRelease >= 0);
        Assert.True(HartsyLocalLLMProvider.FreeIdleMemory(data, Unload));
        Assert.Equal(1, unloaded);
    }

    private const string NativeMistralParams = """
        {
          "dim": 32, "hidden_dim": 64, "vocab_size": 256,
          "max_position_embeddings": 512, "n_layers": 5,
          "n_heads": 4, "n_kv_heads": 1, "head_dim": 8, "norm_eps": 0.00001,
          "layer_naming_convention": "megatron", "nope": "nope",
          "ffn_type": "squared_relu", "squared_relu_tanh_clamp_scale": 16,
          "hybrid_layer_pattern": "M-*EM",
          "dsa": {"n_heads": 2, "head_dim": 8, "topk": 32, "sharing": "off,off,full,off,off"},
          "gdp": {
            "n_qk_heads": 2, "n_v_heads": 2, "qk_head_dim": 8, "v_head_dim": 4,
            "conv_kernel_size": 4, "num_householder": 3, "output_gate": "mamba2",
            "decay": {"activation": "softplus", "lower_bound": null}
          },
          "moe": {
            "num_experts": 16, "num_experts_per_tok": 3, "expert_hidden_dim": 64, "expert_latent_dim": 32,
            "routed_scale": 3.16, "renorm_strategy": "NORMALIZED_SIGMOID", "experts_fake_quant": "mxfp4",
            "router_bias_space": "score"
          },
          "residual": {"wide_residual": {"num_residuals": 3, "retention": {"max_forget": 0.1}}}
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeMistralRequiresCpuOptInAndRoutesTheRecognizedCheckpoint(bool indexed)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string dir = root.CreateSubdirectory("release").FullName;
            string weight = Path.Combine(dir, "Mistral5-Nano.safetensors");
            string tokenizer = Path.Combine(dir, "tekken.json");
            string parameters = Path.Combine(dir, "params.json");
            File.WriteAllBytes(weight, new byte[12]);
            File.WriteAllText(parameters, NativeMistralParams);
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.WriteAllText(tokenizer, "{}");
            if (indexed)
            {
                File.WriteAllBytes(Path.Combine(dir, "part2.safetensors"), new byte[8]);
                File.WriteAllText(Path.Combine(dir, "consolidated.safetensors.index.json"), """
                    {"weight_map":{"embed":"Mistral5-Nano.safetensors","head":"part2.safetensors"}}
                    """);
            }

            Assert.Empty(LocalModelDiscovery.Scan([root.FullName]));
            var entry = Assert.Single(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            Assert.Equal("release", entry.Id);
            Assert.Equal(indexed ? dir : weight, entry.FullPath);
            Assert.Equal(entry.Id, LocalModelDiscovery.IdFor(entry.FullPath, [root.FullName]));
            Assert.Equal(LocalModelDiscovery.Mistral5Family, entry.Checkpoint.Family);
            // Both the single-file and indexed fixtures are missing the vision encoder.
            // Exercise the published engine probe used by discovery as well as admission.
            Assert.False(TextService.InputCapabilities(entry.FullPath).Images);
            Assert.Equal(512, entry.Checkpoint.ContextLength);
            Assert.Equal(indexed ? 20L : 12L, entry.Checkpoint.SizeBytes);

            File.WriteAllBytes(Path.Combine(dir, "stale.safetensors"), new byte[2]);
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.Delete(Path.Combine(dir, "stale.safetensors"));
            File.WriteAllText(parameters, """{"hybrid_layer_pattern":"M","gdp":{},"dsa":{}}""");
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("hy_v4_flash", "hy4-flash-int4.safetensors")]
    [InlineData("glm_loop", "glm-5-4-mxfp8.safetensors")]
    [InlineData("bailing_moe_v3_vl", "model.safetensors")]
    public void SingleFileNeedsTokenizerAndNoStaleIndexOrOtherWeights(string family, string name)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string dir = root.CreateSubdirectory("release").FullName;
            File.WriteAllText(Path.Combine(dir, "config.json"), $$"""{"model_type":"{{family}}"}""");
            string shard = Path.Combine(dir, "model-00001-of-00002.safetensors");
            File.WriteAllBytes(shard, new byte[12]);
            File.WriteAllText(Path.Combine(dir, "tokenizer.json"), "{}");
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.Move(shard, Path.Combine(dir, name));
            Assert.Empty(LocalModelDiscovery.Scan([root.FullName]));
            var row = Assert.Single(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            Assert.Equal(family, row.Checkpoint.Family);
            Assert.Equal(12L, row.Checkpoint.SizeBytes);
            File.Delete(Path.Combine(dir, "tokenizer.json"));
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.WriteAllText(Path.Combine(dir, "tokenizer.json"), "{}");
            File.WriteAllBytes(Path.Combine(dir, "extra.safetensors"), new byte[10]);
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
            File.WriteAllText(Path.Combine(dir, "model.safetensors.index.json"), """
                {"weight_map":{"embed":"extra.safetensors"}}
                """);
            Assert.Empty(LocalModelDiscovery.ScanWithStreaming([root.FullName]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedDevicesPageTheSameRowsAndRefreshEachIndexOnce(bool cpuFirst)
    {
        int streamedScans = 0, ordinaryScans = 0;
        LocalModelDiscovery.Entry gguf = new("first.gguf", "first.gguf");
        LocalModelDiscovery.Entry extra = new("first-GLM", "first-GLM",
            new("first-GLM", "first-GLM", "first-GLM", 1, "MXFP8", 512, "glm_loop"));
        LocalModelDiscovery.Entry other = new("unrelated.gguf", "unrelated.gguf");
        LocalModelCatalog ordinary = new(_ => { }, (_, _, _) =>
        {
            ordinaryScans++;
            return [gguf, other];
        });
        LocalModelCatalog streamed = new(_ => { }, (_, _, _) =>
        {
            streamedScans++;
            return streamedScans == 1 ? [gguf, other] : [gguf, other, extra];
        });
        LocalModelCatalog[] devices = cpuFirst ? [streamed, ordinary, ordinary] : [ordinary, ordinary, streamed];
        try
        {
            await Task.WhenAll(devices.Select(catalog => catalog.Open(["root"]).Completion));
            await HartsyLocalLLMProvider.PickerPageAsync(devices, streamed, ["root"], "first", 0, 1, "", "", true);
            await Task.WhenAll(devices.Select(catalog => catalog.Open(["root"]).Completion));
            var first = await HartsyLocalLLMProvider.PickerPageAsync(devices, streamed, ["root"], "first", 0, 1, "", "", false);
            Assert.Equal(gguf, Assert.Single(first.Rows));
            Assert.Equal(2, first.Next);
            var last = await HartsyLocalLLMProvider.PickerPageAsync(devices, streamed, ["root"], "first", first.Next, 1, "", "", false);
            Assert.Equal(-1, last.Next);
            Assert.Empty(HartsyLocalLLMProvider.VisibleRows(last.Rows, false));
            Assert.Equal(extra, Assert.Single(HartsyLocalLLMProvider.VisibleRows(last.Rows, true)));
            var plain = await HartsyLocalLLMProvider.PickerPageAsync([ordinary], streamed, ["root"], "first", 0, 1, extra.Id, "", false);
            Assert.Equal(-1, plain.Next);
            Assert.Equal(gguf, Assert.Single(plain.Rows));
            Assert.Equal(2, ordinaryScans);
            Assert.Equal(2, streamedScans);
        }
        finally
        {
            ordinary.Stop();
            streamed.Stop();
        }
    }

    [Theory]
    [InlineData(512, -1, 4096, 64)]
    [InlineData(2048, -1, 4096, 64)]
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
        Assert.Equal(expected, StreamingText.FitDefaultReply(request, context, useDefault: true).MaxTokens);
        Assert.Equal(requested, request.MaxTokens);
    }

    [Fact]
    public void Explicit4096IsNotShortenedByEitherPlanningOrGeneration()
    {
        LLMModelInfo model = new() { Id = "local", ContextLength = 512 };
        StreamingText.MarkTextOnly(model);
        JObject parameters = new() { ["maxTokens"] = 4096 };
        int limit = ChatEndpoints.ReplyTokens(model, parameters, 4096);
        Assert.Equal(4096, limit);
        ExtendedLLMInput input = new();
        ChatEndpoints.ApplyParameters(input, parameters, 0, limit);
        TextRequest request = new() { Messages = [], MaxTokens = input.MaxTokens };
        Assert.Equal(4096, StreamingText.FitDefaultReply(request, model.ContextLength, input.UseDefaultReplyLimit).MaxTokens);
        ChatEndpoints.ApplyParameters(input, parameters, 0, -1);
        Assert.Equal(64, StreamingText.FitDefaultReply(request, model.ContextLength, input.UseDefaultReplyLimit).MaxTokens);
    }

    [Fact]
    public void NativeImageCapableCheckpointAdmitsOnlyOneCurrentStillOnCpu()
    {
        LLMMediaAttachment still = new() { Data = "still.png", MediaType = "image/png" };
        LLMMessage turn = new() { Role = LLMRoles.User, Media = [still] };
        ExtendedLLMInput input = new() { Messages = [turn] };
        bool supportsImages = true;
        int probes = 0;
        bool Probe()
        {
            probes++;
            return supportsImages;
        }

        Assert.NotNull(StreamingText.Rejection(input, "cpu"));
        Assert.NotNull(StreamingText.Rejection(input, "cuda:0", Probe));
        input.ForceToolId = "some-tool";
        Assert.NotNull(StreamingText.Rejection(input, "cpu", Probe));
        input.ForceToolId = null;
        turn.Media.Add(still);
        Assert.NotNull(StreamingText.Rejection(input, "cpu", Probe));
        turn.Media = [new LLMMediaAttachment { Data = "clip.mp4", MediaType = "video/mp4" }];
        Assert.NotNull(StreamingText.Rejection(input, "cpu", Probe));
        turn.Media = [new LLMMediaAttachment { Data = "", MediaType = "image/png" }];
        Assert.NotNull(StreamingText.Rejection(input, "cpu", Probe));
        Assert.Equal(0, probes);

        turn.Media = [still];
        Assert.Null(StreamingText.Rejection(input, "cpu", Probe));
        supportsImages = false;
        Assert.NotNull(StreamingText.Rejection(input, "cpu", Probe));
        Assert.Equal(2, probes);

        input.Messages.Add(new LLMMessage { Role = LLMRoles.User, Content = "A later text turn" });
        Assert.Null(StreamingText.Rejection(input, "cpu", Probe));
        Assert.Equal(2, probes);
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
