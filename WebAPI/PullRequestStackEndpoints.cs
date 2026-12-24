using System.Text.RegularExpressions;
using System.IO;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Previews a local branch chain without using the server's GitHub credentials or publishing changes.</summary>
[API.APIClass("Code project pull request stacks.")]
public static class PullRequestStackEndpoints
{
    /// <summary>Validate an ordered local stack and prepare GitHub compare links when origin is a github.com repository.
    /// The user must push the branches and create their PRs separately.</summary>
    [API.APIDescription("Preview an ordered stack of local branches in the current Code chat workspace. Does not push or create pull requests.", "\"success\": true, \"layers\": []")]
    public static async Task<JObject> LLMAssistantPreviewPullRequestStack(Session session, string threadId, string expectedWorkspace,
        string expectedScope, string baseBranch, string[] branches)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Error("Code mode is not available.");
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError,
            requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return Error(scopeError);
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread?.Value<string>("mode") != "code" || string.IsNullOrEmpty(thread.Value<string>("projectId")))
            return Error("Open a Code project chat to preview a pull request stack.");
        Workspace workspace = WorkspaceService.ResolveForThread(session.User, thread);
        if (workspace is null) return Error("This project's workspace is unavailable. Refresh its binding.");
        return await Preview(workspace, baseBranch, branches);
    }

    /// <summary>Check local references and prepare a read-only preview in the authorized workspace.</summary>
    internal static async Task<JObject> Preview(Workspace workspace, string baseBranch, string[] branches)
    {
        (string Top, string Prefix, string Error) repo = await WorkspaceGit.RepoInfo(workspace, CancellationToken.None);
        if (repo.Error is not null) return Error(repo.Error);
        // A Git repository's branches and commit graph cover the entire repository. Access to a subfolder
        // must not implicitly reveal sibling paths' repository history or branch names.
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.Root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Top)), pathComparison))
            return Error("Stack previews require the authorized workspace to be the repository root.");
        if (branches is null || branches.Length < 1 || branches.Length > 20)
            return Error("Provide between one and twenty branches in bottom-to-top order.");
        string[] names = [baseBranch, .. branches];
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> commits = [];
        foreach (string name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name.StartsWith('-') || !seen.Add(name))
                return Error("Each local branch name must be nonempty, distinct, and at most 240 characters.");
            ProcessResult check = await WorkspaceGit.Run(workspace, ["check-ref-format", "--branch", name], CancellationToken.None, 2000);
            if (check.ExitCode != 0 || check.TimedOut || check.Truncated || check.Stdout.Trim() != name)
                return Error($"'{name}' is not a valid local branch name.");
            ProcessResult revision = await WorkspaceGit.Run(workspace, ["rev-parse", "--verify", "--end-of-options", $"refs/heads/{name}^{{commit}}"], CancellationToken.None, 2000);
            string commit = revision.Stdout.Trim();
            if (revision.ExitCode != 0 || revision.TimedOut || revision.Truncated || commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit))
                return Error($"Local branch '{name}' does not resolve to a commit.");
            commits.Add(commit);
        }
        ProcessResult remote = await WorkspaceGit.Run(workspace, ["remote", "get-url", "origin"], CancellationToken.None, 2000);
        string repositoryUrl = remote.ExitCode == 0 && !remote.Truncated ? GitHubRepository(remote.Stdout.Trim()) : null;
        JArray layers = [];
        for (int i = 1; i < names.Length; i++)
        {
            if (commits[i - 1] == commits[i]) return Error($"'{names[i]}' has no commits beyond '{names[i - 1]}'.");
            ProcessResult ancestor = await WorkspaceGit.Run(workspace, ["merge-base", "--is-ancestor", commits[i - 1], commits[i]], CancellationToken.None, 2000);
            if (ancestor.ExitCode != 0 || ancestor.TimedOut)
                return Error($"'{names[i]}' does not descend from '{names[i - 1]}'; choose branches in dependency order.");
            string compareUrl = repositoryUrl is null ? null : $"{repositoryUrl}/compare/{Uri.EscapeDataString(names[i - 1])}...{Uri.EscapeDataString(names[i])}?expand=1";
            layers.Add(new JObject { ["base"] = names[i - 1], ["head"] = names[i], ["baseCommit"] = commits[i - 1],
                ["headCommit"] = commits[i], ["compareUrl"] = compareUrl });
        }
        return new JObject { ["success"] = true, ["repositoryUrl"] = repositoryUrl, ["layers"] = layers };
    }

    /// <summary>Accept only ordinary public GitHub remote formats; never return credentials or arbitrary hosts as links.</summary>
    internal static string GitHubRepository(string remote)
    {
        Match match = Regex.Match(remote ?? "", @"^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (!match.Success || match.Groups[1].Value is "." or ".." || match.Groups[2].Value is "." or "..") return null;
        return $"https://github.com/{match.Groups[1].Value}/{match.Groups[2].Value}";
    }

    private static JObject Error(string error) => new() { ["success"] = false, ["error"] = error };
}
