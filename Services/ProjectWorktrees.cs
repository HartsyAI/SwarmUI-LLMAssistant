using System.IO;
using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Resolves worktrees attached to a project chat without adding them to the shared workspace registry.</summary>
internal static class ProjectWorktrees
{
    internal const string Field = "worktrees";
    internal const string NoPersistError = "Project worktrees cannot be created while SwarmUI is running with --no_persist.";
    internal const string NamespaceKey = "worktree_namespace_v1";

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? "")));
    internal static string Canonical(string path)
    {
        string value = PathSandbox.RealPath(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? value.ToUpperInvariant() : value;
    }
    // Keep source checkouts outside SwarmUI's served Output tree and file_write sandbox.
    // The OS account still owns these files; worktrees are not an OS security boundary.
    internal static (string Namespace, string Error) AccountNamespace(User user, bool create)
    {
        if (user?.SessionHandlerSource?.DBLock is not object dbLock || string.IsNullOrEmpty(user.UserID))
            return (null, "The worktree owner is unavailable.");
        lock (dbLock)
        {
            if (!user.MayCreateSessions) return (null, "The worktree owner is unavailable.");
            string value = user.GetGenericData(ThreadStorageService.DataName, NamespaceKey);
            if (value is null)
            {
                // LiteDB can deserialize an existing empty string as null. Ask core's own listing API
                // before deciding the record is absent, so damaged data is never replaced silently.
                if (user.ListAllGenericData(ThreadStorageService.DataName).Contains(NamespaceKey, StringComparer.OrdinalIgnoreCase))
                    return (null, "The worktree owner record is invalid.");
                if (!create) return (null, null);
                if (Program.NoPersist) return (null, NoPersistError);
                value = Guid.NewGuid().ToString("N");
                user.SaveGenericData(ThreadStorageService.DataName, NamespaceKey, value);
                if (!user.MayCreateSessions || user.GetGenericData(ThreadStorageService.DataName, NamespaceKey) != value)
                    return (null, "The worktree owner could not be saved.");
            }
            return Guid.TryParseExact(value, "N", out _) ? (value, null) : (null, "The worktree owner record is invalid.");
        }
    }

    private static (string Path, string Error) Parent(User user, bool create)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(appData) || !Path.IsPathRooted(appData)) return (null, "A private local application data folder is required for project worktrees.");
        (string ownerNamespace, string error) = AccountNamespace(user, create);
        if (ownerNamespace is null) return (null, error);
        string current = Path.GetFullPath(appData);
        try
        {
            foreach (string component in new[] { "SwarmUI", "LLMAssistant", "project-worktrees", ownerNamespace })
            {
                current = Path.Combine(current, component);
                if (Directory.Exists(current) && new DirectoryInfo(current).LinkTarget is not null)
                    return (null, "The managed worktree directory has a redirected parent.");
            }
            return (current, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, "The managed worktree directory could not be verified.");
        }
    }

    internal static (Workspace Workspace, string Error) ResolveMember(User user, JObject thread, string workspaceId)
    {
        if (thread?["projectRevision"]?.Type != JTokenType.Integer || !long.TryParse(thread["projectRevision"].ToString(), out long revision))
            return (null, "The project binding is invalid.");
        (Workspace source, string error) = ProjectStore.ResolveMember(user, thread.Value<string>("projectId"), workspaceId, revision);
        if (source is null) return (null, error);
        Workspace resolved = Resolve(user, thread, source);
        return resolved is null ? (null, "This worktree is unavailable or changed. Review the project binding.") : (resolved, null);
    }

    /// <summary>Only the owner and the original authorized project member can resolve a saved mapping.</summary>
    internal static Workspace Resolve(User user, JObject thread, Workspace source)
    {
        if (thread?[Field] is null) return source;
        if (thread[Field] is not JObject mappings || source is null) return null;
        if (mappings[source.Id] is null) return source;
        if (mappings[source.Id] is not JObject record || record.Value<string>("id") is not string id
            || !Guid.TryParseExact(id, "N", out _) || record.Value<string>("source") != Hash(Canonical(source.Root))) return null;
        (string parent, _) = Parent(user, false);
        if (parent is null) return null;
        string path = Path.Combine(parent, id);
        if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null || !File.Exists(Path.Combine(path, ".git"))) return null;
        try
        {
            if (Hash(File.ReadAllText(Path.Combine(path, ".git"))) != record.Value<string>("gitFileHash")) return null;
            return new Workspace(source.Id, source.Label + " (worktree)", path, source.UserOwned, source.Incarnation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Builds a new worktree at the authorized repository root; never resets or removes a checkout.</summary>
    internal static async Task<(string Commit, string Error)> Head(Workspace checkout, CancellationToken ct)
    {
        (string top, string prefix, string error) = await WorkspaceGit.RepoInfo(checkout, ct);
        if (error is not null) return (null, error);
        if (!string.IsNullOrEmpty(prefix) || Canonical(top) != Canonical(checkout.Root))
            return (null, "A worktree requires the project member to be the repository root.");
        ProcessResult head = await WorkspaceGit.Run(checkout, ["rev-parse", "--verify", "HEAD^{commit}"], ct, 8000);
        string commit = head.Stdout.Trim();
        if (head.StartError is not null || head.ExitCode != 0 || head.TimedOut || head.Cancelled || head.Truncated
            || commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit))
            return (null, "The repository must have a committed HEAD before creating a worktree.");
        return (commit, null);
    }

    internal static async Task<(JObject Record, string Error)> Create(User user, Workspace source, CancellationToken ct, Workspace checkout = null, string expectedCommit = null, Func<bool> authorize = null)
    {
        if (Program.NoPersist) return (null, NoPersistError);
        checkout ??= source;
        (string commit, string error) = await Head(checkout, ct);
        if (error is not null) return (null, error);
        if (expectedCommit is not null && commit != expectedCommit)
            return (null, "The repository HEAD changed after approval. Review and approve the new base before trying again.");
        bool Authorized() => !Program.NoPersist && user is not null && user.MayCreateSessions
            && user.HasPermission(LLMAssistantAPI.PermCodeMode) && user.HasPermission(LLMAssistantAPI.PermToolShellExec)
            && (authorize is null || authorize());
        // Head is a Git subprocess and may wait. Never create a directory or invoke checkout on
        // a permission grant that was revoked while it ran.
        if (!Authorized()) return (null, "Permission was revoked before creating the worktree.");
        (string parent, string ownerError) = Parent(user, true);
        if (parent is null) return (null, ownerError ?? "The worktree owner is unavailable.");
        string id = Guid.NewGuid().ToString("N"), branch = "llm/" + id, path = Path.Combine(parent, id);
        if (!Authorized()) return (null, "Permission was revoked before creating the worktree.");
        Directory.CreateDirectory(parent);
        if (!Authorized()) return (null, "Permission was revoked before checkout. The worktree directory was left intact.");
        ProcessResult created = await WorkspaceGit.Run(checkout, ["worktree", "add", "-b", branch, path, commit], ct, 8000);
        if (created.StartError is not null || created.ExitCode != 0 || created.TimedOut || created.Cancelled || created.Truncated)
            return (null, "Git could not create the worktree. Any partial Git state has been left intact for inspection: " + WorkspaceGit.FirstLine(created.Stderr));
        string gitFile;
        try { gitFile = File.ReadAllText(Path.Combine(path, ".git")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (null, "The worktree was created but could not be verified. Its files were left intact."); }
        return (new JObject { ["id"] = id, ["branch"] = branch, ["baseCommit"] = commit, ["source"] = Hash(Canonical(source.Root)), ["gitFileHash"] = Hash(gitFile) }, null);
    }

    /// <summary>Discover this user's managed directories recorded by the authorized repository. This never removes, rebinds or modifies them.</summary>
    internal static async Task<(JArray Worktrees, string Error)> ListManaged(User user, Workspace source, CancellationToken ct)
    {
        (string top, string prefix, string infoError) = await WorkspaceGit.RepoInfo(source, ct);
        if (infoError is not null) return (null, infoError);
        if (!string.IsNullOrEmpty(prefix) || Canonical(top) != Canonical(source.Root))
            return (null, "Worktree discovery requires the project member to be the repository root.");
        ProcessResult result = await WorkspaceGit.Run(source, ["worktree", "list", "--porcelain", "-z"], ct);
        if (result.StartError is not null || result.ExitCode != 0 || result.TimedOut || result.Cancelled || result.Truncated)
            return (null, "Git could not list every worktree. No files were changed.");
        (string ownerParent, string ownerError) = Parent(user, false);
        if (ownerError is not null) return (null, ownerError);
        if (ownerParent is null) return (new JArray(), null);
        string parent = Canonical(ownerParent);
        JArray found = [];
        foreach (string entry in result.Stdout.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            string path = null, branch = null, head = null;
            bool locked = false;
            foreach (string field in entry.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (field.StartsWith("worktree ", StringComparison.Ordinal)) path = field[9..];
                else if (field.StartsWith("branch refs/heads/", StringComparison.Ordinal)) branch = field[18..];
                else if (field.StartsWith("HEAD ", StringComparison.Ordinal)) head = field[5..];
                else if (field == "locked" || field.StartsWith("locked ", StringComparison.Ordinal)) locked = true;
            }
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) continue;
            string id = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (!Guid.TryParseExact(id, "N", out _) || new DirectoryInfo(path).LinkTarget is not null
                || Canonical(Path.GetDirectoryName(path)) != parent || !File.Exists(Path.Combine(path, ".git"))) continue;
            if (head is null || head.Length is not (40 or 64) || !head.All(Uri.IsHexDigit)) continue;
            found.Add(new JObject { ["id"] = id, ["path"] = Path.GetFullPath(path), ["branch"] = branch, ["head"] = head, ["locked"] = locked });
        }
        return (found, null);
    }
}
