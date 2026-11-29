using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>Built-in tool: list one folder of what <see cref="FileReadTool"/> can read (the SwarmUI Data directory and the calling user's <see cref="FileWriteTool"/> output
/// sandbox), so a model can find a file's path before it reads it. A folder asked for by name is checked with <see cref="WebServer.CheckFilePath"/>, as a file read is.</summary>
public class FileListTool : ToolHandler
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.FileList;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <summary>Most folders and files together listed for one location.</summary>
    internal const int MaxEntries = 200;

    /// <summary>What a result calls the SwarmUI Data directory.</summary>
    internal const string DataLocation = "data";

    /// <summary>What a result calls the folder file_write saves into.</summary>
    internal const string WrittenLocation = "file_write";

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        // The same two places file_read looks in, in the order it looks.
        List<(string Name, string Root)> locations = [(DataLocation, Path.GetFullPath("Data"))];
        if (ctx.Session?.User is not null)
        {
            locations.Add((WrittenLocation, FileWriteTool.GetSandboxRoot(ctx.Session.User)));
        }
        return Task.FromResult(List(ctx.Args["path"]?.ToString(), locations, ctx.Ct));
    }

    /// <summary>Lists the folder <paramref name="path"/> (empty for the top) in each of <paramref name="locations"/> that has it. The result is
    /// <c>{success, path, locations: [{location, folders, files: [{name, size}], truncated}]}</c>, or an error when no location has such a folder.</summary>
    internal static JObject List(string path, IReadOnlyList<(string Name, string Root)> locations, CancellationToken ct = default)
    {
        string folder = (path ?? "").Replace('\\', '/').Trim().Trim('/');
        if (folder == ".")
        {
            folder = "";
        }
        JArray found = [];
        string refusal = null;
        bool isFile = false;
        try
        {
            foreach ((string name, string root) in locations)
            {
                string full = root;
                if (folder.Length > 0)
                {
                    (string checkedPath, string consoleError, string userError) = WebServer.CheckFilePath(root, folder);
                    if (checkedPath is null)
                    {
                        Logs.Warning($"[LLMAssistant] file_list rejected path: {consoleError}");
                        refusal = userError;
                        continue;
                    }
                    full = checkedPath;
                }
                if (File.Exists(full))
                {
                    isFile = true;
                }
                else if (Directory.Exists(full))
                {
                    found.Add(ListFolder(name, new DirectoryInfo(full), ct));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
        // The top is always there to ask about, even before anything is in it.
        if (found.Count == 0 && folder.Length > 0)
        {
            string error = isFile ? $"That is a file, not a folder. Read it with file_read: {path}" : refusal ?? $"Folder not found: {path}";
            return new JObject { ["success"] = false, ["error"] = error };
        }
        return new JObject { ["success"] = true, ["path"] = folder, ["locations"] = found };
    }

    /// <summary>One location's folder: its subfolders, then its files with their sizes, each by name, at most <see cref="MaxEntries"/> together.</summary>
    private static JObject ListFolder(string location, DirectoryInfo directory, CancellationToken ct)
    {
        JArray folders = [];
        JArray files = [];
        bool truncated = false;
        foreach (DirectoryInfo sub in directory.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (folders.Count >= MaxEntries)
            {
                truncated = true;
                break;
            }
            folders.Add(sub.Name);
        }
        foreach (FileInfo file in directory.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (folders.Count + files.Count >= MaxEntries)
            {
                truncated = true;
                break;
            }
            files.Add(new JObject { ["name"] = file.Name, ["size"] = file.Length });
        }
        return new JObject { ["location"] = location, ["folders"] = folders, ["files"] = files, ["truncated"] = truncated };
    }
}
