using HartsyInference.Engine;
using HartsyInference.Engine.Planning.Memory;
using HartsyInference.Engine.Requests;
using LocalSettings = Hartsy.Extensions.LLMAssistant.Backends.HartsyLocalLLMProvider.HartsyLocalLLMProviderSettings;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Maps the local card to engine constraints. The engine owns validation, budgeting and placement.</summary>
internal static class LocalMemory
{
    public static MemoryPolicy Policy(LocalSettings settings)
    {
        static string Size(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        MemoryPolicy policy = new()
        {
            Devices = Size(settings.AllowedGpus)?.Split(',', StringSplitOptions.TrimEntries),
            MultiGpu = settings.AllowMultiGpu ? null : "off",
            CpuOffload = settings.AllowCpuOffload ? null : "off",
            CpuCompute = settings.AllowCpuCompute ? null : "off",
            CpuFallback = settings.AllowCpuFallback ? null : "off",
            StorageOffload = settings.AllowStorageOffload ? null : "off",
            Prefetch = settings.AllowExpertPrefetch ? null : "off",
            VramReserve = Size(settings.VramReserve),
            RamReserve = Size(settings.RamReserve),
            VramLimit = Size(settings.VramLimit),
            RamLimit = Size(settings.RamLimit),
            ExpertCacheVram = Size(settings.ExpertCacheVram),
            ExpertCacheRam = Size(settings.ExpertCacheRam)
        };
        if (policy == new MemoryPolicy())
        {
            return null;
        }
        // Validate the original selectors before canonicalizing them for compare mode. Auto and
        // blank entries in the middle of a list must fail, never silently expand the permitted set.
        policy = policy.Snapshot();
        return policy.Devices is null ? policy : policy with
        {
            Devices = policy.Devices.Select(BackendFactory.CanonicalDeviceKey).ToArray()
        };
    }

    public static bool Unpinned(LocalSettings settings) =>
        settings.GPUDeviceId == 0 && LocalDeviceChoices.RequestedKind(settings.Device) == "auto";

    /// <summary>Resolve Auto against the allowed list before probing. The unrestricted probe runs a
    /// computation on CUDA and may try Vulkan at the same ordinal, even when only one is allowed.</summary>
    public static string InitialDevice(LocalSettings settings, MemoryPolicy policy, Func<string, int, string> resolveKind)
    {
        int ordinal = settings.GPUDeviceId;
        if (policy?.Devices is { } allowed && LocalDeviceChoices.RequestedKind(settings.Device) == "auto")
        {
            if (ordinal == 0)
            {
                return allowed[0];
            }
            return allowed.FirstOrDefault(key => BackendFactory.ParseOrdinal(key) == ordinal)
                ?? throw new ArgumentException($"GPU {ordinal} is outside Allowed GPUs. Choose a permitted GPU or use Auto with GPU 0.");
        }
        return LocalDeviceChoices.DeviceKeyFor(resolveKind(settings.Device, ordinal), ordinal);
    }

    /// <summary>Retain the engine's Auto selector after a successful CUDA probe so the engine can evaluate
    /// other GPUs and CPU fallback. Keep a probed Vulkan or CPU choice when CUDA could not run its kernels.</summary>
    public static string EngineSelector(LocalSettings settings, string kind)
    {
        if (kind == "cpu" && LocalDeviceChoices.RequestedKind(settings.Device) == "auto" && !settings.AllowCpuFallback)
        {
            throw new ArgumentException("Device Auto resolved to CPU but Allow CPU Fallback is off.");
        }
        return Unpinned(settings) && (kind == "cuda" || !string.IsNullOrWhiteSpace(settings.AllowedGpus))
            ? "auto" : LocalDeviceChoices.DeviceKeyFor(kind, settings.GPUDeviceId);
    }

    /// <summary>A non-null device forces an engine slot, even when placement is Auto. Compare lanes
    /// and explicit device requests keep their keys. Bare CUDA aliases a CUDA primary only.</summary>
    public static string RequestDevice(LocalSettings settings, string primary, string requested)
    {
        string key = requested?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key) || key == "auto")
        {
            return Unpinned(settings) ? null : primary;
        }
        // On a CPU or Vulkan primary, let the engine resolve bare CUDA to ordinal zero and
        // enforce the allowlist. Sending the primary would silently change compute backends.
        return key == "cuda" && BackendFactory.Kind(primary) == "cuda" ? primary : key;
    }

    /// <summary>Count allowed CUDA selectors, not dropdown choices. Auto and Vulkan can share an ordinal
    /// with a CUDA device without adding or removing a CUDA split stage.</summary>
    public static bool AllowsCudaSplit(IReadOnlyList<string> permitted) =>
        permitted is null || permitted.Count(device => BackendFactory.Kind(device) == "cuda") >= 2;

    /// <summary>Check the prepared chat lane before an optional idle release. Leave hardware probes,
    /// checkpoint-specific validation and the actual diagnostic to the engine's generation call.</summary>
    public static bool CanRequestIdleRelease(TextRequest request, string primary, MemoryPolicy memory)
    {
        if (request.Placement == "split" && !AllowsCudaSplit(memory?.Devices))
        {
            return false;
        }
        string[] devices = (request.Device ?? primary).Split('+', StringSplitOptions.TrimEntries);
        for (int i = 0; i < devices.Length; i++)
        {
            string key = devices[i];
            string kind = BackendFactory.Kind(key);
            // Resolving auto:N or a ranked Vulkan selector could touch a driver. Only use known keys.
            if (!BackendFactory.IsValidSelector(key) || kind == "auto" || devices.Length > 1 && kind != "cuda")
            {
                return false;
            }
            if (kind == "cpu")
            {
                return memory?.CpuCompute != "off" && request.Placement is null or "auto";
            }
            if (kind == "vulkan" && (request.Placement is "offload" or "split"
                || memory?.Devices is not null && !BackendFactory.HasExplicitOrdinal(key)))
            {
                return false;
            }
            devices[i] = BackendFactory.CanonicalDeviceKey(key);
            if (memory?.Devices is { } allowed && !allowed.Contains(devices[i]))
            {
                return false;
            }
        }
        // Reuse the engine's distinct-device, split and offload checks without changing the request.
        MemoryPolicy lane = (memory ?? new MemoryPolicy()) with
        {
            Mode = request.Placement,
            Devices = devices,
            SplitMode = devices.Length > 1 ? "layer" : null
        };
        try
        {
            _ = lane.Snapshot();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
