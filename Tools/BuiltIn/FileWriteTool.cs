using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;
using Hartsy.Extensions.LLMAssistant.Services;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>Built-in tool: write a text file into the calling user's per-user sandbox under
/// <c>{user.OutputDirectory}/llm_assistant/</c>. The path lives inside SwarmUI's <c>/Output/</c>
/// route, which already enforces per-user authorization via <c>WebServer.ViewOutput</c>.
/// <para>The extension whitelist is the safe default set unioned with any extras the user has
/// added via the tool's per-user config (<c>extraExtensions</c>).</para></summary>
public class FileWriteTool : ToolHandler
{
    public override string HandlerId => ToolConstants.FileWrite;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Write;

    public const string ConfigExtraExtensions = "extraExtensions";

    /// <summary>Subdirectory of the user's output folder where this tool writes.</summary>
    public const string SandboxSubdir = "llm_assistant";

    /// <summary>Always-allowed extensions. Tuned to safe text/data formats; the user can extend
    /// this set per-account via tool config but cannot remove these.</summary>
    private static readonly HashSet<string> DefaultExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".json", ".txt", ".yaml", ".yml", ".csv", ".log"
    };

    /// <summary>Returns the absolute filesystem root of the calling user's sandbox.
    /// Used by both this tool's writes and the orphan-file GC sweep.</summary>
    public static string GetSandboxRoot(User user)
    {
        return Path.GetFullPath(Path.Combine(user.OutputDirectory, SandboxSubdir));
    }

    /// <summary>Resolves a path a model gave, relative to the assistant folder <paramref name="root"/>, for the file tools: a leading slash is taken as the folder itself, and nothing outside it is given.</summary>
    internal static bool TryResolveInSandbox(string root, string path, IReadOnlyList<string> blocked, out string fullPath, out string error)
    {
        bool resolved = PathSandbox.TryResolve(root, (path ?? "").Trim().TrimStart('/', '\\'), blocked, out fullPath, out error);
        error = error?.Replace("the workspace", "the assistant folder");
        return resolved;
    }

    /// <summary>The path file_write acts on for what a model asked: the characters core strips from a file address are dropped, so the saved file's link works. Null when it names no file.</summary>
    internal static string CleanPath(string path)
    {
        string clean = Utilities.FilePathForbidden.TrimToNonMatches(path.Replace('\\', '/').Replace("%20", " ")).Trim();
        return clean.Length == 0 || clean.EndsWith('/') || clean == "." || clean.EndsWith("/.", StringComparison.Ordinal) ? null : clean;
    }

    /// <summary>Why file_write may not write the file at <paramref name="relative"/> (its resolved place in the assistant folder), or null when it may: a type that is not allowed, the folder the code
    /// tools' undo records are kept in, or anything of git's, where a hook is a way to run a program.</summary>
    internal static string RefusedWrite(string relative, HashSet<string> allowed)
    {
        string[] parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "path must name a file.";
        }
        if (parts[0].Equals(ReservedFolder, StringComparison.OrdinalIgnoreCase))
        {
            return $"The '{ReservedFolder}' folder holds the extension's own records and cannot be written to.";
        }
        if (parts.Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            return "Nothing inside a .git folder can be written.";
        }
        string ext = Path.GetExtension(relative);
        return string.IsNullOrEmpty(ext) || allowed.Contains(ext) ? null
            : $"Disallowed file extension: {ext}. Allowed: {string.Join(", ", allowed.OrderBy(e => e))}. To enable additional extensions, edit the file_write tool's config in LLM Assistant settings.";
    }

    /// <summary>The folder of the assistant folder that holds the code tools' undo records (see <see cref="ChangeJournalService"/>).</summary>
    internal const string ReservedFolder = "changes";

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        JObject args = ctx.Args;
        Session session = ctx.Session;
        CancellationToken ct = ctx.Ct;
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "file_write requires an authenticated user." };
        }
        string path = args["path"]?.ToString();
        string content = args["content"]?.ToString();
        bool overwrite = args["overwrite"]?.Value<bool>() ?? false;

        if (string.IsNullOrWhiteSpace(path))
        {
            return new JObject { ["success"] = false, ["error"] = "path is required" };
        }
        if (content is null)
        {
            return new JObject { ["success"] = false, ["error"] = "content is required" };
        }
        path = CleanPath(path);
        if (path is null)
        {
            return new JObject { ["success"] = false, ["error"] = "path must name a file, not end in a folder." };
        }
        // Reject generic placeholder names so the LLM is forced to pick a meaningful one.
        // The tool result loops back as a user message, so the LLM sees this and retries.
        if (IsPlaceholderName(path))
        {
            return new JObject
            {
                ["success"] = false,
                ["error"] = "Filename looks like a placeholder. Pick a short, descriptive name based on the file's actual content (eg 'pizza-recipe.md' instead of 'untitled.md'). The user sees this name in their asset list."
            };
        }
        if (content.Length > 1024 * 1024)
        {
            return new JObject { ["success"] = false, ["error"] = "content is too large (max 1MB)" };
        }
        try
        {
            string sandboxRoot = GetSandboxRoot(session.User);
            Directory.CreateDirectory(sandboxRoot);
            if (!TryResolveInSandbox(sandboxRoot, path, PathSandbox.BlockedPaths(sandboxRoot), out string resolved, out string pathError))
            {
                Logs.Warning($"[LLMAssistant] file_write rejected path '{path}': {pathError}");
                return new JObject { ["success"] = false, ["error"] = pathError };
            }
            string relative = PathSandbox.Relative(PathSandbox.RealPath(sandboxRoot), resolved);
            // Judged on the file that will really be written, not on the text that asked for it.
            if (RefusedWrite(relative, ResolveAllowedExtensions(session, ctx.AssistantId)) is string refusal)
            {
                return new JObject { ["success"] = false, ["error"] = refusal };
            }
            // Written, and addressed, under the folder as it is configured: the output folder may itself be a link, which the resolved path has followed.
            string fullPath = Path.GetFullPath(Path.Combine(sandboxRoot, relative));
            using IDisposable mutation = await FileMutationLocks.AcquireAsync(resolved, ct);
            string parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }
            if (File.Exists(fullPath) && !overwrite)
            {
                return new JObject
                {
                    ["success"] = false,
                    ["error"] = "File already exists. Set overwrite=true to replace it.",
                    ["path"] = relative
                };
            }
            await File.WriteAllTextAsync(fullPath, content, System.Text.Encoding.UTF8, ct);
            // Served through the /View/{user}/{rest} route (per-user auth enforced there) — see OutputUrls.
            string url = Services.OutputUrls.ForFullPath(fullPath);
            return new JObject
            {
                ["success"] = true,
                ["path"] = relative,
                ["fullPath"] = fullPath,
                ["url"] = url,
                ["bytesWritten"] = System.Text.Encoding.UTF8.GetByteCount(content)
            };
        }
        catch (Exception ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Common placeholder filenames the LLM tends to fall back to when it doesn't bother
    /// thinking of a real name. Match the bare stem (no extension, no folder, optional trailing
    /// digits/separators like "untitled-1" or "file_2"). Reject so the LLM retries with a real name.</summary>
    private static readonly HashSet<string> PlaceholderStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "untitled", "noname", "newfile", "file", "output", "result", "data", "document", "doc", "test", "temp", "tmp"
    };

    private static bool IsPlaceholderName(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path ?? "") ?? "";
        // Strip a trailing "-N" / "_N" / " N" counter so "untitled-1" / "file_2" are caught too.
        string normalized = System.Text.RegularExpressions.Regex.Replace(stem, @"[\s_\-]\d+$", "").Trim();
        return PlaceholderStems.Contains(normalized);
    }

    /// <summary>Returns the effective allowed-extension set: defaults ∪ the user's configured extras
    /// ∪ the assistant's configured extras. Each user-supplied entry is normalized to a leading
    /// dot and lowercased; empty entries are skipped.</summary>
    private static HashSet<string> ResolveAllowedExtensions(Session session, string assistantId)
    {
        HashSet<string> allowed = new(DefaultExtensions, StringComparer.OrdinalIgnoreCase);
        if (session?.User is null)
        {
            return allowed;
        }
        if (ToolConfigService.GetConfig(ToolConstants.FileWrite, session.User, assistantId)[ConfigExtraExtensions] is JArray extras)
        {
            foreach (JToken t in extras)
            {
                string raw = t?.ToString()?.Trim();
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }
                allowed.Add(raw.StartsWith('.') ? raw : "." + raw);
            }
        }
        return allowed;
    }
}
