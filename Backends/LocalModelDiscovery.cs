using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using HartsyInference.Core.Runtime;
using HartsyInference.LLM.Models.Mistral5;
using HartsyInference.LLM.Models.MossVl;
using HartsyInference.ModelAssets.Checkpoints;
using HartsyInference.ModelAssets.Gguf;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Finds the local models the engine can run besides single GGUF files: Hugging Face checkpoint <em>folders</em> of a
/// model the engine loads from a folder. Streaming CPU text families require a separate opt-in. Pure file logic over the folders it is given,
/// so it is unit-testable without a SwarmUI host.</summary>
internal static class LocalModelDiscovery
{
    /// <summary>The deepest folder level searched below a model folder, so a stray huge tree is not walked end to end.</summary>
    private const int MaxDepth = 5;

    internal const string Mistral5Family = "mistral5";
    private const string Mistral5Index = "consolidated.safetensors.index.json";

    /// <summary>A checkpoint folder listed as a chat model.</summary>
    /// <param name="Id">The model id: the folder's path relative to its model folder, with <c>/</c> separators.</param>
    /// <param name="Name">The folder's name.</param>
    /// <param name="FullPath">The folder's full path, without a trailing separator. The engine compares loaded paths as strings, so the
    /// same spelling must be passed on every request or the model reloads.</param>
    /// <param name="SizeBytes">The total size of its safetensors files.</param>
    /// <param name="Quantization">A label for the weights: BF16, NF4, FP8 or the config's own quantization method.</param>
    /// <param name="ContextLength">The text model's maximum positions, or -1 when the config does not say.</param>
    /// <param name="Family">The checkpoint's model_type, used for display and routing.</param>
    internal sealed record CheckpointModel(string Id, string Name, string FullPath, long SizeBytes, string Quantization, int ContextLength,
        string Family = MossVlConfig.ModelType);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedAmbiguousFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name of the folder the engine writes converted-weight caches to beside a model. Its GGUF files are an
    /// implementation detail (a text-only conversion, no tokenizer), never chat models.</summary>
    internal const string QuantCacheFolder = "_gguf-cache";

    /// <summary>A verified GGUF split shares one id unless that would change filename precedence between roots.</summary>
    internal sealed record Entry(string Id, string FullPath, CheckpointModel Checkpoint = null, string[] Parts = null, bool SeparateId = false)
    {
        internal string[] PartIds { get; } = SeparateId ? null : Parts?.Select(p => Path.GetFileName(p)).ToArray();

        internal bool MatchesPath(string path)
        {
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return FullPath.Equals(path, comparison) || (PartIds is not null && Parts.Any(p => p.Equals(path, comparison)));
        }

        internal bool MatchesId(string id) => Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            || PartIds?.Contains(id, StringComparer.OrdinalIgnoreCase) == true;

        internal long GgufSizeBytes() => Parts is null ? LinkedFileLength.Of(FullPath) : Parts.Sum(LinkedFileLength.Of);
    }

    private static readonly Regex SplitName = new(@"\A(.+)-([0-9]{5})-of-([0-9]{5})\.gguf\z", RegexOptions.CultureInvariant);

    /// <summary>Only probe complete filename sets. The engine checks every split.no, count and tensor index.
    /// Keep separate entries on failure so the loader can report missing or invalid parts on selection.</summary>
    private static bool IsSplit(string first, int count)
    {
        try
        {
            using GgufLoader loader = new();
            loader.Load(first, reuseHeaders: true);
            return loader.Metadata.GetInteger("split.count") == count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Logs.Debug($"[LocalModelDiscovery] Could not confirm split GGUF '{first}': {ex.Message}");
            return false;
        }
    }

    internal static IEnumerable<string> EnumerateGgufFiles(string folder) =>
        Scan([folder]).Where(e => e.Checkpoint is null).Select(e => e.FullPath);

    internal static IEnumerable<CheckpointModel> EnumerateCheckpointModels(IEnumerable<string> folders) =>
        Scan(folders).Where(e => e.Checkpoint is not null).Select(e => e.Checkpoint);

    /// <summary>Walk each target once. Keep the user's logical path for model ids, but descend from the resolved
    /// directory so a junction to an ancestor cannot grow the path forever. Buffer only potential split names per directory.</summary>
    internal static IEnumerable<Entry> Scan(IEnumerable<string> folders, CancellationToken ct = default, Action<string> skipped = null)
        => ScanFolders(folders, ct, skipped, streaming: false);

    internal static IEnumerable<Entry> ScanWithStreaming(IEnumerable<string> folders, CancellationToken ct = default, Action<string> skipped = null)
        => ScanFolders(folders, ct, skipped, streaming: true);

    private static IEnumerable<Entry> ScanFolders(IEnumerable<string> folders, CancellationToken ct, Action<string> skipped, bool streaming)
    {
        HashSet<string> visited = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string root in folders)
        {
            Queue<(DirectoryInfo Directory, string Logical, int Depth)> pending = new();
            pending.Enqueue((new DirectoryInfo(root), root, 0));
            while (pending.TryDequeue(out (DirectoryInfo Directory, string Logical, int Depth) next))
            {
                ct.ThrowIfCancellationRequested();
                DirectoryInfo dir = next.Directory;
                string path = next.Logical;
                IEnumerator<FileSystemInfo> children;
                try
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        dir = dir.ResolveLinkTarget(true) as DirectoryInfo ?? dir;
                    }
                    if (!visited.Add(Path.TrimEndingDirectorySeparator(dir.FullName)))
                    {
                        continue;
                    }
                    children = dir.EnumerateFileSystemInfos().GetEnumerator();
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    skipped?.Invoke($"{path}: {ex.Message}");
                    continue;
                }
                bool config = false, nativeParams = false, gguf = false;
                Dictionary<(string Stem, int Count), List<string>> splits = [];
                using (children)
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        FileSystemInfo item;
                        try
                        {
                            if (!children.MoveNext())
                            {
                                break;
                            }
                            item = children.Current;
                        }
                        catch (Exception ex) when (IsFileError(ex))
                        {
                            skipped?.Invoke($"{path}: {ex.Message}");
                            break;
                        }
                        if (item is DirectoryInfo sub)
                        {
                            if (!sub.Name.Equals(QuantCacheFolder, StringComparison.OrdinalIgnoreCase))
                            {
                                int depth = sub.Name.StartsWith('.') || sub.Name.StartsWith('_') ? MaxDepth + 1 : next.Depth + 1;
                                pending.Enqueue((sub, Path.Combine(path, sub.Name), depth));
                            }
                        }
                        else if (item.Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                        {
                            gguf = true;
                            if (!item.Name.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                            {
                                string file = Path.Combine(path, item.Name);
                                Match match = SplitName.Match(item.Name);
                                if (match.Success)
                                {
                                    int index = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                                    int count = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                                    if (count > 1 && index > 0 && index <= count)
                                    {
                                        var key = (match.Groups[1].Value, count);
                                        if (!splits.TryGetValue(key, out List<string> parts))
                                        {
                                            splits[key] = parts = [];
                                        }
                                        parts.Add(file);
                                        continue;
                                    }
                                }
                                yield return new(item.Name, file);
                            }
                        }
                        else if (item.Name.Equals("config.json", StringComparison.OrdinalIgnoreCase))
                        {
                            config = true;
                        }
                        else if (item.Name.Equals("params.json", StringComparison.OrdinalIgnoreCase))
                        {
                            nativeParams = true;
                        }
                    }
                }
                foreach (var (key, parts) in splits)
                {
                    ct.ThrowIfCancellationRequested();
                    parts.Sort(StringComparer.Ordinal);
                    if (parts.Count == key.Count && IsSplit(parts[0], key.Count))
                    {
                        yield return new(Path.GetFileName(parts[0]), parts[0], Parts: [.. parts]);
                        continue;
                    }
                    foreach (string file in parts)
                    {
                        yield return new(Path.GetFileName(file), file);
                    }
                }
                // The depth limit applies to checkpoint probes only, never to GGUF discovery.
                bool native = streaming && nativeParams;
                if ((config || native) && next.Depth <= MaxDepth)
                {
                    CheckpointModel checkpoint = null;
                    try
                    {
                        HfCheckpointInfo info = config ? HfCheckpointDirectory.TryProbe(path) : null;
                        if (info is not null && (info.ModelType == MossVlConfig.ModelType || (streaming && StreamingText.IsSupported(info))))
                        {
                            checkpoint = Describe(root, info);
                        }
                        else if (native)
                        {
                            checkpoint = DescribeMistral5(root, path);
                        }
                        if (checkpoint is not null && gguf)
                        {
                            checkpoint = null;
                            if (WarnedAmbiguousFolders.TryAdd(path, 0))
                            {
                                Logs.Warning($"[LLMAssistant] '{path}' holds both a GGUF and a checkpoint. Keep them in separate folders. Only the GGUF is listed.");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        skipped?.Invoke($"{path}: {ex.Message}");
                    }
                    if (checkpoint is not null)
                    {
                        yield return new(checkpoint.Id, checkpoint.FullPath, checkpoint);
                    }
                }
            }
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    /// <summary>Native Mistral folders carry params and Tekken. Indexless packs must reach the engine as a file path.</summary>
    private static CheckpointModel DescribeMistral5(string root, string path)
    {
        if (!File.Exists(Path.Combine(path, "tekken.json"))) return null;
        string[] weights = Directory.GetFiles(path, "*.safetensors");
        string index = Path.Combine(path, Mistral5Index);
        bool indexed = File.Exists(index);
        if (indexed ? !MatchesNativeIndex(index, weights) : weights.Length != 1 || ShardSetDiscovery.Resolve(weights[0]).Count != 1)
        {
            return null;
        }

        Mistral5Config config = Mistral5Config.Parse(File.ReadAllText(Path.Combine(path, "params.json")));
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string id = Path.GetRelativePath(root, full).Replace('\\', '/');
        return new CheckpointModel(id, Path.GetFileName(full), indexed ? full : Path.GetFullPath(weights[0]),
            WeightSize(weights), config.UsesFp8Projections ? "FP8 + MXFP4" : "MXFP4", config.ContextLength, Mistral5Family);
    }

    private static bool MatchesNativeIndex(string index, string[] files)
    {
        using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(index));
        if (!TryGetObject(json.RootElement, "weight_map", out JsonElement map)) return false;
        HashSet<string> indexed = new(StringComparer.Ordinal);
        foreach (JsonProperty tensor in map.EnumerateObject())
        {
            if (tensor.Value.ValueKind != JsonValueKind.String || tensor.Value.GetString() is not string file) return false;
            indexed.Add(file);
        }
        return indexed.Count > 0 && indexed.SetEquals(files.Select(Path.GetFileName));
    }

    private static CheckpointModel Describe(string root, HfCheckpointInfo info)
    {
        string full = Path.GetFullPath(info.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string id = Path.GetRelativePath(root, full).Replace('\\', '/');
        (string quantization, int context) = ReadConfig(info.ConfigPath);
        if (info.ModelType != MossVlConfig.ModelType)
        {
            (quantization, context) = StreamingText.Describe(info, context);
        }
        return new CheckpointModel(id, Path.GetFileName(full), full, WeightSize(Directory.EnumerateFiles(full, "*.safetensors")),
            quantization, context, info.ModelType);
    }

    private static long WeightSize(IEnumerable<string> files)
    {
        long size = 0;
        foreach (string shard in files)
        {
            try
            {
                FileInfo file = new(shard);
                size += (file.ResolveLinkTarget(true) as FileInfo)?.Length ?? file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logs.Debug($"[LocalModelDiscovery] Could not stat '{shard}': {ex.Message}");
            }
        }
        return size;
    }

    /// <summary>The weights label and context length from a checkpoint's <c>config.json</c>; ("BF16", -1) when it says neither.</summary>
    internal static (string Quantization, int ContextLength) ReadConfig(string configPath)
    {
        string quantization = "BF16";
        int context = -1;
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(configPath));
            JsonElement config = document.RootElement;
            if (TryGetObject(config, "quantization_config", out JsonElement quant))
            {
                string method = quant.TryGetProperty("quant_method", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                quantization = method switch
                {
                    "bitsandbytes" => quant.TryGetProperty("bnb_4bit_quant_type", out JsonElement t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString().ToUpperInvariant() : "INT8",
                    "compressed-tensors" => "FP8",
                    null => "quantized",
                    _ => method.ToUpperInvariant(),
                };
            }
            JsonElement text = TryGetObject(config, "text_config", out JsonElement t2) ? t2 : config;
            if (text.TryGetProperty("max_position_embeddings", out JsonElement positions) && positions.TryGetInt32(out int value) && value > 0)
            {
                context = value;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Logs.Debug($"[LocalModelDiscovery] Could not read '{configPath}': {ex.Message}");
        }
        return (quantization, context);
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement child)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out child) && child.ValueKind == JsonValueKind.Object)
        {
            return true;
        }
        child = default;
        return false;
    }

    /// <summary>The model id a chat request names for the model at <paramref name="path"/>, the inverse of <see cref="ResolveModelPath"/>: a
    /// GGUF's file name, or a checkpoint folder's path relative to the model folder that holds it (with <c>/</c> separators). Null when the
    /// path is under none of <paramref name="folders"/>.</summary>
    internal static string IdFor(string path, IReadOnlyCollection<string> folders)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string folder in folders)
        {
            string relative = Path.GetRelativePath(folder, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
            {
                continue;
            }
            if (File.Exists(full))
            {
                return full.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
                    ? (Path.GetDirectoryName(relative) ?? ".").Replace('\\', '/')
                    : Path.GetFileName(full);
            }
            return relative.Replace('\\', '/');
        }
        return null;
    }

    /// <summary>Resolve a model without a live provider, using the same index and path rules as the chat.</summary>
    internal static string ResolveModelPath(string modelId, IReadOnlyCollection<string> folders)
    {
        LocalModelCatalog.Index index = new();
        foreach (Entry entry in Scan(folders))
        {
            index.Add(entry);
        }
        return index.Find(modelId)?.FullPath;
    }
}
