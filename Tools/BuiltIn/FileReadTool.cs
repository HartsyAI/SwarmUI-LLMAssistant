using System.IO;
using Newtonsoft.Json.Linq;
using Hartsy.Extensions.LLMAssistant.Services;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>Built-in tool: read a text file from the calling user's assistant folder (<see cref="FileWriteTool.GetSandboxRoot"/>, where file_write saves). Nothing outside that folder can be read.</summary>
public class FileReadTool : ToolHandler
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.FileRead;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        if (ctx.Session?.User is null)
        {
            return Fail("file_read requires an authenticated user.");
        }
        string path = ctx.Args["path"]?.ToString();
        if (string.IsNullOrWhiteSpace(path))
        {
            return Fail("path is required");
        }
        int maxBytes = ctx.Args["maxBytes"]?.Value<int>() ?? 65536;
        if (maxBytes <= 0 || maxBytes > 1024 * 1024)
        {
            maxBytes = 65536;
        }
        return await ReadAsync(FileWriteTool.GetSandboxRoot(ctx.Session.User), path, maxBytes, PathSandbox.BlockedPaths(FileWriteTool.GetSandboxRoot(ctx.Session.User)), ctx.Ct);
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of the file <paramref name="path"/> names inside <paramref name="root"/>.</summary>
    internal static async Task<JObject> ReadAsync(string root, string path, int maxBytes, IReadOnlyList<string> blocked, CancellationToken ct)
    {
        try
        {
            if (!FileWriteTool.TryResolveInSandbox(root, path, blocked, out string fullPath, out string error))
            {
                return Fail(error);
            }
            if (Directory.Exists(fullPath))
            {
                return Fail($"That is a folder, not a file. List it with file_list: {path}");
            }
            if (!File.Exists(fullPath))
            {
                return Fail($"File not found: {path}");
            }
            FileInfo info = new(fullPath);
            int bytesToRead = (int)Math.Min(maxBytes, info.Length);
            byte[] buffer = new byte[bytesToRead];
            await using (FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    int read = await fs.ReadAsync(buffer.AsMemory(totalRead, bytesToRead - totalRead), ct);
                    if (read == 0)
                    {
                        break;
                    }
                    totalRead += read;
                }
            }
            return new JObject
            {
                ["success"] = true,
                ["path"] = path,
                ["size"] = info.Length,
                ["bytesRead"] = bytesToRead,
                ["truncated"] = info.Length > bytesToRead,
                ["content"] = System.Text.Encoding.UTF8.GetString(buffer)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>A failed result.</summary>
    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };
}
