using DispatchModelSpec = HartsyInference.Engine.Dispatch.ModelSpec;
using FreneticUtilities.FreneticDataSyntax;
using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using HartsyInference.Engine;
using HartsyInference.Engine.Dispatch;
using HartsyInference.Engine.Placement;
using HartsyInference.Engine.Planning.Memory;
using HartsyInference.Engine.Requests;
using Xunit;
using LocalSettings = Hartsy.Extensions.LLMAssistant.Backends.HartsyLocalLLMProvider.HartsyLocalLLMProviderSettings;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class LocalMemoryTests
{
    [Theory]
    [InlineData("auto", " Vulkan:2, cuda:2, cuda:1 ", "0,2,1", "vulkan,vulkan,cuda", "vulkan:2")]
    [InlineData("auto", "cuda:2,vulkan:2", "0,2", "cuda,cuda", "cuda:2")]
    [InlineData("cuda", "vulkan:0,cuda:1", "1", "cuda", "cuda:1")]
    [InlineData("vulkan", "cuda:2,vulkan:1,vulkan:0", "0,1", "vulkan,vulkan", "vulkan:1")]
    public async Task RestrictedCardOrdinalsMatchEngineSelectors(string device, string allowed, string values, string kinds, string first)
    {
        var result = await BackendCardAPI.LLMAssistantListGpus(null, device, allowed);
        Assert.Equal(values.Split(','), result["values"].ToObject<string[]>());
        Assert.Equal(kinds.Split(','), result["kinds"].ToObject<string[]>());
        Assert.Contains(first, result["names"][0].ToString());
    }

    [Theory]
    [InlineData("cuda:1", false)]
    [InlineData("cuda:1,vulkan:2", false)]
    [InlineData("cuda:1,vulkan:2,cuda:2", true)]
    public async Task RestrictedSplitChecksTheAllowlistEvenWhenAutoHidesOrDuplicatesOrdinals(string allowed, bool expected)
    {
        var result = await BackendCardAPI.LLMAssistantListGpus(null, "auto", allowed);
        Assert.Equal(expected, result["allows_cuda_split"].ToObject<bool>());
    }

    [Theory]
    [InlineData("cuda", "vulkan:0")]
    [InlineData("vulkan", "cuda:1")]
    [InlineData("auto", "cuda:1,cuda:1")]
    [InlineData("auto", "cuda:1,,vulkan:2")]
    [InlineData("cpu", "cuda:1,,vulkan:2")]
    public async Task InvalidCardAllowlistNeverShowsUnrestrictedChoices(string device, string allowed)
    {
        var result = await BackendCardAPI.LLMAssistantListGpus(null, device, allowed);
        Assert.Contains("Allowed GPUs", result["reason"].ToString());
        Assert.Null(result["values"]);
    }

    [Fact]
    public async Task CpuCardPreservesLegacyResponseDespiteGpuRestriction()
    {
        var legacy = await BackendCardAPI.LLMAssistantListGpus(null, "cpu");
        var restricted = await BackendCardAPI.LLMAssistantListGpus(null, "cpu", "cuda:1");
        Assert.Equal(legacy.ToString(), restricted.ToString());
        Assert.Equal("cpu", restricted["kind"].ToString());
    }

    [Fact]
    public void SavedBackendWithoutLimitsLeavesAutoUnpinned()
    {
        LocalSettings settings = new();
        settings.Load(new FDSSection("Device: auto\nGPUDeviceId: 0\nPlacement: auto\nVramMode: Balanced\n"));
        Assert.True(settings.AllowExpertPrefetch);
        Assert.Null(LocalMemory.Policy(settings));
        Assert.Equal("auto", LocalMemory.EngineSelector(settings, "cuda"));
        Assert.Equal("vulkan", LocalMemory.EngineSelector(settings, "vulkan"));
        Assert.Equal("cpu", LocalMemory.EngineSelector(settings, "cpu"));
        settings.GraphDecode = true;
        string device = LocalMemory.RequestDevice(settings, "vulkan", null);
        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null, device, settings, primaryDevice: "vulkan");
        Assert.Null(request.Device);
        Assert.Null(request.GraphDecode);
        Assert.Equal("auto", request.Placement);
    }

    [Theory]
    [InlineData("Auto", false, null)]
    [InlineData("Balanced", false, null)]
    [InlineData("Aggressive", false, null)]
    [InlineData("unknown", false, null)]
    [InlineData("Performance", false, false)]
    [InlineData("Maximum", false, true)]
    [InlineData(" maximum ", false, true)]
    [InlineData("Auto", true, true)]
    [InlineData("Performance", true, true)]
    public void CpuRetentionLeavesAutomaticReloadAvailableUnlessExplicitlyOverridden(string mode, bool alwaysFree, bool? expected)
    {
        LocalSettings settings = new() { VramMode = mode, AlwaysFreeMemory = alwaysFree, ReuseConversationPrefix = false };
        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null, "cpu", settings);
        Assert.Equal(expected, request.AlwaysFreeMemory);
        Assert.Null(request.LowVramQuant);
    }

    [Theory]
    [InlineData("Maximum", false, "cuda:1", "native", "true", null)]
    [InlineData("Maximum", false, "CPU", "native", null, null)]
    [InlineData(" maximum ", false, null, "q8_0", "true", "q8_0")]
    [InlineData("Maximum", false, "vulkan:0", "q6_k", "true", "q6_k")]
    [InlineData("Balanced", true, "cuda:0", "native", "true", null)]
    [InlineData("Aggressive", false, "cuda:0", "q8_0", null, "q8_0")]
    public void PackedExecutionPreservesSelectedPrecision(string mode, bool packed, string device, string precision,
        string expectedPacked, string expectedPrecision)
    {
        LocalSettings settings = new() { VramMode = mode, LowVramQuant = packed, WeightPrecision = precision };
        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null, device, settings, primaryDevice: "cuda:0");
        Assert.Equal(expectedPacked, request.LowVramQuant);
        Assert.Equal(expectedPrecision, request.WeightPrecision);
    }

    [Theory]
    [InlineData("auto", 0, null, null)]
    [InlineData("auto", 0, "auto", null)]
    [InlineData("auto", 0, "cuda:0", "cuda:0")]
    [InlineData("auto", 0, " CUDA:1+CUDA:2 ", "cuda:1+cuda:2")]
    [InlineData("auto", 0, "cpu", "cpu")]
    [InlineData("auto", 2, null, "cuda:2")]
    [InlineData("cuda", 0, null, "cuda:0")]
    [InlineData("cuda", 0, "auto", "cuda:0")]
    [InlineData("cuda", 2, "cuda", "cuda:2")]
    public void AutoLeavesExplicitLanesAndPinnedPrimariesAlone(string backend, int ordinal, string requested, string expected)
    {
        LocalSettings settings = new() { Device = backend, GPUDeviceId = ordinal };
        string primary = $"cuda:{ordinal}";
        string device = LocalMemory.RequestDevice(settings, primary, requested);
        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null, device, settings, primaryDevice: primary);
        Assert.Equal(expected, request.Device);
        Assert.Equal(backend == "auto" && ordinal == 0 ? "auto" : primary, LocalMemory.EngineSelector(settings, "cuda"));
    }

    [Theory]
    [InlineData("cpu", "cpu")]
    [InlineData("vulkan", "vulkan:2")]
    public void ExplicitCudaCannotRunOrEvictAsANonCudaPrimary(string backend, string primary)
    {
        LocalSettings settings = new() { Device = backend, AllowedGpus = "vulkan:2,cuda:1" };
        Assert.Equal(primary, LocalMemory.RequestDevice(settings, primary, null));
        string device = LocalMemory.RequestDevice(settings, primary, " CUDA ");
        TextRequest request = HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null, device, settings, primaryDevice: primary);
        Assert.Equal("cuda:0", BackendFactory.CanonicalDeviceKey(request.Device));
        Assert.False(LocalMemory.CanRequestIdleRelease(request, primary, LocalMemory.Policy(settings)));
        Assert.True(LocalMemory.CanRequestIdleRelease(request with { Device = "cuda:1" }, primary, LocalMemory.Policy(settings)));
    }

    [Fact]
    public void UnpinnedCompareDefaultsToAutoAndKeepsIndividualGpuChoicesWhenSharingIsOff()
    {
        LocalSettings settings = new()
        {
            AllowedGpus = "cuda:2,cuda:0,cuda:4", AllowMultiGpu = false, AllowCpuCompute = false
        };
        MemoryPolicy policy = LocalMemory.Policy(settings);
        string primary = LocalMemory.InitialDevice(settings, policy, (_, _) => throw new InvalidOperationException("Unexpected probe"));
        List<string> devices = HartsyLocalLLMProvider.SupportedDevices(primary, 3, policy, "auto", LocalMemory.Unpinned(settings));
        Assert.Equal(new[] { "auto", "cuda:2", "cuda:0" }, devices);
        Assert.Null(LocalMemory.RequestDevice(settings, primary, devices[0]));
        Assert.Equal("cuda:0", LocalMemory.RequestDevice(settings, primary, devices[2]));
        Assert.Equal(devices, HartsyLocalLLMProvider.SupportedDevices(primary, 3, policy, "gpu", unpinned: true));
        Assert.Equal(new[] { primary }, HartsyLocalLLMProvider.SupportedDevices(primary, 3, policy, "auto", unpinned: false));
    }

    [Theory]
    [InlineData("gpu")]
    [InlineData("offload")]
    public void FixedPlacementCompareKeepsChatDeviceSearchAndExplicitPins(string placement)
    {
        LocalSettings settings = new()
        {
            AllowedGpus = "cuda:2,vulkan:1,cuda:0", Placement = placement, AllowCpuFallback = false
        };
        MemoryPolicy policy = LocalMemory.Policy(settings);
        const string primary = "cuda:2";
        List<string> devices = HartsyLocalLLMProvider.SupportedDevices(primary, 3, policy, placement, LocalMemory.Unpinned(settings));
        Assert.Equal(new[] { "auto", primary, "cuda:0" }, devices);
        TextRequest Request(string lane) => HartsyLocalLLMProvider.BuildRequestCore(new ExtendedLLMInput(), [], null,
            LocalMemory.RequestDevice(settings, primary, lane), settings, primaryDevice: primary);
        TextRequest compare = Request(devices[0]);
        Assert.Equal(Request(null).Device, compare.Device);
        Assert.Null(compare.Device);
        Assert.Equal(placement, compare.Placement);
        Assert.Equal(primary, Request(devices[1]).Device);
        Assert.Equal("cuda:0", Request(devices[2]).Device);
        Assert.Equal("off", policy.CpuFallback);

        void OnlyPrimary(MemoryPolicy limits, bool unpinned = true) =>
            Assert.Equal(new[] { primary }, HartsyLocalLLMProvider.SupportedDevices(primary, 3, limits, placement, unpinned));
        OnlyPrimary(policy, unpinned: false);
        OnlyPrimary(policy with { PrimaryDevice = primary });
        OnlyPrimary(policy with { AllowFallback = false });
        OnlyPrimary(policy with { Devices = [primary, "vulkan:1"] });
    }

    [Fact]
    public void CompareFollowsPermittedOrderAndSplitsOnlyAcrossCudaDevices()
    {
        MemoryPolicy mixed = LocalMemory.Policy(new LocalSettings { AllowedGpus = "cuda:2,vulkan:0,cuda:1,cuda:0" });
        Assert.Equal(new[] { "auto", "cuda:2", "vulkan:0", "cuda:1", "cuda:0", "cuda:2+cuda:1+cuda:0", "cpu" },
            HartsyLocalLLMProvider.SupportedDevices("cuda:2", 3, mixed, "auto", unpinned: true));
        Assert.Equal(new[] { "auto", "cuda:0", "cuda:1", "cuda:0+cuda:1", "cpu" },
            HartsyLocalLLMProvider.SupportedDevices("cuda:0", 2, null, null, unpinned: true));
        Assert.Equal(new[] { "auto", "vulkan", "cpu" },
            HartsyLocalLLMProvider.SupportedDevices("vulkan", 0, null, "auto", unpinned: true));
    }

    [Fact]
    public void AutoRejectsAnExcludedOrdinalBeforeAnyHardwareProbe()
    {
        LocalSettings settings = new() { Device = "auto", GPUDeviceId = 2, AllowedGpus = "cuda:1,vulkan:3" };
        MemoryPolicy policy = LocalMemory.Policy(settings);
        ArgumentException error = Assert.Throws<ArgumentException>(() => LocalMemory.InitialDevice(settings, policy,
            (_, _) => throw new InvalidOperationException("Attempted a device probe")));
        Assert.Contains("GPU 2", error.Message);
    }

    [Theory]
    [InlineData(0, "cuda:3,vulkan:2", "cuda:3")]
    [InlineData(2, "cuda:3,vulkan:2", "vulkan:2")]
    [InlineData(2, "vulkan:2,cuda:2", "vulkan:2")]
    [InlineData(2, "cuda:2,vulkan:2", "cuda:2")]
    public void RestrictedAutoUsesTheFirstPermittedMatchWithoutProbing(int ordinal, string allowed, string expected)
    {
        LocalSettings settings = new() { Device = "auto", GPUDeviceId = ordinal, AllowedGpus = allowed };
        MemoryPolicy policy = LocalMemory.Policy(settings);
        string initial = LocalMemory.InitialDevice(settings, policy, (_, _) => throw new InvalidOperationException("Attempted a device probe"));
        Assert.Equal(expected, initial);
        using InferenceEngine engine = new(LocalMemory.EngineSelector(settings, BackendFactory.Kind(initial)), new EngineOptions { Memory = policy });
        Assert.Equal(expected, engine.BackendSelector);
    }

    [Fact]
    public void ZeroSelectsTheFirstAllowedVulkanDeviceButPinsCudaZero()
    {
        LocalSettings settings = new() { Device = "vulkan", GPUDeviceId = 0, AllowedGpus = "cuda:2,vulkan:1,vulkan:0" };
        EngineOptions options = new() { Memory = LocalMemory.Policy(settings) };
        using InferenceEngine engine = new(LocalMemory.EngineSelector(settings, "vulkan"), options);
        Assert.Equal("vulkan:1", engine.BackendSelector);
        settings.Device = "cuda";
        Assert.Throws<ArgumentException>(() => new InferenceEngine(LocalMemory.EngineSelector(settings, "cuda"), options));
    }

    [Fact]
    public void UnrestrictedAutoStillProbesTheRequestedOrdinal()
    {
        LocalSettings settings = new() { Device = "auto", GPUDeviceId = 2 };
        Assert.Equal("vulkan:2", LocalMemory.InitialDevice(settings, null, (device, ordinal) =>
        {
            Assert.Equal("auto", device);
            Assert.Equal(2, ordinal);
            return "vulkan";
        }));
    }

    [Fact]
    public void ExpertPrefetchCanBeDisabledIndependentlyOfStorageAndCacheBudget()
    {
        LocalSettings settings = new();
        settings.Load(new FDSSection("AllowExpertPrefetch: false\nExpertCacheVram: 2GiB\n"));
        MemoryPolicy policy = LocalMemory.Policy(settings);
        Assert.Equal("off", policy.Prefetch);
        Assert.Null(policy.StorageOffload);
        Assert.Equal("2GiB", policy.ExpertCacheVram);
        settings.AllowExpertPrefetch = true;
        Assert.Null(LocalMemory.Policy(settings).Prefetch);
    }

    [Fact]
    public void CardSettingsReachValidatedEnginePolicy()
    {
        LocalSettings settings = new();
        settings.Load(FDSSection.FromSimple(new Dictionary<string, object>
        {
            ["AllowedGpus"] = " CUDA:2, cuda:0 ",
            ["AllowMultiGpu"] = false,
            ["AllowCpuOffload"] = false,
            ["AllowCpuCompute"] = false,
            ["AllowCpuFallback"] = false,
            ["AllowStorageOffload"] = false,
            ["VramLimit"] = "10GiB",
            ["VramReserve"] = "1GiB",
            ["RamLimit"] = "24GiB",
            ["RamReserve"] = "4GiB",
            ["ExpertCacheVram"] = "512MiB",
            ["ExpertCacheRam"] = "0"
        }));
        MemoryPolicy policy = LocalMemory.Policy(settings);
        Assert.Equal(new[] { "cuda:2", "cuda:0" }, policy.Devices);
        Assert.Equal("off", policy.MultiGpu);
        Assert.Equal("off", policy.CpuOffload);
        Assert.Equal("off", policy.CpuCompute);
        Assert.Equal("off", policy.CpuFallback);
        Assert.Equal("off", policy.StorageOffload);
        Assert.Equal("10GiB", policy.VramLimit);
        Assert.Equal("1GiB", policy.VramReserve);
        Assert.Equal("24GiB", policy.RamLimit);
        Assert.Equal("4GiB", policy.RamReserve);
        Assert.Equal("512MiB", policy.ExpertCacheVram);
        Assert.Equal("0", policy.ExpertCacheRam);
        Assert.Equal(new[] { "cuda:2" }, HartsyLocalLLMProvider.SupportedDevices("cuda:2", 3, policy, "auto"));
        // Lazy constructor only. No device is opened.
        EngineOptions options = new() { Memory = policy };
        using InferenceEngine engine = new(LocalMemory.EngineSelector(settings, "cuda"), options);
        Assert.Equal("cuda:2", engine.BackendSelector);
        settings.GPUDeviceId = 1;
        Assert.Throws<ArgumentException>(() => new InferenceEngine(LocalMemory.EngineSelector(settings, "cuda"), options));
    }

    [Fact]
    public void ExplicitCpuLaneIsIndependentOfAutomaticFallback()
    {
        LocalSettings settings = new() { AllowedGpus = "cuda:2,cuda:0", AllowCpuFallback = false };
        MemoryPolicy policy = LocalMemory.Policy(settings);
        Assert.Equal(new[] { "cuda:2", "cuda:2+cuda:0", "cpu" }, HartsyLocalLLMProvider.SupportedDevices("cuda:2", 3, policy, "auto"));
        Assert.Equal(new[] { "cuda:2" }, HartsyLocalLLMProvider.SupportedDevices("cuda:2", 3, policy, "gpu"));
        settings.AllowedGpus = "";
        Assert.Throws<ArgumentException>(() => LocalMemory.EngineSelector(settings, "cpu"));
        settings.Device = "cpu";
        Assert.Equal("cpu", LocalMemory.EngineSelector(settings, "cpu"));
    }

    [Theory]
    [InlineData("cuda:0,,cuda:1", "")]
    [InlineData("cuda:1,CUDA:01", "")]
    [InlineData("cpu", "")]
    [InlineData("cuda", "")]
    [InlineData("", "4GB")]
    public void InvalidConstraintsAreNeverDropped(string devices, string limit)
    {
        Assert.Throws<ArgumentException>(() => LocalMemory.Policy(new LocalSettings { AllowedGpus = devices, RamLimit = limit }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void FreeRamFloorRequestsIdleReleaseAndPreservesTheResolvedChatModel(int released)
    {
        using CancellationTokenSource cancel = new();
        ScriptedTextService text = new() { IdleReleaseCount = released };
        DispatchModelSpec spec = new() { Requested = "chat", Modality = Modality.Text, LocalPath = Path.GetFullPath("chat.gguf") };
        TextRequest request = new() { Messages = [] };
        int count = HartsyLocalLLMProvider.MaybeEvictForLowMemory(text, 12, spec, request, "cpu", null, cancel.Token);
        Assert.Equal(released, count);
        Assert.Equal((12L << 30, spec.LocalPath, cancel.Token), Assert.Single(text.IdleReleases));
        Assert.Equal(0, text.UnloadCalls);
    }

    [Fact]
    public void FreeRamFloorSkipsDisabledUnresolvedDecisionAndCancelledRequests()
    {
        ScriptedTextService text = new();
        DispatchModelSpec spec = new() { Requested = "chat", Modality = Modality.Text, LocalPath = "chat.gguf" };
        TextRequest request = new() { Messages = [] };
        int Release(int floor, DispatchModelSpec model, CancellationToken cancel = default) =>
            HartsyLocalLLMProvider.MaybeEvictForLowMemory(text, floor, model, request, "cuda:0", null, cancel);
        Assert.Equal(0, Release(new LocalSettings().EvictBelowGb, spec));
        Assert.Equal(0, Release(-1, spec));
        Assert.Equal(0, Release(4, spec with { LocalPath = null }));
        Assert.Equal(0, Release(4, spec with { Modality = Modality.Decision }));
        Assert.Throws<OperationCanceledException>(() => Release(4, spec, new CancellationToken(canceled: true)));
        Assert.Empty(text.IdleReleases);
        Assert.Equal(0, text.UnloadCalls);
    }

    [Theory]
    [InlineData("cuda:7", "auto", false)]
    [InlineData("cuda:2+cuda:7", "auto", false)]
    [InlineData("cuda:2+cuda:02", "auto", false)]
    [InlineData("cuda:0+", "auto", false)]
    [InlineData("cuda:2+vulkan:0", "auto", false)]
    [InlineData("cuda:x", "auto", false)]
    [InlineData("vulkan", "auto", false)]
    [InlineData("vulkan:0", "split", false)]
    [InlineData("cpu", "gpu", false)]
    [InlineData("cuda:2+cuda:0", "gpu", false)]
    [InlineData("cuda:2+cuda:0", "offload", false)]
    [InlineData("cuda:2+cuda:0", "split", true)]
    [InlineData("cuda:00", "offload", true)]
    [InlineData("vulkan:0", "auto", true)]
    [InlineData("cpu", "auto", true)]
    [InlineData(null, "auto", true)]
    public void FreeRamFloorChecksPreparedLaneBeforeReleasingOtherModels(string device, string placement, bool release)
    {
        ScriptedTextService text = new() { IdleReleaseCount = 1 };
        DispatchModelSpec spec = new() { Requested = "chat", Modality = Modality.Text, LocalPath = "chat.gguf" };
        MemoryPolicy policy = LocalMemory.Policy(new LocalSettings { AllowedGpus = "cuda:2,cuda:0,vulkan:0", AllowCpuFallback = false });
        TextRequest request = new() { Messages = [], Device = device, Placement = placement };
        int count = HartsyLocalLLMProvider.MaybeEvictForLowMemory(text, 4, spec, request, "cuda:2", policy, default);
        Assert.Equal(release ? 1 : 0, text.IdleReleases.Count);
        Assert.Equal(text.IdleReleases.Count, count);
        Assert.Equal(0, text.UnloadCalls);
    }

    [Theory]
    [InlineData("cuda:2,vulkan:0", false)]
    [InlineData("cuda:2,vulkan:0,cuda:0", true)]
    public void AutomaticSplitNeedsTwoAllowedCudaDevicesBeforeIdleRelease(string devices, bool expected)
    {
        MemoryPolicy policy = LocalMemory.Policy(new LocalSettings { AllowedGpus = devices });
        TextRequest request = new() { Messages = [], Placement = "split" };
        Assert.Equal(expected, LocalMemory.CanRequestIdleRelease(request, "cuda:2", policy));
    }

    [Theory]
    [InlineData("cpu", "auto")]
    [InlineData("cuda:0+cuda:1", "auto")]
    [InlineData(null, "split")]
    [InlineData("cuda:1", "offload")]
    public void FreeRamFloorSkipsPlacementConflictsWithCardPermissions(string device, string placement)
    {
        ScriptedTextService text = new();
        DispatchModelSpec spec = new() { Requested = "chat", Modality = Modality.Text, LocalPath = "chat.gguf" };
        MemoryPolicy policy = LocalMemory.Policy(new LocalSettings { AllowMultiGpu = false, AllowCpuOffload = false, AllowCpuCompute = false });
        TextRequest request = new() { Messages = [], Device = device, Placement = placement };
        HartsyLocalLLMProvider.MaybeEvictForLowMemory(text, 4, spec, request, "cuda:0", policy, default);
        Assert.Empty(text.IdleReleases);
    }

    [Fact]
    public void LabelsDistinguishCpuAndStorageBackedSplit()
    {
        TextPlacement cpu = new(TextPlacementMode.Cpu, true, ["cpu"], 0, 0, 0, "");
        Assert.Equal("CPU", HartsyLocalLLMProvider.PlacementLabel(cpu));
        TextPlacement split = cpu with { Mode = TextPlacementMode.Split, Devices = ["cuda:2", "cuda:0"], CpuExperts = true, StorageBacked = true };
        Assert.Equal("Split cuda:2 + cuda:0 + CPU experts + disk reads", HartsyLocalLLMProvider.PlacementLabel(split));
    }

    [Fact]
    public void SeparateSlotsKeepTheirOwnReasonsAndFlagsWithoutExposingFileNames()
    {
        string path = Path.GetFullPath("private/model.gguf");
        TextPlacement vulkan = new(TextPlacementMode.Gpu, true, ["vulkan:2"], 0, 20, 30, "Estimated heap.")
        {
            SharesHostMemory = true,
            DeviceBudgetEstimated = true,
        };
        TextPlacement cpu = new(TextPlacementMode.Cpu, true, ["cpu"], 0, 20, 30, "Fits on CPU.")
        {
            AutoFallbackReason = "private diagnostic",
            CurrentKvCacheType = "F32", CurrentKvCapacityTokens = 8192,
        };
        TextPlacement cuda = new(TextPlacementMode.Offload, true, ["cuda:1"], 0, 20, 30, "Using a bounded cache.")
        {
            UploadRetryReason = "Upload ran out of VRAM.",
            KvCacheType = "F32", ContextTokens = 32768,
            CurrentKvCacheType = "F16", CurrentKvCapacityTokens = 12288,
        };
        ILookup<string, TextPlacement> placed = HartsyLocalLLMProvider.IndexPlacements([
            new("vulkan:2", path, vulkan),
            new("cuda:1", "unrelated.gguf", cuda with { Reason = "Other file." }),
            new("cpu", "private/model.gguf", cpu),
            new("cuda:1", path, cuda),
        ]);
        LLMModelInfo info = new() { Id = "model" };
        HartsyLocalLLMProvider.AddPlacementMetadata(info, placed[path].ToArray());
        Assert.Equal(0, info.ResidentKvTokens);
        Assert.False(info.RetriedUpload);
        Assert.Equal("CPU / Offload on cuda:1 / GPU vulkan:2", info.Metadata["placement"]);
        Assert.Equal("CPU — Fits on CPU. F32 KV cache holds up to 8,192 tokens.\n"
            + "Offload on cuda:1 — Upload ran out of VRAM. Using a bounded cache. F16 KV cache holds up to 12,288 tokens.\n"
            + "GPU vulkan:2 (shares system RAM) — Estimated heap.", info.Metadata["placement_reason"]);
        Assert.Equal("true", info.Metadata["shares_host_memory"]);
        Assert.Equal("true", info.Metadata["device_budget_estimated"]);
        Assert.DoesNotContain("private", info.ToJson().ToString());
        Assert.DoesNotContain("gguf", info.ToJson().ToString());
    }

    [Theory]
    [InlineData("F32", "F16", 8192, "Fits. F16 KV cache holds up to 8,192 tokens.")]
    [InlineData("F16", null, null, "Fits. Planned F16 KV cache.")]
    [InlineData("F16", "F32", null, "Fits. F32 KV cache.")]
    [InlineData("F16", null, 4096, "Fits. KV cache holds up to 4,096 tokens.")]
    [InlineData(null, null, null, "Fits.")]
    [InlineData(" ", "", 0, "Fits.")]
    public void PlacementDescribesOnlyKnownKvStorageAndNeverUsesPlannedCapacity(
        string planned, string actual, int? capacity, string expected)
    {
        TextPlacement plan = new(TextPlacementMode.Gpu, true, ["cuda:2"], 0, 20, 30, "Fits.")
        {
            KvCacheType = planned, ContextTokens = 65536,
            CurrentKvCacheType = actual, CurrentKvCapacityTokens = capacity,
        };
        LLMModelInfo info = new() { Id = "model" };
        HartsyLocalLLMProvider.AddPlacementMetadata(info, plan);
        Assert.Equal("GPU cuda:2", info.Metadata["placement"]);
        Assert.Equal(capacity ?? 0, info.ResidentKvTokens);
        Assert.Equal(expected, info.Metadata["placement_reason"]);
    }

    [Fact]
    public void OneRetryIsShownOnceAndAnUnloadedModelHasNoPlacement()
    {
        LLMModelInfo info = new() { Id = "model" };
        HartsyLocalLLMProvider.AddPlacementMetadata(info);
        Assert.Empty(info.Metadata);
        TextPlacement plan = new(TextPlacementMode.Offload, true, ["cuda:0"], 0, 20, 30, "Cache fits.")
        {
            UploadRetryReason = "Retried with a smaller cache.",
        };
        HartsyLocalLLMProvider.AddPlacementMetadata(info, plan);
        Assert.Equal("Offload on cuda:0", info.Metadata["placement"]);
        Assert.Equal("Retried with a smaller cache. Cache fits.", info.Metadata["placement_reason"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PlacementMetadataIncludesOnlyReportedMemoryFlags(bool shared, bool estimated)
    {
        LLMModelInfo info = new() { Id = "model", Metadata = { ["vision"] = "true" } };
        TextPlacement plan = new(TextPlacementMode.Gpu, true, ["vulkan:2"], 0, 20, 30, "Fits.")
        {
            SharesHostMemory = shared,
            DeviceBudgetEstimated = estimated,
            HostRequiredBytes = 40,
        };
        HartsyLocalLLMProvider.AddPlacementMetadata(info, plan);
        var meta = info.ToJson()["metadata"];
        Assert.Equal("GPU vulkan:2", (string)meta["placement"]);
        Assert.Equal(plan.Reason, (string)meta["placement_reason"]);
        Assert.Equal(shared ? "true" : null, (string)meta["shares_host_memory"]);
        Assert.Equal(estimated ? "true" : null, (string)meta["device_budget_estimated"]);
        Assert.Equal("true", (string)meta["vision"]);
        Assert.Equal(3 + (shared ? 1 : 0) + (estimated ? 1 : 0), info.Metadata.Count);
    }
}
