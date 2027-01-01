using DispatchModelSpec = HartsyInference.Engine.Dispatch.ModelSpec;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FreneticUtilities.FreneticDataSyntax;
using ImageMagick;
using Newtonsoft.Json.Linq;
using SwarmUI.Backends;
using SwarmUI.Core;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using SwarmUI.Utils;
using HartsyInference.Core.Configuration;
using HartsyInference.Core.Memory.Vram;
using HartsyInference.Engine;
using HartsyInference.Engine.Dispatch;
using HartsyInference.Engine.Placement;
using HartsyInference.Engine.Planning.Memory;
using HartsyInference.Engine.Registry;
using HartsyInference.Engine.Requests;
using HartsyInference.LLM.Looped;
using HartsyInference.LLM.Models.MossVl;
using HartsyInference.Engine.Services;
using HartsyInference.ModelAssets.Gguf;
using HartsyInference.Engine.ToolCalling;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Thin local LLM backend: maps the extension's chat input onto HartsyInference.Engine's native
/// <see cref="ITextService"/> contract (<see cref="TextRequest"/>/<see cref="TextChunk"/>) and lets the engine
/// own model loading, device slots, sampling, chat templating, and the vision path. No GGUF/tokenizer/pipeline
/// code lives here; see HartsyInference's <c>TextService</c> for that orchestration.</summary>
public class HartsyLocalLLMProvider : LLMProviderBackend, IIndexedModelProvider
{
    /// <summary>Settings saved to Data/Backends.fds by field name, so renaming or retyping a field breaks every saved backend.</summary>
    /// <remarks>Assets/llm-backend-cards.js groups these fields into the card's sections.</remarks>
    public class HartsyLocalLLMProviderSettings : AutoConfiguration
    {
        [ConfigComment("Which hardware runs the model. Auto picks the best one this machine supports.\nVulkan runs AMD, Intel and older NVIDIA cards. Only choices that work here are listed. Restart SwarmUI after changing a GPU or driver.")]
        [SettingsOptions(Impl = typeof(LocalDeviceChoices.DeviceOptions))]
        public string Device = "auto";

        [ConfigComment("Primary GPU. Device Auto with GPU 0 lets the engine choose among permitted GPUs. Select CUDA and 0 to pin that primary.\nVulkan 0 ranks the available devices. Not used on CPU.")]
        [SettingsOptions(Impl = typeof(LocalDeviceChoices.GpuOptions))]
        public int GPUDeviceId = 0;

        [ConfigComment("Enables CPU checkpoints when positive. Sets the budget for Hy4.1 Flash, Ling-3.3-Flash and GLM-5.4. Native Mistral 5 uses RAM Limit and RAM Reserve.")]
        public int StreamingTextMiB = 0;

        [ConfigComment("How hard the engine works to fit models into GPU memory. Auto is right for almost everyone.\nPerformance keeps the model loaded. Balanced, Aggressive and Maximum free more memory between replies, to share the GPU with image generation.")]
        [ManualSettingsOptions(Impl = null, Vals = ["Auto", "Performance", "Balanced", "Aggressive", "Maximum"],
            ManualNames = ["Auto (recommended)", "Performance (stay loaded)", "Balanced", "Aggressive", "Maximum (free after every reply)"])]
        public string VramMode = "Auto";

        [ConfigComment("Auto lets the engine choose a supported placement within your limits.\nFor a CUDA model, you can require a GPU fit, a layer split or expert offload instead.")]
        [ManualSettingsOptions(Impl = null, Vals = ["auto", "gpu", "split", "offload"],
            ManualNames = ["Auto (recommended)", "GPU only", "Split across GPUs", "Offload experts"])]
        public string Placement = "auto";

        [ConfigComment("Optional comma-separated GPU list, in preference order. For example, cuda:1,cuda:0 or vulkan:2.\nA pinned primary must be in this list. CPU permissions are separate.")]
        public string AllowedGpus = "";

        [ConfigComment("Allow the engine to share one model across multiple GPUs where supported. Turn off to use one GPU per request.")]
        public bool AllowMultiGpu = true;

        [ConfigComment("Allow GPU models to keep some weights in system RAM. This does not force offloading.")]
        public bool AllowCpuOffload = true;

        [ConfigComment("Allow CPU execution, including CPU experts and explicit CPU requests. Turn off to deny these paths.")]
        public bool AllowCpuCompute = true;

        [ConfigComment("Allow Device Auto to choose CPU-only inference when GPU placement fails. Explicit CPU requests use Allow CPU Compute.")]
        public bool AllowCpuFallback = true;

        [ConfigComment("Allow supported models to read cold weights from disk during inference. This can slow generation.\nTurning this off still permits normal checkpoint reads.")]
        public bool AllowStorageOffload = true;

        [ConfigComment("Let the engine fill supported GPU expert caches ahead of demand. Turn off to skip speculative uploads while keeping existing cache hits and required transfers.")]
        public bool AllowExpertPrefetch = true;

        [ConfigComment("Minimum free VRAM to leave on each GPU, for example 2GiB. Blank uses the engine default.")]
        public string VramReserve = "";

        [ConfigComment("Minimum free system RAM to leave, for example 4GiB. Blank uses the engine default.")]
        public string RamReserve = "";

        [ConfigComment("Limit the engine's budget per GPU, for example 10GiB. Blank leaves it automatic.")]
        public string VramLimit = "";

        [ConfigComment("Limit the engine's system RAM budget, for example 24GiB. Blank leaves it automatic.")]
        public string RamLimit = "";

        [ConfigComment("Limit GPU copies of routed experts on supported models, for example 2GiB. Blank leaves it automatic.")]
        public string ExpertCacheVram = "";

        [ConfigComment("Limit RAM copies of routed experts on supported models, for example 8GiB. Blank leaves it automatic.")]
        public string ExpertCacheRam = "";

        [ConfigComment("Keeps quantized GGUF weights compressed on the GPU: less VRAM, slower replies. NVIDIA (CUDA), and Vulkan for MOSS-VL.\nVRAM Mode Maximum turns this on too.")]
        public bool LowVramQuant = false;

        [ConfigComment("Re-quantizes the BF16 weights of a MOSS-VL checkpoint folder as it loads, so it fits a smaller card. q8_0 suits the NF4 release, q4_k the FP8 one.\nNative keeps the stored weights. A GGUF ignores this. Unload the model to change it.")]
        [ManualSettingsOptions(Impl = null, Vals = ["native", "q8_0", "q6_k", "q5_k", "q4_k", "q4_0"],
            ManualNames = ["Native (as stored)", "Q8_0", "Q6_K", "Q5_K", "Q4_K", "Q4_0"])]
        public string WeightPrecision = "native";

        [ConfigComment("Frames taken each second from an attached video (MOSS-VL). 1 is the model's default.\nLower is faster and uses less memory.")]
        public double VideoFps = 1.0;

        [ConfigComment("The most frames taken from one attached video (MOSS-VL). Each frame costs memory and time.\nReplies slow down past about 32 frames.")]
        public int VideoMaxFrames = 256;

        [ConfigComment("Makes words the model already used less likely, so small models don't loop.\n1.0 turns it off. 1.1 is a good default.")]
        public double RepetitionPenalty = 1.1;

        [ConfigComment("Each step, keeps only the K most likely next words. 0 turns it off.\n40 is a good default.")]
        public int TopK = 40;

        [ConfigComment("Drops unlikely words: any with less than this fraction of the top word's chance. 0 turns it off.\nTry 0.05 if replies wander.")]
        public double MinP = 0.0;

        [ConfigComment("Unloads the model after every reply to free its memory. The next reply loads it again, which is slower.\nVRAM Mode Maximum does this too.")]
        public bool AlwaysFreeMemory = false;

        [ConfigComment("Before a chat reply, ask the engine to release other idle models if free system RAM is below this many GiB. 0 turns it off.\nThe selected model stays loaded.")]
        public int EvictBelowGb = 0;

        [ConfigComment("Faster replies on NVIDIA (CUDA) for common model types. Normal chats need Top K between 1 and 64.\nIf a reply fails with a graph error, turn this off. Vulkan does this by itself.")]
        public bool GraphDecode = false;

        [ConfigComment("Faster replies at Temperature 0 when the reply repeats earlier text, such as code edits or quotes.\nNeeds no extra model.")]
        public bool SpeculativeDecode = false;

        [ConfigComment("Keeps each chat's earlier messages ready in memory between turns, so long chats start answering sooner.\nNot used while Always Free Memory is on, or with VRAM Mode Aggressive or Maximum.")]
        public bool ReuseConversationPrefix = true;

        [ConfigComment("How many passes a looped model (such as NVIDIA Nemotron Dory) runs when the chat does not set Loops.\nMore passes are slower but more accurate. Other models ignore this.")]
        [SettingsOptions(Impl = typeof(LoopOptions))]
        public int RecurrentLoops = 0;

        [ConfigComment("Where the sampling settings come from. Backend uses Top K, Min P and Repetition Penalty here and the chat's Temperature and Top P.\nModel uses what the model's authors recommend for the thinking mode in use (Qwen4); a model with none gets the engine's plain defaults. Temperature 0 stays greedy.")]
        [ManualSettingsOptions(Impl = null, Vals = ["backend", "model"], ManualNames = ["These settings and the chat's", "The model's recommendation"])]
        public string SamplingSource = "backend";

        [ConfigComment("How hard a thinking model reasons, unless the chat turns thinking off. Default leaves the model's own.\nQwen4 and DeepSeek V4 take Low, High and Max, and a level asks for thinking when the chat's Thinking is Auto. Other models ignore it.")]
        [ManualSettingsOptions(Impl = null, Vals = ["default", "low", "high", "max"], ManualNames = ["Model default", "Low", "High", "Max"])]
        public string ReasoningEffort = "default";

        [ConfigComment("How a new chat gets its title. First message names it from the start of what you wrote, with no model call.\nModel asks the model for a short title after the first reply; on this engine that makes the chat's next reply process the whole chat again.")]
        [ManualSettingsOptions(Impl = null, Vals = ["first-message", "model"], ManualNames = ["From the first message", "Asked of the model"])]
        public string ChatTitles = "first-message";
    }

    /// <inheritdoc/>
    public override bool TitlesFromModel => TitlesFromModelFor(Settings?.ChatTitles);

    /// <summary>Whether the ChatTitles setting asks the model for titles; anything but <c>model</c> names a chat from its first message.</summary>
    internal static bool TitlesFromModelFor(string setting) => string.Equals(setting?.Trim(), "model", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Default Loops dropdown: the model's own default, then 1 up to the most passes a looped model runs.</summary>
    public class LoopOptions : SettingsOptionsAttribute.AbstractImpl
    {
        public override string[] GetOptions => [.. Enumerable.Range(0, LoopedTransformerConfig.DefaultMaxLoops + 1).Select(i => $"{i}")];

        public override string[] Names => LoopNames(LoopedTransformerConfig.DefaultMaxLoops);
    }

    /// <summary>Labels for 0 (the model's default) through <paramref name="max"/> loop passes.</summary>
    internal static string[] LoopNames(int max)
        => ["Model default", .. Enumerable.Range(1, max).Select(i => i == 1 ? "1 (fastest)" : i == max ? $"{i} (most accurate)" : $"{i}")];

    /// <summary>The settings for this backend.</summary>
    public HartsyLocalLLMProviderSettings Settings => SettingsRaw as HartsyLocalLLMProviderSettings;

    /// <summary>The engine instance backing this backend's requests. One per backend instance, disposed on shutdown.</summary>
    private InferenceEngine Engine;

    /// <summary>The engine's initial device and restrictions, also used to offer explicit compare lanes.</summary>
    private string Primary;
    private MemoryPolicy Memory;

    /// <inheritdoc/>
    public override string ProviderKind => "hartsy-local";

    /// <inheritdoc/>
    public override string DisplayName => "Local LLM (HartsyInference, GGUF)";

    /// <inheritdoc/>
    public override IEnumerable<string> SupportedFeatures => ["llm", "local_llm"];

    /// <summary>Per-(path, length, last-write-time) cache of <see cref="TakesReasoningContentFromFile"/>'s verdicts, so a hot provider
    /// does not re-read the same GGUF header on every request; replacing the file changes its length or write time and misses the cache.</summary>
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime LastWriteUtc), bool> _reasoningTemplateCache = new();

    /// <summary>Whether <paramref name="ggufPath"/>'s chat template takes reasoning only as <c>reasoning_content</c>
    /// (<see cref="TakesReasoningContent(string)"/>). Reads only the GGUF metadata (<see cref="GgufLoader.Load"/> never touches tensor data);
    /// any failure (file missing, not a GGUF, no template key, a malformed header) is a safe false, logged at Debug.</summary>
    internal static bool TakesReasoningContentFromFile(string ggufPath)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(ggufPath);
        }
        catch (Exception ex)
        {
            Logs.Debug($"[LLMAssistant] Could not stat '{ggufPath}' for the chat-template cache: {ex.Message}");
            return false;
        }
        if (!info.Exists)
        {
            return false;
        }
        (string Path, long Length, DateTime LastWriteUtc) key = (ggufPath, info.Length, info.LastWriteTimeUtc);
        if (_reasoningTemplateCache.TryGetValue(key, out bool cached))
        {
            return cached;
        }
        bool verdict;
        try
        {
            using GgufLoader loader = new();
            loader.Load(ggufPath);
            verdict = TakesReasoningContent(loader.Metadata.GetString("tokenizer.chat_template"));
        }
        catch (Exception ex)
        {
            Logs.Debug($"[LLMAssistant] Could not read '{ggufPath}'s chat template: {ex.Message}");
            verdict = false;
        }
        _reasoningTemplateCache[key] = verdict;
        return verdict;
    }

    /// <summary>Per-(path, length, last-write-time) cache of <see cref="ReadGgufModelFacts"/>, so listing the models does not reread
    /// every GGUF header on each call; replacing a file changes its length or write time and misses the cache.</summary>
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime LastWriteUtc), GgufModelFacts> _ggufFactsCache = new();

    /// <summary>The context length, model family and quantization <see cref="ListModels"/> reports for <paramref name="ggufPath"/>, read
    /// from its GGUF header only (<see cref="GgufLoader.Load"/> maps the file and parses its metadata, never the tensor data). A field the
    /// header does not carry stays empty (<c>-1</c> or null), as does every field when the file is missing or not a GGUF; the failure is
    /// logged at Debug and never thrown.</summary>
    public static GgufModelFacts ReadGgufModelFacts(string ggufPath)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(ggufPath);
        }
        catch (Exception ex)
        {
            Logs.Debug($"[HartsyLocalLLMProvider] Could not stat '{ggufPath}' for its model facts: {ex.Message}");
            return GgufModelFacts.Unknown;
        }
        if (!info.Exists)
        {
            return GgufModelFacts.Unknown;
        }
        (string Path, long Length, DateTime LastWriteUtc) key = (ggufPath, info.Length, info.LastWriteTimeUtc);
        if (_ggufFactsCache.TryGetValue(key, out GgufModelFacts cached))
        {
            return cached;
        }
        GgufModelFacts facts = GgufModelFacts.Unknown;
        try
        {
            using GgufLoader loader = new();
            loader.Load(ggufPath);
            GgufMetadata metadata = loader.Metadata;
            string family = metadata.GetString("general.architecture");
            // The context length is keyed by the architecture ("qwen2.context_length"), so it is only read once that is known.
            uint context = family is null ? 0 : metadata.GetUInt32($"{family}.context_length");
            // An unknown or missing GGUF general.file_type leaves the quantization empty.
            string quantization = metadata.GetUInt32("general.file_type", uint.MaxValue) switch
            {
                0 => "F32",
                1 => "F16",
                2 => "Q4_0",
                3 => "Q4_1",
                7 => "Q8_0",
                8 => "Q5_0",
                9 => "Q5_1",
                10 => "Q2_K",
                11 => "Q3_K_S",
                12 => "Q3_K_M",
                13 => "Q3_K_L",
                14 => "Q4_K_S",
                15 => "Q4_K_M",
                16 => "Q5_K_S",
                17 => "Q5_K_M",
                18 => "Q6_K",
                19 => "IQ2_XXS",
                20 => "IQ2_XS",
                21 => "Q2_K_S",
                22 => "IQ3_XS",
                23 => "IQ3_XXS",
                24 => "IQ1_S",
                25 => "IQ4_NL",
                26 => "IQ3_S",
                27 => "IQ3_M",
                28 => "IQ2_S",
                29 => "IQ2_M",
                30 => "IQ4_XS",
                31 => "IQ1_M",
                32 => "BF16",
                _ => null
            };
            facts = new GgufModelFacts(context > 0 && context <= int.MaxValue ? (int)context : -1, family, quantization);
            // Read last, so a template that cannot be examined costs only this one fact.
            string template = metadata.GetString("tokenizer.chat_template");
            if (!string.IsNullOrWhiteSpace(template))
            {
                facts = facts with { TemplateTakesTools = HartsyInference.LLM.ChatTemplates.HermesToolPrompt.TemplateOffersTools(template) };
            }
        }
        catch (Exception ex)
        {
            Logs.Debug($"[HartsyLocalLLMProvider] Could not read '{ggufPath}'s model facts: {ex.Message}");
        }
        _ggufFactsCache[key] = facts;
        return facts;
    }

    /// <summary>The tags <see cref="ForwardEngineStreamAsync"/> wraps reasoning in, and <see cref="TrySplitThinkBlocks"/> reads back.</summary>
    internal const string ThinkOpen = "<think>";

    /// <summary>Closes a <see cref="ThinkOpen"/> block.</summary>
    internal const string ThinkClose = "</think>";

    /// <summary>Whether a chat template takes an assistant turn's reasoning only as <c>reasoning_content</c>: it reads that field and does
    /// not split <c>&lt;/think&gt;</c> out of the content itself (Muse Spark, Gemma 4, or a template that only wraps the field in its own
    /// tags), so a stored <c>&lt;think&gt;</c> block would reach it as answer text. Qwen3, Qwen3.5 and GLM-4.5 split the content
    /// themselves and DeepSeek R1 never reads the field; sending them the split would change what they render (R1 keeps the newlines
    /// after <c>&lt;/think&gt;</c>, and the Qwen3 family keeps only the text after the last one), so they get the reply as stored. See
    /// <c>Tests/ReasoningHistoryTests.cs</c> for each fixture.</summary>
    internal static bool TakesReasoningContent(string chatTemplate)
    {
        if (string.IsNullOrWhiteSpace(chatTemplate))
        {
            return false;
        }
        string normalized = chatTemplate.Replace("\\\"", "\"");
        // A field access, not the word in a comment or an error string.
        bool readsField = Regex.IsMatch(normalized, @"(?:\.|\[\s*['""]|get\(\s*['""])reasoning_content\b");
        bool splitsContent = Regex.IsMatch(normalized, @"split\(\s*['""]</think>['""]|['""]</think>['""]\s+in\s");
        return readsField && !splitsContent;
    }

    /// <summary>Splits a stored assistant reply into its reasoning, every <see cref="ThinkOpen"/> block joined by a blank line (null when
    /// all are empty), and the rest as the answer, tool-call tags included. A block left open at the end counts as reasoning, since a stop
    /// mid-reasoning can save the reply without its close. Tags match case-insensitively, as the chat UI matches them. False, leaving the
    /// reply as it is, when there is no block or the tags do not pair up: a nested <see cref="ThinkOpen"/> or a stray
    /// <see cref="ThinkClose"/>.</summary>
    internal static bool TrySplitThinkBlocks(string content, out string reasoning, out string answer)
    {
        reasoning = null;
        answer = content;
        if (string.IsNullOrEmpty(content))
        {
            return false;
        }
        List<string> thoughts = [];
        StringBuilder rest = new();
        int pos = 0;
        while (pos < content.Length)
        {
            int open = content.IndexOf(ThinkOpen, pos, StringComparison.OrdinalIgnoreCase);
            int strayClose = content.IndexOf(ThinkClose, pos, StringComparison.OrdinalIgnoreCase);
            if (strayClose >= 0 && (open < 0 || strayClose < open))
            {
                return false;
            }
            if (open < 0)
            {
                rest.Append(content, pos, content.Length - pos);
                break;
            }
            rest.Append(content, pos, open - pos);
            int innerStart = open + ThinkOpen.Length;
            int close = content.IndexOf(ThinkClose, innerStart, StringComparison.OrdinalIgnoreCase);
            int nested = content.IndexOf(ThinkOpen, innerStart, StringComparison.OrdinalIgnoreCase);
            if (nested >= 0 && (close < 0 || nested < close))
            {
                return false;
            }
            int innerEnd = close < 0 ? content.Length : close;
            thoughts.Add(content[innerStart..innerEnd].Trim());
            pos = close < 0 ? content.Length : close + ThinkClose.Length;
        }
        if (thoughts.Count == 0)
        {
            return false;
        }
        string joined = string.Join("\n\n", thoughts.Where(t => t.Length > 0));
        reasoning = joined.Length > 0 ? joined : null;
        answer = rest.ToString().Trim();
        return true;
    }

    /// <summary>Whether any assistant reply in <paramref name="messages"/> holds a <see cref="ThinkOpen"/> block, the only case where
    /// <see cref="BuildRequestAsync"/> needs the model's template (<see cref="TakesReasoningContentFromFile"/>) at all.</summary>
    internal static bool HasThinkReply(List<LLMMessage> messages)
        => messages.Any(m => m.Role == LLMRoles.Assistant && m.Content is not null
            && m.Content.Contains(ThinkOpen, StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc/>
    protected override Task OnProviderInit()
    {
        Memory = LocalMemory.Policy(Settings);
        EngineOptions options = new() { VramPolicy = ParseVramMode(Settings.VramMode), Memory = Memory };
        // Installs the engine's tool-call stream filter: it only ever does anything for a request that sets
        // TextRequest.Tools (ToolCallParsing.CreateFilter returns null otherwise), so this is safe to install
        // unconditionally; every existing request without Tools set keeps its exact current code path.
        // The format is resolved per request from the model's own template (see ToolCallParsing.ResolveFormat).
        ToolCallParsing.Install(options);
        // The policy reaches the text slots because TextService applies the engine's policy to the backends it
        // builds per device key; without that it would only govern this shell engine's own unused backend.
        string initial = LocalMemory.InitialDevice(Settings, Memory, LocalDeviceChoices.ResolveKind);
        if (Memory?.Devices is null && LocalDeviceChoices.RequestedKind(Settings.Device) == "cuda" && !LocalDeviceChoices.Offers("cuda"))
        {
            // A Device saved before the dropdown existed can name CUDA on a card the engine's kernels do not run on.
            Logs.Warning($"[LLMAssistant] Local LLM backend {AbstractBackendData?.ID} is set to CUDA, but CUDA failed the engine's check on this machine, so replies may fail. Set its Device to Auto in Server > Backends.");
        }
        ActiveCatalog = StreamingText.Configure(options, BackendFactory.Kind(initial), Settings.StreamingTextMiB) ? StreamingCatalog : Catalog;
        Engine = new InferenceEngine(LocalMemory.EngineSelector(Settings, BackendFactory.Kind(initial)), options);
        Primary = Engine.BackendSelector == "auto" ? initial : Engine.BackendSelector;
        Logs.Info($"[LLMAssistant] Local LLM backend {AbstractBackendData?.ID} runs HartsyInference.Engine {EngineVersion} with primary '{Primary}'.");
        OpenCatalog();
        Status = BackendStatus.RUNNING; // Lazy: load on first request.
        return Task.CompletedTask;
    }

    /// <summary>The engine this extension was built with and loaded: the informational version of <c>HartsyInference.Engine.dll</c>, which a
    /// package build stamps with its commit (<c>2.0.0-alpha.476+e78b22b2…</c>). Logged at start and listed with each model as <c>engine</c>.</summary>
    internal static readonly string EngineVersion = typeof(InferenceEngine).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
        ?? typeof(InferenceEngine).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>Maps the VRAM Mode setting to an engine policy; null (Auto or an unrecognized value) leaves the engine on its own default.</summary>
    private static VramPolicy ParseVramMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode) || mode.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!Enum.TryParse(mode.Trim(), ignoreCase: true, out VramTier tier))
        {
            Logs.Warning($"[LLMAssistant] VRAM mode '{mode}' is not recognized; using Auto. "
                + "Valid: Auto, Performance, Balanced, Aggressive, Maximum.");
            return null;
        }
        return VramPolicy.For(tier);
    }

    /// <inheritdoc/>
    protected override Task OnProviderShutdown()
    {
        Engine?.Dispose();
        Engine = null;
        Status = BackendStatus.DISABLED;
        return Task.CompletedTask;
    }

    /// <summary>This backend's device key: "cpu", "cuda:{ordinal}", or "vulkan" (the engine picks) / "vulkan:{index}".</summary>
    private string PrimaryDeviceKey()
        => Primary ?? LocalMemory.InitialDevice(Settings, LocalMemory.Policy(Settings), LocalDeviceChoices.ResolveKind);

    /// <summary>For an ordered CUDA allowlist, the engine can find a different GPU while keeping
    /// GPU-only or offload placement fixed. A default compare lane must leave that choice open.</summary>
    private static bool OffersAutomaticLane(string primary, MemoryPolicy memory, string placement, bool unpinned)
    {
        if (!unpinned || memory?.PrimaryDevice is not null)
        {
            return false;
        }
        return placement is null or "auto"
            || placement is "gpu" or "offload" && primary.StartsWith("cuda:", StringComparison.Ordinal)
                && memory is { AllowFallback: not false, SplitMode: null, SplitRatios: null, Devices: { } allowed }
                && allowed.Count(key => key.StartsWith("cuda:", StringComparison.Ordinal)) > 1;
    }

    /// <summary>Compare sends the first option when a lane has no saved choice. Keep an unpinned
    /// backend on Auto in that case. Separate lanes may use different permitted GPUs even when
    /// splitting a single model is disabled.</summary>
    internal static List<string> SupportedDevices(string primary, int gpuCount, MemoryPolicy memory, string placement,
        bool unpinned = false)
    {
        bool automatic = OffersAutomaticLane(primary, memory, placement, unpinned);
        List<string> devs = automatic ? ["auto", primary] : [primary];
        if (automatic && primary != "cpu")
        {
            IEnumerable<string> devices = memory?.Devices ?? Enumerable.Range(0, gpuCount).Select(i => $"cuda:{i}");
            foreach (string key in devices)
            {
                // CUDA's device count is available without opening a backend. Only list a raw
                // Vulkan index if the administrator explicitly offered it.
                if (key != primary && (placement is (null or "auto") && key.StartsWith("vulkan:", StringComparison.Ordinal)
                    || key.StartsWith("cuda:", StringComparison.Ordinal) && BackendFactory.ParseOrdinal(key) < gpuCount))
                {
                    devs.Add(key);
                }
            }
        }
        if (primary.StartsWith("cuda:", StringComparison.Ordinal) && memory?.MultiGpu != "off" && placement is not ("gpu" or "offload"))
        {
            if (SplitDeviceKey(primary, gpuCount, memory?.Devices) is string split)
            {
                devs.Add(split);
            }
        }
        if (primary != "cpu" && memory?.CpuCompute != "off" && placement is null or "auto")
        {
            devs.Add("cpu");
        }
        return devs;
    }

    /// <summary>The layer-split key over permitted visible GPUs with <paramref name="primary"/> first
    /// ("cuda:0+cuda:1"), or null with fewer than two.</summary>
    internal static string SplitDeviceKey(string primary, int gpuCount, IReadOnlyList<string> allowed = null)
    {
        if (gpuCount < 2 || !primary.StartsWith("cuda:", StringComparison.Ordinal)
            || !int.TryParse(primary.AsSpan(5), out int first))
        {
            return null;
        }
        IEnumerable<string> visible = Enumerable.Range(0, gpuCount).Select(o => $"cuda:{o}");
        string[] stages = [.. (allowed?.Intersect(visible) ?? visible).Where(key => key != primary)];
        return stages.Length == 0 || first < 0 || first >= gpuCount || allowed is not null && !allowed.Contains(primary)
            ? null : string.Join('+', stages.Prepend(primary));
    }

    private static int _cudaDeviceCount = -1;

    /// <summary>Visible CUDA devices, read once.</summary>
    private static int CudaDeviceCount()
    {
        if (_cudaDeviceCount < 0)
        {
            try { _cudaDeviceCount = HartsyInference.Cuda.CudaContext.IsAvailable() ? HartsyInference.Cuda.CudaContext.GetDeviceCount() : 0; }
            catch (Exception ex) { Logs.Debug($"[HartsyLocalLLMProvider] CUDA device count unavailable: {ex.Message}"); _cudaDeviceCount = 0; }
        }
        return _cudaDeviceCount;
    }

    /// <summary>Devices with the same opt-in share one directory scan of SwarmUI's model roots.</summary>
    internal static readonly LocalModelCatalog Catalog = new(message => Logs.Warning(message));
    internal static readonly LocalModelCatalog StreamingCatalog = new(message => Logs.Warning(message), LocalModelDiscovery.ScanWithStreaming);
    internal LocalModelCatalog ActiveCatalog { get; private set; } = Catalog;

    internal static string[] ModelFolders() => CoreBridge.ModelFolders("llm");

    private (LocalModelCatalog.Index Models, Task Completion) OpenCatalog(bool refresh = false)
        => ActiveCatalog.Open(ModelFolders(), refresh);

    /// <summary>Finds a Clef release directory (the one holding <c>joint_head.safetensors</c>) named <paramref name="model"/>
    /// under any of <paramref name="folders"/>, searching one level deep; null when there is none.</summary>
    internal static string ResolveDecisionRelease(string model, IEnumerable<string> folders)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }
        foreach (string folder in folders)
        {
            foreach (string candidate in new[] { Path.Combine(folder, model), Path.Combine(folder, "clef", model) })
            {
                if (File.Exists(Path.Combine(candidate, "joint_head.safetensors")))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    /// <summary>Downloads the catalog's decision release <paramref name="model"/> (eg <c>clef-flash</c>) under the Swarm model root, not
    /// the engine's default location, and returns its directory. Nothing is fetched when the files are already there.</summary>
    private static async Task<string> EnsureDecisionReleaseAsync(string model, CancellationToken ct)
    {
        CatalogEntry entry = ModelCatalog.Find(model);
        if (entry is null || entry.Modality != Modality.Decision)
        {
            throw new SwarmReadableErrorException($"Clef release '{model}' not found, and it is not a known decision model. Put its files into Models/llm/{model}.");
        }
        if (string.IsNullOrEmpty(EngineKnobs.ModelsRoot.Value))
        {
            KnobStore.Set(EngineKnobs.ModelsRoot, Program.ServerSettings.Paths.ActualModelRoot);
        }
        IReadOnlyList<ModelAsset> missing = ModelDownloader.MissingAssets(entry);
        if (missing.Count > 0)
        {
            Logs.Info($"[LLMAssistant] Downloading {missing.Count} file(s) of '{model}' to {RepoPaths.ModelsRoot()}.");
            await ModelDownloader.DownloadAsync(missing, null, ct);
        }
        return Path.GetDirectoryName(ModelDownloader.PrimaryLocalPath(entry));
    }

    /// <summary>The catalog models a user may download from the chat UI: those with downloadable variants (today MOSS-VL-Realtime). Anything
    /// else is refused, so this route cannot be used to pull an arbitrary multi-gigabyte catalog entry.</summary>
    internal static bool IsDownloadableModel(string model, string variant, out CatalogEntry entry, out string error)
    {
        entry = string.IsNullOrWhiteSpace(model) ? null : ModelCatalog.Find(model);
        if (entry is null || entry.Modality != Modality.Text || entry.Variants.Count == 0)
        {
            error = $"'{model}' is not a downloadable local LLM.";
            return false;
        }
        if (!entry.Variants.Any(v => v.Id.Equals(variant, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"'{entry.Id}' has no variant '{variant}'. Variants: {string.Join(", ", entry.Variants.Select(v => v.Id))}.";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>The model id a chat request names for the downloaded model at <paramref name="path"/>: what <see cref="ListModels"/> shows,
    /// not the filesystem path. Null when the path is outside the configured LLM model folders.</summary>
    internal static string ChatModelIdFor(string path) => LocalModelDiscovery.IdFor(path, [.. ModelFolders()]);

    /// <summary>Downloads <paramref name="variant"/> of the catalog model <paramref name="model"/> (eg <c>moss-vl-realtime</c>, <c>nf4</c>)
    /// under the Swarm model root and returns the path of the result: the checkpoint folder, or the GGUF file (see <see cref="ChatModelIdFor"/>
    /// for the id to chat with). Files already there are kept;
    /// each is verified against its SHA-256. <paramref name="onProgress"/> gets each file and its 0..1 progress.</summary>
    /// <exception cref="SwarmReadableErrorException">The model is not downloadable, or the download failed.</exception>
    public static async Task<string> DownloadModelAsync(string model, string variant, Action<ModelAsset, double> onProgress, CancellationToken ct)
    {
        if (!IsDownloadableModel(model, variant, out CatalogEntry entry, out string error))
        {
            throw new SwarmReadableErrorException(error);
        }
        if (string.IsNullOrEmpty(EngineKnobs.ModelsRoot.Value))
        {
            KnobStore.Set(EngineKnobs.ModelsRoot, Program.ServerSettings.Paths.ActualModelRoot);
        }
        Logs.Info($"[LLMAssistant] Downloading '{entry.Id}' variant '{variant}' to {RepoPaths.ModelsRoot()}.");
        try
        {
            await ModelDownloader.DownloadVariantAsync(entry, variant, onProgress, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SwarmReadableErrorException($"Downloading '{entry.Id}' ({variant}) failed: {ex.Message}");
        }
        Catalog.Invalidate();
        StreamingCatalog.Invalidate();
        return ModelDownloader.VariantFolder(entry, variant) ?? ModelDownloader.PrimaryLocalPath(entry);
    }

    /// <summary>Answers a Jev / SystemOne request body (<c>/v1/systemone</c> shape) with Cloudflare Clef. The release
    /// directory (<c>model</c> in the body, e.g. <c>clef-flash</c>) must sit in the LLM model folder.</summary>
    public async Task<string> DecideAsync(string requestJson, CancellationToken ct)
    {
        string model = JObject.Parse(requestJson)["model"]?.ToString();
        string dir = ResolveDecisionRelease(model, ModelFolders()) ?? await EnsureDecisionReleaseAsync(model, ct);
        DispatchModelSpec spec = new() { Requested = model, Modality = Modality.Decision, LocalPath = dir };
        return await Engine.Decisions.DecideAsync(spec, requestJson, ct);
    }

    /// <summary>Resolve and prepare the chat request before asking the engine to release idle models.</summary>
    private async Task<(DispatchModelSpec Spec, TextRequest Request, string DeviceKey)> ResolveSpecAndRequestAsync(ExtendedLLMInput input, CancellationToken ct)
    {
        string primary = PrimaryDeviceKey();
        string deviceKey = LocalMemory.RequestDevice(Settings, primary, input.Device);
        LocalModelDiscovery.Entry entry = string.IsNullOrEmpty(input.Model) ? null : await ActiveCatalog.FindEntryAsync(ModelFolders(), input.Model, ct);
        string path = entry?.FullPath;
        if (path is null)
        {
            throw new SwarmReadableErrorException($"LLM model '{input.Model}' was not found. Check the configured LLM folders and the CPU streaming budget for large text checkpoints.");
        }
        if (entry.Checkpoint is { Family: not MossVlConfig.ModelType } checkpoint)
        {
            Func<bool> supportsSingleImage = checkpoint.Family == LocalModelDiscovery.Mistral5Family
                ? () => TextService.InputCapabilities(path).Images
                : null;
            if (StreamingText.Rejection(input, deviceKey ?? primary, supportsSingleImage) is string reason)
            {
                throw new SwarmReadableErrorException(reason);
            }
        }
        DispatchModelSpec spec = new() { Requested = input.Model, Modality = Modality.Text, LocalPath = path };
        TextRequest request = await BuildRequestAsync(input, deviceKey, path, ct);
        int evictBelowGb = Settings.EvictBelowGb;
        if (entry.Checkpoint is { Family: not MossVlConfig.ModelType } streamed)
        {
            request = StreamingText.FitDefaultReply(request, streamed.ContextLength, input.UseDefaultReplyLimit || input.MaxTokens <= 0);
            // Nano currently estimates and reserves memory inside LoadMistral5, before replacing its own slot.
            if (streamed.Family == LocalModelDiscovery.Mistral5Family) evictBelowGb = 0;
            if (evictBelowGb > 0)
            {
                // Ask the engine to validate the exact CPU route and context before releasing unrelated slots.
                await Engine.MemoryEstimation.EstimateAsync(spec, new(1, 1) { Text = request }, ct);
            }
        }
        int released = MaybeEvictForLowMemory(Engine.Text, evictBelowGb, spec, request, primary, Memory, ct);
        if (released > 0)
        {
            Logs.Info($"[LLMAssistant] Released {released} idle local model(s) under the free RAM floor.");
        }
        LLMRequestLog.Local(AbstractBackendData?.ID, spec.Requested, request);
        return (spec, request, deviceKey ?? "auto");
    }

    /// <inheritdoc/>
    public override async IAsyncEnumerable<TextChunk> StreamAsync(ExtendedLLMInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        using GenerationClaim claim = new(AbstractBackendData);
        (DispatchModelSpec spec, TextRequest request, string deviceKey) = await ResolveSpecAndRequestAsync(input, ct);
        await foreach (TextChunk chunk in Engine.Text.StreamAsync(spec, request, ct).WithCancellation(ct))
        {
            if (chunk.Kind == TextChunkKind.StopReason && chunk.Stop == StopReason.Error)
            {
                // As GenerateLive's forwarder does: an engine failure must reach the log, not only the client.
                Logs.Warning($"[LLMAssistant] Local LLM '{input.Model}' stopped with an engine error on device '{deviceKey}': {chunk.Text}");
            }
            yield return chunk;
        }
    }

    /// <inheritdoc/>
    public override async Task GenerateLive(ExtendedLLMInput input, string batchId, Func<JObject, Task> onChunk, CancellationToken ct)
    {
        using GenerationClaim claim = new(AbstractBackendData);
        (DispatchModelSpec spec, TextRequest request, string deviceKey) = await ResolveSpecAndRequestAsync(input, ct);
        await ForwardEngineStreamAsync(Engine.Text.StreamAsync(spec, request, ct), onChunk, input.Model, deviceKey);
    }

    /// <summary>Translates the engine's plain text stream into this pack's wire events for <see cref="GenerateLive"/>, pulled out so
    /// it is unit-testable with scripted chunks. Reasoning that a structured parser reports apart from the answer (Muse Spark) goes out
    /// as inline <c>&lt;think&gt;</c> text, the shape a Qwen3 stream already carries it in, which the chat renders as its Reasoning block.
    /// Those events are flagged <c>reasoning</c> so the one-shot accumulator leaves them out of a reply that is spoken or used as a prompt.</summary>
    internal static async Task ForwardEngineStreamAsync(IAsyncEnumerable<TextChunk> chunks, Func<JObject, Task> onChunk, string model, string deviceKey)
    {
        StrongBox<bool> inThink = new(false);
        bool finished = false;
        try
        {
            await ForwardChunksAsync(chunks, onChunk, model, deviceKey, inThink);
            finished = true;
        }
        finally
        {
            if (inThink.Value)
            {
                // A stop or engine failure mid-reasoning still closes the block in the saved reply, without hiding the original error.
                try
                {
                    await onChunk(new JObject() { ["chunk"] = ThinkClose, ["reasoning"] = true });
                }
                catch (Exception ex) when (!finished)
                {
                    Logs.Debug($"[LLMAssistant] Could not close a reasoning block after the stream stopped: {ex.Message}");
                }
            }
        }
    }

    /// <summary>The chunk loop of <see cref="ForwardEngineStreamAsync"/>; <paramref name="inThink"/> tracks an open reasoning block so the
    /// caller can close it however the loop ends.</summary>
    private static async Task ForwardChunksAsync(IAsyncEnumerable<TextChunk> chunks, Func<JObject, Task> onChunk, string model, string deviceKey,
        StrongBox<bool> inThink)
    {
        await foreach (TextChunk chunk in chunks)
        {
            if (inThink.Value && (chunk.Kind is TextChunkKind.Chunk or TextChunkKind.NativeToolCall or TextChunkKind.StopReason))
            {
                inThink.Value = false;
                await onChunk(new JObject() { ["chunk"] = ThinkClose, ["reasoning"] = true });
            }
            switch (chunk.Kind)
            {
                case TextChunkKind.Reasoning:
                    if (!string.IsNullOrEmpty(chunk.Text))
                    {
                        await onChunk(new JObject() { ["chunk"] = inThink.Value ? chunk.Text : ThinkOpen + chunk.Text, ["reasoning"] = true });
                        inThink.Value = true;
                    }
                    break;
                case TextChunkKind.Chunk:
                    await onChunk(new JObject() { ["chunk"] = chunk.Text });
                    break;
                case TextChunkKind.Usage:
                    if (chunk.Usage is { } usage)
                    {
                        await onChunk(new JObject() { ["usage"] = LLMUsage.EngineToFrame(usage) });
                    }
                    break;
                case TextChunkKind.NativeToolCall:
                    // Only for a request that offered tools; the chat's tool loop reads calls from StreamAsync, and a one-shot reply leaves them out.
                    if (chunk.ToolCall is { } nativeCall)
                    {
                        await onChunk(new JObject() { ["native_tool_call"] = NativeToolCallJson(nativeCall) });
                    }
                    break;
                case TextChunkKind.StopReason:
                    // Only surface truncation/cancellation/error. A normal finish (Stop) is the common case and
                    // the old provider never emitted a stopReason event for it; matching that keeps the wire
                    // format's "stopReason present" signal meaning "something other than a clean finish happened".
                    if (chunk.Stop is StopReason.Length)
                    {
                        await onChunk(new JObject() { ["stopReason"] = "length" });
                    }
                    else if (chunk.Stop is StopReason.Cancelled)
                    {
                        await onChunk(new JObject() { ["stopReason"] = "cancelled" });
                    }
                    else if (chunk.Stop is StopReason.Error)
                    {
                        // Log it as well as forwarding it. The wire event alone reaches the chat UI, but a
                        // caller that only accumulates text (LLMProviderBackend.Generate, and through it the
                        // one-shot and voice routes) sees nothing but an empty string, and nothing is written
                        // anywhere else, so an engine-side failure was indistinguishable from "the model chose
                        // to say nothing", at any log level. Cost an hour on 2026-09-05 to a backend left on
                        // the default Device=cuda that could not actually run.
                        Logs.Warning($"[LLMAssistant] Local LLM '{model}' stopped with an engine error on "
                            + $"device '{deviceKey}', so no text was produced: {chunk.Text}. If this device is not usable, "
                            + "set the backend's Device to Auto in Server > Backends.");
                        // The engine's message rides along so the one-shot accumulator can fail the request with it.
                        await onChunk(new JObject() { ["stopReason"] = "error", ["error"] = chunk.Text ?? "" });
                    }
                    break;
                    // Result duplicates the text already streamed as Chunk events: LLMProviderBackend.Generate's
                    // non-streaming accumulator appends both "chunk" and "result", so forwarding Result here would
                    // double the text.
                    // ToolCallDelta/ToolCallAbort are dropped (the completed NativeToolCall is what consumers read), and only ToolLoop emits ToolResult.
            }
        }
    }

    /// <summary>Builds the <c>{id, name, arguments}</c> shape of <see cref="GenerateLive"/>'s <c>native_tool_call</c> event, the shape
    /// <see cref="RemoteOpenAILLMProvider"/> emits too: <c>arguments</c> is a parsed <see cref="JObject"/>, and malformed JSON (the engine's
    /// parser never emits it) fails soft into an empty object rather than losing the whole chunk.</summary>
    internal static JObject NativeToolCallJson(NativeToolCall call)
    {
        JObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(call.Arguments) ? new JObject() : JObject.Parse(call.Arguments);
        }
        catch (Exception ex)
        {
            Logs.Debug($"[LLMAssistant] Malformed native tool-call arguments JSON for '{call.Name}': {ex.Message}");
            args = new JObject();
        }
        return new JObject { ["id"] = call.Id, ["name"] = call.Name, ["arguments"] = args };
    }

    /// <summary>Builds the engine's native request from the extension's input: messages/roles, sampling knobs
    /// from settings plus per-request overrides, the vision attachment (decoded only for the final user turn, as
    /// the engine's vision path only ever looks at the latest one), the offered tools, and the conversation's
    /// prefix-cache key (see <see cref="BuildRequestCore"/>).</summary>
    private async Task<TextRequest> BuildRequestAsync(ExtendedLLMInput input, string deviceKey, string path, CancellationToken ct)
    {
        List<LLMMessage> source = input.Messages is { Count: > 0 } ? input.Messages : SyntheticMessages(input);
        int lastUserIdx = -1;
        for (int i = 0; i < source.Count; i++)
        {
            if (source[i].Role == LLMRoles.User)
            {
                lastUserIdx = i;
            }
        }
        List<TextMessage> messages = [];
        bool splitReasoning = HasThinkReply(source) && TakesReasoningContentFromFile(path);
        for (int i = 0; i < source.Count; i++)
        {
            LLMMessage m = source[i];
            string content = m.Content ?? "";
            List<ImageData> images = null;
            VideoClip video = null;
            if (i == lastUserIdx && m.Media is { Count: > 0 })
            {
                // Videos travel as encoded bytes (the engine decodes them); only still images go through the pixel decoder.
                images = await DecodeImagesAsync([.. m.Media.Where(a => a is null || !a.IsVideo)], ct);
                video = await ReadVideoAsync(m.Media, ct);
                if (images.Count > 0 || video is not null)
                {
                    // The chat layer inlines "[Attached image URL: ...]" into the text alongside real media so
                    // the model can reference the path when chaining tools. That annotation must never reach a
                    // vision model's literal question (it badly degrades small VLMs), so strip it here.
                    content = StripImageAnnotations(content);
                }
            }
            messages.Add(ToTextMessage(m, content, images, splitReasoning, video));
        }
        List<ToolDefinition> tools = null;
        int imageCount = messages.Sum(m => m.Images?.Count ?? 0);
        bool dropTools = input.Tools is { Count: > 0 } && DropsToolsForImages(imageCount > 0 ? ReadGgufModelFacts(path).Family : null, imageCount);
        if (dropTools)
        {
            Logs.Warning($"[LLMAssistant] '{input.Model}' takes no tools on its image route, so this image question is answered without its {input.Tools.Count} tool(s).");
        }
        // Tools are offered whenever the request names them; the engine picks the dialect from the model.
        if (input.Tools is { Count: > 0 } && !dropTools)
        {
            tools = [.. input.Tools.Select(t => new ToolDefinition
            {
                // Id, not display name: the model calls it by id and the executor resolves it by id.
                Name = t["id"]?.ToString() ?? t["name"]?.ToString() ?? "",
                Description = t["description"]?.ToString() ?? "",
                JsonSchema = (t["parameters"] as JObject ?? new JObject()).ToString()
            })];
        }
        // The user comes from the server-side session, never from the request body.
        TextRequest request = BuildRequestCore(input, messages, tools, deviceKey, Settings, input.RequestSession?.User?.UserID, PrimaryDeviceKey());
        // A forced tool names one of the offered tools, which this request no longer carries.
        return dropTools ? request with { ForceToolId = null } : request;
    }

    /// <summary>The pure tail of <see cref="BuildRequestAsync"/>: turns the already-resolved messages/tools
    /// plus <paramref name="input"/>'s per-request overrides and <paramref name="settings"/>'s provider-wide
    /// defaults into the engine's native <see cref="TextRequest"/>. Pulled out so every scalar mapping
    /// (<see cref="TextRequest.EnableThinking"/> included) is unit-testable against a freshly constructed
    /// <see cref="HartsyLocalLLMProviderSettings"/>; the rest of <see cref="BuildRequestAsync"/> needs a live
    /// host (the model path resolution reads
    /// <c>Program.ServerSettings</c>; the image-decode loop is async I/O), this does neither.
    ///
    /// <para><b>Prefix-KV reuse.</b> A request continuing a conversation (<see cref="ExtendedLLMInput.ConversationId"/>
    /// set by its route) for a known <paramref name="userId"/> carries <see cref="TextRequest.PrefixCacheKey"/>
    /// (<see cref="PrefixCacheKeyFor(string, string, string)"/>): the engine keeps that conversation's KV cache
    /// between calls and prefills only the tokens past the longest prefix it already holds, equivalent to a fresh
    /// prefill, byte-identical on CPU (on CUDA the reused KV of an earlier reply came from decode steps, not one
    /// batched prefill, so it can round differently). Every round of a tool loop is built from the same input, so
    /// it carries the same key. No <see cref="TextRequest.PrefixCacheCapacityHint"/>: from engine alpha.242 it only
    /// sizes a key's first allocation. The engine shrinks what a request retains to its length plus
    /// <c>vram.prefixCacheHeadroomTokens</c> when the request ends, and grows it by an on-device copy when a later
    /// request needs more room, so anything past this request's own prompt + <c>MaxTokens</c> would be allocated only
    /// to be copied away. The engine's default (exactly that) is also what an uncached request allocates.
    ///
    /// No key when <see cref="HartsyLocalLLMProviderSettings.ReuseConversationPrefix"/> is off, or when
    /// <see cref="HartsyLocalLLMProviderSettings.AlwaysFreeMemory"/> is on, which unloads the slot (and
    /// the engine's prefix store with it) after every request, so a key could only make each request allocate more
    /// KV than it needs; or when <see cref="HartsyLocalLLMProviderSettings.VramMode"/> is Aggressive or Maximum
    /// (<see cref="VramTier"/>), which the user picked to hold the least VRAM between
    /// requests: a retained entry is live memory that a same-process pipeline's OOM recovery or a pool trim
    /// cannot reclaim, unlike a finished request's KV.
    /// <see cref="TextRequest.CacheWeightCasts"/>/<see cref="TextRequest.PreloadRedundantWeightSplits"/> stay at
    /// the backend default: nothing here measured a reason to move them.</para></summary>
    internal static TextRequest BuildRequestCore(ExtendedLLMInput input, List<TextMessage> messages,
        List<ToolDefinition> tools, string deviceKey, HartsyLocalLLMProviderSettings settings, string userId = null, string primaryDevice = null)
    {
        VramTier? tier = Enum.TryParse(settings.VramMode?.Trim(), ignoreCase: true, out VramTier parsed) ? parsed : null;
        string backend = BackendFactory.Kind(deviceKey ?? primaryDevice);
        // An explicit false prevents the engine from reloading an idle CPU model with smaller projections.
        // Reserve that choice for Performance. Maximum and the separate unload switch both release after each reply.
        bool? unload = settings.AlwaysFreeMemory || tier == VramTier.Maximum ? true
            : tier == VramTier.Performance ? false : null;
        string prefixCacheKey = settings.ReuseConversationPrefix && unload != true && tier != VramTier.Aggressive
            ? PrefixCacheKeyFor(userId, input.ConversationId, input.Model)
            : null;
        bool greedy = input.Temperature <= 0;
        // Model sampling leaves every knob unset, so the engine fills each from the model's recommendation for the thinking mode the request
        // renders in (TextSamplingDefaults), else its plain defaults. Greedy keeps its 0, which the engine reads as greedy whatever the model.
        bool modelSampling = UsesModelSampling(settings.SamplingSource);
        int? effort = ReasoningEffortFor(input.ThinkingEffort) ?? ReasoningEffortFor(settings.ReasoningEffort);
        return new()
        {
            Messages = messages,
            // Not SystemPrompt too: ExtendedLLMInput always folds the system prompt into Messages[0] (and
            // keeps it in sync; see ExtendedLLMInput.Create and CreateFromMessages), so setting both
            // here double-injects it into the chat template. Confirmed live: this produced garbage/off-topic
            // output from real GGUF vision models under the WS chat path (verified 2026-07-25 testing against
            // llava-v1.5-7b/Qwen2.5-VL-7B).
            Temperature = modelSampling && !greedy ? null : Math.Max(0, input.Temperature),
            TopP = modelSampling ? null : input.TopP > 0 ? input.TopP : ExtendedLLMInput.DefaultTopP,
            TopK = !modelSampling && settings.TopK > 0 ? settings.TopK : null,
            MinP = !modelSampling && settings.MinP > 0 ? settings.MinP : null,
            RepetitionPenalty = !modelSampling && settings.RepetitionPenalty > 0 ? settings.RepetitionPenalty : null,
            MaxTokens = input.MaxTokens > 0 ? input.MaxTokens : ExtendedLLMInput.DefaultMaxTokens,
            Seed = input.Seed,
            Greedy = greedy,
            // Voice callers send false (Qwen3 thinking adds hundreds of tokens before the first spoken word); null
            // (every caller before this field existed, and still every caller except the new messages/enableThinking
            // WS request fields) leaves the template's own default alone -- unchanged behavior. A reasoning effort set
            // on the backend asks for thinking when the chat leaves it unset, so the sampler reads the same mode the
            // prompt renders in; an explicit off drops the effort.
            EnableThinking = input.EnableThinking ?? (effort is null ? null : true),
            ReasoningEffort = input.EnableThinking == false ? null : effort,
            // A request's own loop count wins; else the backend's default; else null leaves the checkpoint's default to the engine.
            Loops = input.Loops is > 0 ? input.Loops : BackendDefaultLoops(settings.RecurrentLoops),
            Device = deviceKey,
            Tools = tools,
            // The engine refuses a name that is not one of the offered tools; the tool loop clears it after round one.
            ForceToolId = input.ForceToolId,
            // Vulkan decides graph decode itself; forcing it there fails Gemma-2/3 instead of decoding eagerly.
            GraphDecode = settings.GraphDecode && backend != "vulkan" ? true : null,
            SpeculativeDecode = settings.SpeculativeDecode ? true : null,
            // Packed execution is separate from the checkpoint precision chosen below.
            LowVramQuant = settings.LowVramQuant || (tier == VramTier.Maximum && backend != "cpu")
                ? "true" : null,
            WeightPrecision = WeightPrecisionFor(settings.WeightPrecision),
            // A video's sampling: null leaves the model's own defaults (1 fps, 256 frames) in force.
            VideoFps = settings.VideoFps > 0 ? settings.VideoFps : null,
            VideoMaxFrames = settings.VideoMaxFrames > 0 ? settings.VideoMaxFrames : null,
            Placement = PlacementFor(settings.Placement),
            AlwaysFreeMemory = unload,
            PrefixCacheKey = prefixCacheKey
        };
    }

    /// <summary>The RecurrentLoops setting as the engine takes it: null when unset (0), and null with a warning when above
    /// <see cref="LoopedTransformerConfig.DefaultMaxLoops"/>, the ceiling of every looped GGUF the engine loads, so a typo in the
    /// setting leaves the checkpoint's default in force rather than failing every request (as <see cref="PlacementFor"/> does).
    /// A request's own count is not bounded here: the engine rejects it with a message naming the model's maximum.</summary>
    internal static int? BackendDefaultLoops(int recurrentLoops)
    {
        if (recurrentLoops > LoopedTransformerConfig.DefaultMaxLoops)
        {
            Logs.Warning($"[LLMAssistant] RecurrentLoops {recurrentLoops} is above the {LoopedTransformerConfig.DefaultMaxLoops} passes a looped model runs; using the checkpoint's default.");
            return null;
        }
        return recurrentLoops > 0 ? recurrentLoops : null;
    }

    /// <summary>The engine's weight-precision word for the WeightPrecision setting: a GGUF block type a MOSS-VL checkpoint folder's BF16
    /// weights are re-quantized to. Blank, <c>native</c> or unrecognized is null, which keeps the stored weights rather than failing every
    /// request on a typo (the engine refuses an unknown name).</summary>
    internal static string WeightPrecisionFor(string precision)
    {
        string value = precision?.Trim().ToLowerInvariant();
        return value is "q8_0" or "q6_k" or "q5_k" or "q4_k" or "q4_0" ? value : null;
    }

    /// <summary>Whether the SamplingSource setting asks for the model's recommended sampling; anything but <c>model</c> keeps these settings.</summary>
    internal static bool UsesModelSampling(string source) => string.Equals(source?.Trim(), "model", StringComparison.OrdinalIgnoreCase);

    /// <summary>The engine's reasoning effort for the ReasoningEffort setting (<c>low</c>, <c>high</c>, <c>max</c>, read by the engine's own
    /// parser); blank, <c>default</c> or unrecognized is null, which leaves the model's own default rather than failing every request on a typo.</summary>
    internal static int? ReasoningEffortFor(string effort)
    {
        string value = effort?.Trim().ToLowerInvariant();
        return value is "low" or "high" or "max" ? HartsyInference.LLM.ChatTemplates.EncodeOptions.ParseReasoningEffort(value) : null;
    }

    /// <summary>The architectures whose image route takes no tools: the engine refuses a request that carries an image and tools by name
    /// (Qwen4: <c>TextService.Qwen4VisionMessages</c>), so a turn whose question carries an image is sent without them.</summary>
    internal static readonly IReadOnlySet<string> ImageTurnTakesNoTools = new HashSet<string>(StringComparer.Ordinal) { "qwen4exp" };

    /// <summary>Whether a request for a model of <paramref name="family"/> whose last user turn carries <paramref name="imageCount"/> still images
    /// must leave its tools out (<see cref="ImageTurnTakesNoTools"/>).</summary>
    internal static bool DropsToolsForImages(string family, int imageCount) => imageCount > 0 && family is not null && ImageTurnTakesNoTools.Contains(family);

    /// <summary>The first attached video as the engine's <see cref="VideoClip"/> (encoded bytes plus a container hint), or null when the
    /// message has none. A local upload arrives as <c>Type="file"</c> (a path, see <see cref="MediaResolver"/>) and is read here; inline
    /// base64 is decoded; a remote URL is not fetched. The model answers about one video, so extra videos are ignored with a warning.
    /// A file over <see cref="MediaStorageService.MaxVideoBytes"/> is refused.</summary>
    internal static async Task<VideoClip> ReadVideoAsync(List<LLMMediaAttachment> media, CancellationToken ct)
    {
        List<LLMMediaAttachment> videos = [.. media.Where(a => a is { IsVideo: true } && !string.IsNullOrEmpty(a.Data))];
        if (videos.Count == 0)
        {
            return null;
        }
        if (videos.Count > 1)
        {
            Logs.Warning($"[LLMAssistant] {videos.Count} videos were attached; the model answers about one, so only the first is used.");
        }
        LLMMediaAttachment video = videos[0];
        byte[] bytes;
        switch (video.Type)
        {
            case "file":
                if (new FileInfo(video.Data).Length > MediaStorageService.MaxVideoBytes)
                {
                    throw new SwarmReadableErrorException($"The attached video is larger than {MediaStorageService.MaxVideoBytes / (1024 * 1024)} MB.");
                }
                bytes = await File.ReadAllBytesAsync(video.Data, ct);
                break;
            case "base64":
                bytes = Convert.FromBase64String(video.Data);
                break;
            default:
                Logs.Warning("[LLMAssistant] A video given by URL cannot be read here; attach the file instead.");
                return null;
        }
        string format = video.MediaType?.ToLowerInvariant() switch
        {
            "video/webm" => "webm",
            "video/quicktime" => "mov",
            "video/mp4" => "mp4",
            _ => null,
        };
        return new VideoClip { Data = bytes, Format = format };
    }

    /// <summary>The engine's placement word for the Placement setting: auto, gpu, split or offload. Blank or unrecognized is
    /// null, which leaves the engine's own default (auto) in force rather than failing every request on a typo.</summary>
    internal static string PlacementFor(string placement)
    {
        string value = placement?.Trim().ToLowerInvariant();
        return value is "auto" or "gpu" or "split" or "offload" ? value : null;
    }

    /// <summary>The engine prefix-cache key for one user's conversation on one model, or null unless all three are
    /// present, so a request with no conversation (or no user) never touches the engine's store. The user id comes
    /// from the server-side session, so a client choosing its own conversation id can only ever reach its own
    /// user's entries. Hashed (SHA-256, first 128 bits) rather than concatenated, so no raw id (on the voice
    /// routes that includes a SwarmUI session id, which is a credential) sits in the engine's key store or in
    /// anything that logs it; each part is length-prefixed first, so no choice of ids makes two different triples
    /// hash the same input. The model id is case-folded, matching <see cref="ResolvePath"/>'s own comparison.</summary>
    internal static string PrefixCacheKeyFor(string userId, string conversationId, string model)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(model))
        {
            return null;
        }
        string modelKey = model.Trim().ToLowerInvariant();
        string material = $"{userId.Length}:{userId}|{conversationId.Length}:{conversationId}|{modelKey.Length}:{modelKey}";
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "llmassistant:" + Convert.ToHexString(digest, 0, 16).ToLowerInvariant();
    }

    /// <summary>Builds a minimal message list from the legacy UserMessage/SystemPrompt fields, for callers that
    /// never populated <see cref="ExtendedLLMInput.Messages"/> (mirrors <see cref="ExtendedLLMInput.Create"/>).</summary>
    private static List<LLMMessage> SyntheticMessages(ExtendedLLMInput input)
    {
        List<LLMMessage> list = [];
        if (!string.IsNullOrEmpty(input.SystemPrompt))
        {
            list.Add(new LLMMessage { Role = LLMRoles.System, Content = input.SystemPrompt });
        }
        list.Add(new LLMMessage { Role = LLMRoles.User, Content = input.UserMessage ?? "" });
        return list;
    }

    /// <summary>Maps the extension's role string onto the engine's native <see cref="TextRole"/>. A Tool-role
    /// message used to fall through to <see cref="TextRole.User"/> like any other unrecognized string: harmless
    /// while nothing ever constructed one, but wrong the moment something does (eg a native-tool-calling turn
    /// replaying history that already contains a <see cref="LLMRoles.Tool"/> message): the engine's chat
    /// templates render a <c>tool</c> turn differently (Qwen's <c>&lt;tool_response&gt;</c>, the Jinja
    /// OpenAI-shaped <c>tool_call_id</c>/<c>name</c> fields), and a model expecting that shape sees a plain user
    /// turn instead.</summary>
    internal static TextRole RoleFor(string role) => role switch
    {
        LLMRoles.System => TextRole.System,
        LLMRoles.Assistant => TextRole.Assistant,
        LLMRoles.Tool => TextRole.Tool,
        _ => TextRole.User
    };

    /// <summary>Builds one engine <see cref="TextMessage"/> from an extension <see cref="LLMMessage"/>, including
    /// the id/name a <see cref="LLMRoles.Tool"/> turn carries. Pulled out of <see cref="BuildRequestAsync"/> so the
    /// role/id mapping is unit-testable without constructing a provider (which needs a live <c>SettingsRaw</c>).
    /// With <paramref name="splitReasoning"/> (<see cref="TakesReasoningContent(string)"/> for the model's template), an assistant
    /// reply's <c>&lt;think&gt;</c> blocks move to <see cref="TextMessage.ReasoningContent"/> (<see cref="TrySplitThinkBlocks"/>), unless
    /// that would leave an empty turn: a reply that is only reasoning, with no answer or tool call, stays as stored.</summary>
    internal static TextMessage ToTextMessage(LLMMessage m, string content, List<ImageData> images, bool splitReasoning = false, VideoClip video = null)
    {
        bool isTool = m.Role == LLMRoles.Tool;
        string reasoning = null;
        if (splitReasoning && m.Role == LLMRoles.Assistant && TrySplitThinkBlocks(content, out string thought, out string answer)
            && (answer.Length > 0 || m.ToolCalls is { Count: > 0 }))
        {
            reasoning = thought;
            content = answer;
        }
        // TextMessage's ToolCallId/Name/ToolCalls are init-only, so they're set in the same initializer rather
        // than assigned after construction.
        return new TextMessage
        {
            Role = RoleFor(m.Role),
            Content = content,
            Images = images is { Count: > 0 } ? images : null,
            Video = video,
            ToolCallId = isTool ? m.ToolCallId : null,
            Name = isTool ? m.Name : null,
            ToolCalls = m.Role == LLMRoles.Assistant && m.ToolCalls is { Count: > 0 }
                ? [.. m.ToolCalls.Select(ToNativeToolCall)]
                : null,
            ReasoningContent = reasoning
        };
    }

    /// <summary>Maps one <c>{id, name, arguments}</c> wire-shaped tool call (the exact shape
    /// <see cref="NativeToolCallJson"/> emits on a <c>native_tool_call</c> frame, and so what a client replaying
    /// conversation history is expected to echo back in a <see cref="LLMMessage.ToolCalls"/> entry) onto the
    /// engine's <see cref="NativeToolCall"/>. <c>arguments</c> is accepted either as a parsed <see cref="JObject"/>
    /// (what a client gets from the earlier frame, and what it should normally send back) or as an already-
    /// serialized JSON string (since <see cref="NativeToolCall.Arguments"/> is a string either way, a client
    /// that re-serializes it costs nothing to also accept); anything else fails soft to <c>"{}"</c>, the same
    /// policy <see cref="NativeToolCallJson"/> uses for the inverse direction.</summary>
    internal static NativeToolCall ToNativeToolCall(JObject call) => new()
    {
        Id = call["id"]?.ToString() ?? "",
        Name = call["name"]?.ToString() ?? "",
        Arguments = call["arguments"] switch
        {
            JObject obj => obj.ToString(Newtonsoft.Json.Formatting.None),
            JValue { Type: JTokenType.String } str => str.ToString(),
            _ => "{}"
        }
    };

    /// <summary>Resolves each attachment (URL/base64/data-URI) to bytes and decodes to interleaved RGB, the
    /// engine's native <see cref="ImageData"/> shape, so it owns resizing/normalization per vision encoder.</summary>
    private static async Task<List<ImageData>> DecodeImagesAsync(List<LLMMediaAttachment> media, CancellationToken ct)
    {
        List<ImageData> images = [];
        foreach (LLMMediaAttachment att in media)
        {
            if (att is null || string.IsNullOrEmpty(att.Data))
            {
                continue;
            }
            string reference = att.Type == "base64"
                ? $"data:{(string.IsNullOrEmpty(att.MediaType) ? "image/png" : att.MediaType)};base64,{att.Data}"
                : att.Data;
            ImageInputResolver.ResolvedImage resolved = await ImageInputResolver.ResolveAsync(reference, ct);
            using MagickImage img = new(resolved.Bytes);
            // CMYK pixels read as RGB come out color-inverted, so convert to sRGB first.
            img.ColorSpace = ColorSpace.sRGB;
            byte[] rgb = img.GetPixels().ToByteArray(PixelMapping.RGB);
            images.Add(new ImageData { Rgb = rgb, Width = (int)img.Width, Height = (int)img.Height });
        }
        return images;
    }

    /// <summary>Removes the "[Attached image URL: …]" lines the chat layer appends to a user message (for
    /// tool-chaining). Those must never reach the VLM's question: the image is already delivered as pixels,
    /// not as a URL, and the raw path text badly degrades small models.</summary>
    private static string StripImageAnnotations(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        IEnumerable<string> kept = text.Split('\n')
            .Where(l => !l.TrimStart().StartsWith("[Attached image URL:", StringComparison.OrdinalIgnoreCase)
                && !l.TrimStart().StartsWith("[Attached video URL:", StringComparison.OrdinalIgnoreCase));
        return string.Join('\n', kept).Trim();
    }

    /// <inheritdoc/>
    public override int? CountTokens(string text)
    {
        if (Engine is null)
        {
            return null;
        }
        // ITextService.CountTokens never returns null (it falls back to a chars/4 heuristic internally when no
        // slot is loaded), so this can report a count as "exact" to LLMDispatcher even when nothing is resident.
        // Harmless: the returned number is the same estimate either way, just possibly mislabeled as exact.
        return Engine.Text.CountTokens(new DispatchModelSpec { Requested = "", Modality = Modality.Text }, text ?? "");
    }

    (int Count, bool Found) IIndexedModelProvider.Summary(string id)
    {
        LocalModelCatalog.Index index = OpenCatalog().Models;
        return (index.Count, index.Find(id) is not null);
    }

    int IIndexedModelProvider.BackendId => AbstractBackendData?.ID ?? -1;

    bool IIndexedModelProvider.IsDiscovering => !OpenCatalog().Completion.IsCompleted;

    LLMModelInfo IIndexedModelProvider.Find(string id, bool details)
    {
        LocalModelDiscovery.Entry entry = OpenCatalog().Models.Lookup(id);
        if (entry is null)
        {
            return null;
        }
        return details ? DescribeModels([entry], _ => true, CancellationToken.None)[0]
            : new LLMModelInfo { Id = entry.Id, BackendId = AbstractBackendData?.ID ?? -1 };
    }

    /// <summary>Compatibility for callers explicitly requesting the entire detailed list.</summary>
    public override async Task<List<LLMModelInfo>> ListModels(CancellationToken ct = default)
    {
        await OpenCatalog().Completion.WaitAsync(ct);
        return DescribeModels(OpenCatalog().Models.Page("", 0, int.MaxValue).Rows, _ => true, ct);
    }

    /// <summary>Limit outstanding synchronous file reads even when the filesystem outlives a request.</summary>
    private static readonly SemaphoreSlim PageReaders = new(4);

    /// <summary>Never let a blocked file read hold the picker open. A timed-out worker keeps its own
    /// result and its reader slot until the OS returns. Never mutate a page already being serialized.</summary>
    internal static async Task<List<LLMModelInfo>> ReadPageDetailsAsync(Func<List<LLMModelInfo>> read, CancellationToken deadline)
    {
        try
        {
            return await Task.Run(async () =>
            {
                await PageReaders.WaitAsync(deadline);
                try
                {
                    return read();
                }
                finally
                {
                    PageReaders.Release();
                }
            }, deadline).WaitAsync(deadline);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Use the widest active index as the single picker cursor. The ordinary index is a subset.
    /// Keep all devices for one model on the same page, even for sparse searches and off-page selections.</summary>
    internal static async Task<(List<LocalModelDiscovery.Entry> Rows, int Next, bool Scanning, int Skipped)> PickerPageAsync(
        IEnumerable<LocalModelCatalog> catalogs, LocalModelCatalog streaming, string[] roots,
        string search, int offset, int limit, string selected, string compare, bool refresh)
    {
        LocalModelCatalog[] active = [.. catalogs.Distinct()];
        LocalModelCatalog widest = active.Contains(streaming) ? streaming : active[0];
        Task scan = Task.WhenAll(active.Select(c => c.Open(roots, refresh).Completion));
        if (!scan.IsCompleted)
        {
            await Task.WhenAny(scan, Task.Delay(150));
        }
        bool scanning = !scan.IsCompleted;
        LocalModelCatalog.Index index = widest.Open(roots).Models;
        (List<LocalModelDiscovery.Entry> rows, int next) = index.Page(search, offset, limit);
        foreach (string id in new[] { selected, compare })
        {
            if (index.Find(id) is { } entry && !rows.Contains(entry))
            {
                rows.Add(entry);
            }
        }
        return (rows, next, scanning, index.Skipped);
    }

    internal static List<LocalModelDiscovery.Entry> VisibleRows(List<LocalModelDiscovery.Entry> page, bool streaming)
        => streaming ? page : page.FindAll(e => e.Checkpoint is null or { Family: MossVlConfig.ModelType });

    /// <summary>Only the selected models need header and capability probes.</summary>
    internal async Task<(List<LLMModelInfo> Models, bool DetailsTimedOut)> ModelPageAsync(
        List<LocalModelDiscovery.Entry> page, string search, int offset, string selected, string compare, CancellationToken deadline)
    {
        List<LocalModelDiscovery.Entry> rows = VisibleRows(page, ActiveCatalog == StreamingCatalog);
        bool Details(LocalModelDiscovery.Entry e) => e.MatchesId(selected) || e.MatchesId(compare)
            || (string.IsNullOrEmpty(selected) && offset == 0 && string.IsNullOrEmpty(search) && e == rows[0]);
        List<LLMModelInfo> models = await ReadPageDetailsAsync(() => DescribeModels(rows, Details, deadline), deadline);
        return (models ?? DescribeModels(rows, null, CancellationToken.None), models is null);
    }

    private List<LLMModelInfo> DescribeModels(List<LocalModelDiscovery.Entry> entries, Func<LocalModelDiscovery.Entry, bool> details, CancellationToken ct)
    {
        List<LLMModelInfo> models = new(entries.Count);
        string deviceLabel = PrimaryDeviceKey();
        string placement = PlacementFor(Settings.Placement);
        bool unpinned = LocalMemory.Unpinned(Settings);
        bool cuda = deviceLabel.StartsWith("cuda:", StringComparison.Ordinal);
        bool split = cuda && Memory?.MultiGpu != "off" && placement is not ("gpu" or "offload");
        bool individual = OffersAutomaticLane(deviceLabel, Memory, placement, unpinned);
        bool otherCuda = Memory?.Devices?.Any(key => key != deviceLabel && key.StartsWith("cuda:", StringComparison.Ordinal)) ?? cuda;
        int gpuCount = otherCuda && (split || individual) ? CudaDeviceCount() : 0;
        string devices = string.Join(",", SupportedDevices(deviceLabel, gpuCount, Memory, placement, unpinned));
        ILookup<string, TextPlacement> placed = IndexPlacements(details is null ? [] : Engine?.Text.LoadedPlacements ?? []);
        foreach (LocalModelDiscovery.Entry entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            string path = entry.FullPath;
            LocalModelDiscovery.CheckpointModel checkpoint = entry.Checkpoint;
            LLMModelInfo info = new()
            {
                Id = entry.Id,
                GgufPartIds = entry.PartIds,
                Name = checkpoint?.Name ?? Path.GetFileNameWithoutExtension(path),
                Provider = "hartsy-local",
                BackendId = AbstractBackendData?.ID ?? -1,
                SizeBytes = checkpoint?.SizeBytes ?? -1,
                ContextLength = checkpoint?.ContextLength ?? -1,
                Family = checkpoint?.Family,
                Quantization = checkpoint?.Quantization,
                IsLoaded = placed.Contains(FullPath(path)),
                Metadata = { ["device"] = deviceLabel, ["devices"] = devices, ["engine"] = EngineVersion }
            };
            models.Add(info);
            if (checkpoint is { Family: not MossVlConfig.ModelType })
            {
                StreamingText.MarkTextOnly(info);
            }
            // A null predicate is the name-only fallback. Skip file access even for resident models.
            if (details is null || (!details(entry) && !info.IsLoaded))
            {
                continue;
            }
            try
            {
                if (checkpoint is null)
                {
                    info.SizeBytes = entry.GgufSizeBytes();
                    ct.ThrowIfCancellationRequested();
                    GgufModelFacts facts = ReadGgufModelFacts(path);
                    info.ContextLength = facts.ContextLength;
                    info.Family = facts.Family;
                    info.Quantization = facts.Quantization;
                    info.SupportsTools = facts.TemplateTakesTools;
                }
                ct.ThrowIfCancellationRequested();
                AddPlacementAndCapabilities(info, path, placed,
                    checkpoint is { Family: not (MossVlConfig.ModelType or LocalModelDiscovery.Mistral5Family) });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logs.Debug($"[HartsyLocalLLMProvider] Could not read model details for '{path}': {ex.Message}");
            }
        }
        return models;
    }

    /// <summary>Adds the engine's placement (when it holds the model) and the input capabilities (<see cref="CapabilityMetadata"/>) to
    /// <paramref name="info"/>, for the model at <paramref name="path"/> (a GGUF or a checkpoint folder).</summary>
    private static void AddPlacementAndCapabilities(LLMModelInfo info, string path, ILookup<string, TextPlacement> placed, bool textOnly)
    {
        AddPlacementMetadata(info, placed[FullPath(path)].ToArray());
        if (textOnly)
        {
            return;
        }
        TextInputCapabilities capabilities = TextService.InputCapabilities(path);
        if (info.Family == LocalModelDiscovery.Mistral5Family)
        {
            capabilities = new TextInputCapabilities(capabilities.Images, Video: false, RealtimeSession: false);
        }
        foreach (KeyValuePair<string, string> entry in CapabilityMetadata(capabilities))
        {
            info.Metadata[entry.Key] = entry.Value;
        }
    }

    /// <summary>The model-list metadata for what a model takes besides text: <c>vision</c>, <c>video</c> and <c>realtime</c> as "true" when
    /// it does (the chat UI reads these to enable image and video attachments), and a <c>tags</c> list so an instruction matcher on a tag
    /// finds them. Nothing is written for a text-only model, so the UI treats its vision capability as unknown rather than false.</summary>
    internal static Dictionary<string, string> CapabilityMetadata(TextInputCapabilities capabilities)
    {
        Dictionary<string, string> metadata = [];
        List<string> tags = [];
        if (capabilities.Images)
        {
            metadata["vision"] = "true";
            tags.Add("vision");
        }
        if (capabilities.Video)
        {
            metadata["video"] = "true";
            tags.Add("video");
        }
        if (capabilities.RealtimeSession)
        {
            metadata["realtime"] = "true";
            tags.Add("realtime");
        }
        if (tags.Count > 0)
        {
            metadata["tags"] = string.Join(",", tags);
        }
        return metadata;
    }

    /// <summary>Compare can keep independent copies of one model. Keep their order stable across catalog refreshes.</summary>
    internal static ILookup<string, TextPlacement> IndexPlacements(IEnumerable<LoadedModelPlacement> loaded) =>
        loaded.OrderBy(slot => slot.DeviceKey, StringComparer.Ordinal)
            .ToLookup(slot => FullPath(slot.ModelPath), slot => slot.Placement, StringComparer.Ordinal);

    /// <summary>Expose the user-facing placement and retry reasons without serializing file paths or the full memory plan.</summary>
    internal static void AddPlacementMetadata(LLMModelInfo info, params TextPlacement[] placements)
    {
        // Compare slots need not share a device or cache. A model-only lookup cannot tell which slot will run.
        info.ResidentKvTokens = placements.Length == 1 ? Math.Max(0, placements[0].CurrentKvCapacityTokens ?? 0) : 0;
        info.RetriedUpload = placements.Length == 1 && !string.IsNullOrWhiteSpace(placements[0].UploadRetryReason);
        if (placements.Length == 0) return;
        string Explain(TextPlacement plan)
        {
            string reason = plan.Reason;
            if (!string.IsNullOrWhiteSpace(plan.UploadRetryReason))
            {
                reason = $"{plan.UploadRetryReason} {reason}".TrimEnd();
            }
            string type = plan.CurrentKvCacheType?.Trim();
            string cache = string.IsNullOrEmpty(type) ? "KV cache" : $"{type} KV cache";
            if (plan.CurrentKvCapacityTokens is int capacity && capacity > 0)
            {
                reason = FormattableString.Invariant($"{reason} {cache} holds up to {capacity:N0} tokens.").TrimStart();
            }
            else if (!string.IsNullOrEmpty(type))
            {
                reason = $"{reason} {cache}.".TrimStart();
            }
            else if (!string.IsNullOrWhiteSpace(plan.KvCacheType))
            {
                reason = $"{reason} Planned {plan.KvCacheType} KV cache.".TrimStart();
            }
            if (placements.Length == 1) return reason;
            string shared = plan.SharesHostMemory ? " (shares system RAM)" : "";
            return $"{PlacementLabel(plan)}{shared} — {reason}";
        }
        info.Metadata["placement"] = string.Join(" / ", placements.Select(PlacementLabel));
        info.Metadata["placement_reason"] = string.Join("\n", placements.Select(Explain));
        if (placements.Any(plan => plan.SharesHostMemory)) info.Metadata["shares_host_memory"] = "true";
        if (placements.Any(plan => plan.DeviceBudgetEstimated)) info.Metadata["device_budget_estimated"] = "true";
    }

    /// <summary>A short label for where a model was placed, for the model list and the chat header.</summary>
    internal static string PlacementLabel(TextPlacement placement)
    {
        string label = placement.Mode switch
        {
            TextPlacementMode.Cpu => "CPU",
            TextPlacementMode.Split => $"Split {string.Join(" + ", placement.Devices)}",
            TextPlacementMode.Offload => $"Offload on {placement.DeviceKey}",
            _ => $"GPU {placement.DeviceKey}",
        };
        if (placement.CpuExperts) label += " + CPU experts";
        if (placement.StorageBacked) label += " + disk reads";
        return label;
    }

    private static string FullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    /// <inheritdoc/>
    public override Task<bool> FreeMemory(bool systemRam)
        => Task.FromResult(FreeIdleMemory(AbstractBackendData, () => Engine?.Text.Unload() ?? false));

    internal static bool FreeIdleMemory(BackendHandler.BackendData data, Func<bool> unload)
    {
        if (data is null) return unload();
        lock (data.AccessLock)
        {
            return !data.CheckIsInUseAtAll && unload();
        }
    }

    /// <summary>Rich LLM requests bypass the image scheduler. Count them in Swarm's shared backend idle detection.</summary>
    internal sealed class GenerationClaim : IDisposable
    {
        private BackendHandler.BackendData _data;

        public GenerationClaim(BackendHandler.BackendData data)
        {
            _data = data;
            if (data is null) return;
            lock (data.AccessLock)
            {
                data.Claim();
                MemCleaner.TickIsGenerating();
            }
        }

        public void Dispose()
        {
            BackendHandler.BackendData data = Interlocked.Exchange(ref _data, null);
            if (data is null) return;
            lock (data.AccessLock)
            {
                MemCleaner.TickIsGenerating();
                data.UpdateLastReleaseTime();
                Interlocked.Decrement(ref data.Usages);
            }
        }
    }

    /// <summary>Let the engine measure available RAM and release only idle slots for other models.</summary>
    internal static int MaybeEvictForLowMemory(ITextService text, int evictBelowGb, DispatchModelSpec spec, TextRequest request,
        string primary, MemoryPolicy memory, CancellationToken ct)
    {
        if (evictBelowGb <= 0 || spec.Modality != Modality.Text || string.IsNullOrWhiteSpace(spec.LocalPath))
        {
            return 0;
        }
        ct.ThrowIfCancellationRequested();
        if (!LocalMemory.CanRequestIdleRelease(request, primary, memory))
        {
            return 0;
        }
        return text.ReleaseIdleModels((long)evictBelowGb << 30, spec.LocalPath, ct);
    }
}
