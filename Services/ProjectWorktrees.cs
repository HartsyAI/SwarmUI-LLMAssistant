using System.IO;
using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Resolves worktrees attached to a project chat without adding them to the shared workspace registry.</summary>
internal static class ProjectWorktrees
{
    internal const string Field = "worktrees";
    internal const string NoPersistError = "Project worktrees cannot be created while SwarmUI is running with --no_persist.";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? "")));
    private static string Canonical(string path)
    {
        string value = PathSandbox.RealPath(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? value.ToUpperInvariant() : value;
    }
    // Keep source checkouts outside SwarmUI's served Output tree and file_write sandbox.
    // The OS account still owns these files; worktrees are not an OS security boundary.
    private static string Parent(User user)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(appData) || !Path.IsPathRooted(appData)) throw new InvalidOperationException("A private local application data folder is required for project worktrees.");
        return Path.Combine(appData, "SwarmUI", "LLMAssistant", "project-worktrees", Hash(user.UserID));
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
        string path = Path.Combine(Parent(user), id);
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

    internal static async Task<(JObject Record, string Error)> Create(User user, Workspace source, CancellationToken ct, Workspace checkout = null, string expectedCommit = null)
    {
        if (Program.NoPersist) return (null, NoPersistError);
        checkout ??= source;
        (string commit, string error) = await Head(checkout, ct);
        if (error is not null) return (null, error);
        if (expectedCommit is not null && commit != expectedCommit)
            return (null, "The repository HEAD changed after approval. Review and approve the new base before trying again.");
        string id = Guid.NewGuid().ToString("N"), branch = "llm/" + id, parent = Parent(user), path = Path.Combine(parent, id);
        Directory.CreateDirectory(parent);
        ProcessResult created = await WorkspaceGit.Run(checkout, ["worktree", "add", "-b", branch, path, commit], ct, 8000);
        if (created.StartError is not null || created.ExitCode != 0 || created.TimedOut || created.Cancelled || created.Truncated)
            return (null, "Git could not create the worktree. Any partial Git state has been left intact for inspection: " + WorkspaceGit.FirstLine(created.Stderr));
        string gitFile;
        try { gitFile = File.ReadAllText(Path.Combine(path, ".git")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (null, "The worktree was created but could not be verified. Its files were left intact."); }
        return (new JObject { ["id"] = id, ["branch"] = branch, ["baseCommit"] = commit, ["source"] = Hash(Canonical(source.Root)), ["gitFileHash"] = Hash(gitFile) }, null);
    }
}
