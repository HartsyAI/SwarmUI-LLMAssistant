using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>code_map: the shape of the chat's workspace at a glance — folders with how much is in them and what kinds of files,
/// then the files near the top. It is the cheap first look before code_glob and code_grep, sized to stay small enough for a
/// local model's window.</summary>
public sealed class CodeMapTool : CodeToolBase
{
    /// <summary>Most files looked at, folders and files listed, and the longest the map text may be.</summary>
    public const int MaxVisited = 50_000, MaxEntries = 200, MaxChars = 12_000;

    /// <summary>How many files of one folder are named before the rest are only counted.</summary>
    private const int MaxNamedFiles = 30;

    /// <summary>How many extensions are counted per folder.</summary>
    private const int MaxExtensions = 5;

    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.CodeMap;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        Workspace workspace = GetWorkspace(ctx, out JObject failure);
        if (workspace is null)
        {
            return Task.FromResult(failure);
        }
        return Run(workspace, ctx.Args, ctx.Ct);
    }

    /// <summary>Does the work in <paramref name="workspace"/>; separate from <see cref="Execute"/> so it can be run without a session.</summary>
    internal static Task<JObject> Run(Workspace workspace, JObject args, CancellationToken ct)
    {
        JObject failure;
        string start = ResolvePath(workspace, args["path"]?.ToString(), out failure);
        if (start is null)
        {
            return Task.FromResult(failure);
        }
        if (!Directory.Exists(start))
        {
            return Task.FromResult(Fail("The folder does not exist."));
        }
        // One walk gathers every file under the folder; the map is built from it, so the cost is paid once.
        List<string> files = [];
        bool cut = false;
        foreach (string file in WalkFiles(start, MaxVisited, ct))
        {
            files.Add(file);
            if (files.Count >= MaxVisited)
            {
                cut = true;
                break;
            }
        }
        string root = PathSandbox.Relative(workspace.Root, start);
        StringBuilder map = new();
        map.Append(root.Length == 0 ? "/" : root + "/").Append(" (").Append(files.Count).Append(files.Count == 1 ? " file" : " files").Append(")\n");
        // Group by the first path part under the folder: top-level folders and loose files.
        SortedDictionary<string, FolderInfo> folders = new(StringComparer.OrdinalIgnoreCase);
        SortedDictionary<string, FileInfo> loose = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string relative = PathSandbox.Relative(start, file);
            int slash = relative.IndexOf('/');
            string name = Path.GetFileName(file);
            FileInfo info = new(file);
            if (slash < 0)
            {
                loose[name] = info;
                continue;
            }
            string folder = relative[..slash];
            if (!folders.TryGetValue(folder, out FolderInfo stats))
            {
                stats = new FolderInfo();
                folders[folder] = stats;
            }
            stats.Files++;
            stats.Bytes += info.Length;
            string ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext.Length > 1)
            {
                stats.Extensions[ext] = stats.Extensions.GetValueOrDefault(ext) + 1;
            }
        }
        int entries = 0;
        bool truncated = cut;
        StringBuilder body = new();
        foreach (KeyValuePair<string, FolderInfo> pair in folders)
        {
            if (++entries > MaxEntries || body.Length > MaxChars)
            {
                truncated = true;
                break;
            }
            FolderInfo stats = pair.Value;
            body.Append("  ").Append(pair.Key).Append("/ — ").Append(stats.Files).Append(stats.Files == 1 ? " file" : " files").Append(", ").Append(Size(stats.Bytes)).Append('\n');
            foreach (KeyValuePair<string, int> ext in stats.Extensions.OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal).Take(MaxExtensions))
            {
                body.Append("      ").Append(ext.Key).Append(" ×").Append(ext.Value).Append('\n');
            }
        }
        foreach (KeyValuePair<string, FileInfo> pair in loose)
        {
            if (++entries > MaxEntries || body.Length > MaxChars)
            {
                truncated = true;
                break;
            }
            body.Append("  ").Append(pair.Key).Append(" (").Append(Size(pair.Value.Length)).Append(")\n");
        }
        if (truncated)
        {
            body.Append("  …\n");
        }
        string text = map.ToString() + body;
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars];
            truncated = true;
        }
        return Task.FromResult(new JObject
        {
            ["success"] = true,
            ["path"] = root,
            ["map"] = text,
            ["files"] = files.Count,
            ["truncated"] = truncated,
        });
    }

    /// <summary>What one top-level folder holds.</summary>
    private sealed class FolderInfo
    {
        /// <summary>Files anywhere under it.</summary>
        public int Files;

        /// <summary>Their total size in bytes.</summary>
        public long Bytes;

        /// <summary>Files per extension (with the dot, lowercased).</summary>
        public readonly Dictionary<string, int> Extensions = new(StringComparer.Ordinal);
    }

    /// <summary>A size as a person reads it.</summary>
    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} B",
    };
}
