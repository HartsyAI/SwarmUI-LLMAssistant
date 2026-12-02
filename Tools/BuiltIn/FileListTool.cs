using System.IO;
using Newtonsoft.Json.Linq;
using Hartsy.Extensions.LLMAssistant.Services;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>Built-in tool: list one folder of the calling user's assistant folder (<see cref="FileWriteTool.GetSandboxRoot"/>), so a model can find a file's path before it reads it. Nothing outside
/// that folder is listed.</summary>
public class FileListTool : ToolHandler
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.FileList;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <summary>Most folders and files together in one listing.</summary>
    internal const int MaxEntries = 200;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        if (ctx.Session?.User is null)
        {
            return Task.FromResult(Fail("file_list requires an authenticated user."));
        }
        return Task.FromResult(List(FileWriteTool.GetSandboxRoot(ctx.Session.User), ctx.Args["path"]?.ToString(), PathSandbox.BlockedPaths(FileWriteTool.GetSandboxRoot(ctx.Session.User)), ctx.Ct));
    }

    /// <summary>Lists the folder <paramref name="path"/> (empty for the top) inside <paramref name="root"/>. The result is <c>{success, path, folders, files: [{name, size}], truncated}</c>: subfolders,
    /// then files, each by name, at most <see cref="MaxEntries"/> together.</summary>
    internal static JObject List(string root, string path, IReadOnlyList<string> blocked, CancellationToken ct = default)
    {
        string folder = (path ?? "").Replace('\\', '/').Trim().Trim('/');
        if (folder == ".")
        {
            folder = "";
        }
        try
        {
            if (!FileWriteTool.TryResolveInSandbox(root, folder, blocked, out string full, out string error))
            {
                return Fail(error);
            }
            if (File.Exists(full))
            {
                return Fail($"That is a file, not a folder. Read it with file_read: {path}");
            }
            JArray folders = [];
            JArray files = [];
            bool truncated = false;
            if (Directory.Exists(full))
            {
                DirectoryInfo directory = new(full);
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
                    // A link's size is its target's, which may lie outside the folder: none is given for one.
                    files.Add(new JObject { ["name"] = file.Name, ["size"] = file.LinkTarget is null ? file.Length : 0 });
                }
            }
            // The top is always there to ask about, even before anything is in it.
            else if (folder.Length > 0)
            {
                return Fail($"Folder not found: {path}");
            }
            return new JObject { ["success"] = true, ["path"] = folder, ["folders"] = folders, ["files"] = files, ["truncated"] = truncated };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>A failed result.</summary>
    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };
}
