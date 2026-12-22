using System.Text;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>code_git: git in the chat's workspace. Read actions (<c>status</c>, <c>diff</c>, <c>log</c>, <c>show</c>) run freely where reads do;
/// <c>commit</c> and <c>branch</c> always ask the user first, in every approval mode, because they change the repository. There is no push,
/// fetch, pull, reset or force anywhere in this tool.</summary>
public sealed class CodeGitTool : CodeToolBase
{
    /// <summary>The actions that only read.</summary>
    public static readonly string[] ReadActions = ["status", "diff", "log", "show"];

    /// <summary>The actions that change the repository (or where HEAD points).</summary>
    public static readonly string[] WriteActions = ["commit", "branch"];

    /// <summary>All the actions.</summary>
    public static readonly string[] Actions = [.. ReadActions, .. WriteActions];

    /// <summary>The most commits <c>log</c> returns, and the most output one git command keeps.</summary>
    public const int DefaultLogLimit = 10, MaxLogLimit = 50, MaxOutputChars = 30_000;

    /// <summary>The longest commit message accepted.</summary>
    public const int MaxMessageChars = 2_000;

    /// <summary>How long a call may run (commit hooks can be slow).</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(300);

    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.CodeGit;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override ToolRisk RiskForCall(JObject toolDef, JObject args)
    {
        string action = args?["action"]?.ToString() ?? "";
        if (action == "commit")
        {
            return ToolRisk.Write;
        }
        // Listing branches reads; creating, switching or deleting one writes.
        if (action == "branch" && (args?["name"]?.ToString() is { Length: > 0 } || args?["delete"]?.Value<bool>() == true))
        {
            return ToolRisk.Write;
        }
        return ToolRisk.Read;
    }

    /// <inheritdoc/>
    public override TimeSpan TimeoutFor(JObject toolDef) => CallTimeout;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        Workspace workspace = GetWorkspace(ctx, out JObject failure);
        if (workspace is null)
        {
            return failure;
        }
        return await Run(workspace, ctx.Args, ctx.Ct);
    }

    /// <summary>Does the work in <paramref name="workspace"/>; separate from <see cref="Execute"/> so it can be run without a session.</summary>
    internal static async Task<JObject> Run(Workspace workspace, JObject args, CancellationToken ct)
    {
        string action = args["action"]?.ToString() ?? "";
        if (!Actions.Contains(action))
        {
            return Fail($"action is required: one of {string.Join(", ", Actions)}.");
        }
        (string repoTop, string repoPrefix, string repoError) = await WorkspaceGit.RepoInfo(workspace, ct);
        if (repoError is not null)
        {
            return Fail(repoError);
        }
        return action switch
        {
            "status" => await Status(workspace, args, repoTop, repoPrefix, ct),
            "diff" => await Diff(workspace, args, ct),
            "log" => await Log(workspace, args, ct),
            "show" => await Show(workspace, args, ct),
            "commit" => await Commit(workspace, args, ct),
            _ => await Branch(workspace, args, ct),
        };
    }

    /// <summary>The path a path argument names, normalized to the workspace-relative <c>/</c> form git wants, or null when none was given.
    /// A path that leaves the workspace is a failure.</summary>
    private static bool TryPathArg(Workspace workspace, JObject args, out string path, out JObject failure)
    {
        failure = null;
        path = args["path"]?.ToString();
        if (string.IsNullOrWhiteSpace(path))
        {
            path = null;
            return true;
        }
        if (!PathSandbox.TryResolve(workspace.Root, path, out string full, out string error))
        {
            failure = Fail(error);
            return false;
        }
        path = PathSandbox.Relative(workspace.Root, full);
        return true;
    }

    /// <summary>Runs a git command and shapes the usual process result; a git that cannot start or a repo error is a failure result.</summary>
    private static async Task<JObject> Git(Workspace workspace, IReadOnlyList<string> arguments, CancellationToken ct, int maxChars = MaxOutputChars)
    {
        ProcessResult result = await WorkspaceGit.Run(workspace, arguments, ct, maxChars);
        if (result.StartError is not null)
        {
            return Fail($"git could not be run: {result.StartError}");
        }
        return new JObject
        {
            ["success"] = result.ExitCode == 0,
            ["exitCode"] = result.ExitCode,
            ["stdout"] = result.Stdout,
            ["stderr"] = result.Stderr,
            ["timedOut"] = result.TimedOut,
            ["truncated"] = result.Truncated,
            ["error"] = result.ExitCode == 0 ? null : WorkspaceGit.FirstLine(result.Stderr),
        };
    }

    /// <summary><c>status</c>: the branch and every file that differs from HEAD, workspace-relative.</summary>
    private static async Task<JObject> Status(Workspace workspace, JObject args, string repoTop, string repoPrefix, CancellationToken ct)
    {
        if (!TryPathArg(workspace, args, out string requested, out JObject failure))
        {
            return failure;
        }
        (List<WorkspaceGit.Entry> entries, bool truncated, string error) = await WorkspaceGit.StatusAsync(workspace, ct, requested);
        if (error is not null)
        {
            return Fail(error);
        }
        JObject counts = new() { ["created"] = 0, ["modified"] = 0, ["deleted"] = 0 };
        JArray files = [];
        foreach (WorkspaceGit.Entry entry in entries)
        {
            counts[entry.Status] = counts[entry.Status]!.Value<int>() + 1;
            files.Add(new JObject { ["path"] = entry.Path, ["status"] = entry.Status });
        }
        JObject result = await Git(workspace, ["branch", "--show-current"], ct, maxChars: 4_000);
        string branch = result["stdout"]?.ToString();
        if (string.IsNullOrEmpty(branch))
        {
            // Detached HEAD: rev-parse says so plainly.
            JObject head = await Git(workspace, ["rev-parse", "--abbrev-ref", "HEAD"], ct, maxChars: 4_000);
            branch = head["stdout"]?.ToString();
        }
        return new JObject
        {
            ["success"] = true,
            ["branch"] = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
            ["repositoryRoot"] = repoTop,
            ["workspacePrefix"] = repoPrefix,
            ["warning"] = repoPrefix.Length == 0 ? null : "This workspace is inside an ancestor repository. The branch, commits, and remotes belong to that repository, not an independent workspace repository. Verify the repository root before changing Git state or publishing.",
            ["files"] = files,
            ["count"] = entries.Count,
            ["counts"] = counts,
            ["truncated"] = truncated,
        };
    }

    /// <summary><c>diff</c>: what differs from HEAD (or the staged changes with <c>staged</c>), as a unified diff, capped.</summary>
    private static async Task<JObject> Diff(Workspace workspace, JObject args, CancellationToken ct)
    {
        if (!TryPathArg(workspace, args, out string path, out JObject failure))
        {
            return failure;
        }
        List<string> gitArgs = args["staged"]?.Value<bool>() == true ? ["diff", "--cached"] : ["diff", "HEAD"];
        gitArgs.Add("--");
        if (path is not null)
        {
            gitArgs.Add(path);
        }
        else
        {
            gitArgs.Add(".");
        }
        return await Git(workspace, gitArgs, ct);
    }

    /// <summary><c>log</c>: recent commits, newest first, as hash, date and subject.</summary>
    private static async Task<JObject> Log(Workspace workspace, JObject args, CancellationToken ct)
    {
        int limit = Math.Clamp(args["limit"]?.Value<int?>() ?? DefaultLogLimit, 1, MaxLogLimit);
        if (!TryPathArg(workspace, args, out string path, out JObject pathFailure))
        {
            return pathFailure;
        }
        List<string> gitArgs = ["log", $"--format=%h%x1f%ad%x1f%s", "--date=short", "-n", limit.ToString()];
        string reference = args["ref"]?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(reference))
        {
            if (reference.StartsWith('-'))
            {
                return Fail("ref cannot start with '-'.");
            }
            gitArgs.Add(reference);
        }
        gitArgs.Add("--");
        gitArgs.Add(path ?? ".");
        JObject result = await Git(workspace, gitArgs, ct);
        if (result["success"]?.Value<bool>() != true)
        {
            return result;
        }
        JArray commits = [];
        foreach (string line in (result["stdout"]?.ToString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\x1f');
            if (parts.Length >= 3)
            {
                commits.Add(new JObject { ["hash"] = parts[0], ["date"] = parts[1], ["subject"] = parts[2] });
            }
        }
        result["commits"] = commits;
        return result;
    }

    /// <summary><c>show</c>: one commit (default HEAD) with its diff, capped; <c>path</c> narrows it to one file.</summary>
    private static async Task<JObject> Show(Workspace workspace, JObject args, CancellationToken ct)
    {
        if (!TryPathArg(workspace, args, out string path, out JObject failure))
        {
            return failure;
        }
        string reference = args["ref"]?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(reference) && reference.StartsWith('-'))
        {
            return Fail("ref cannot start with '-'.");
        }
        string revision = string.IsNullOrEmpty(reference) ? "HEAD" : reference;
        if (revision.Contains(':'))
        {
            return Fail("ref must name a commit, not a path.");
        }
        // Resolve once and pass only the verified commit ID. A blob or tree would bypass show's path filter.
        JObject resolved = await Git(workspace, ["rev-parse", "--verify", "--end-of-options", revision + "^{commit}"], ct);
        string commit = resolved["stdout"]?.ToString().Trim();
        if (resolved.Value<bool>("success") != true || commit is null || commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit))
        {
            return Fail("ref must resolve to one commit.");
        }
        List<string> gitArgs = ["show", "--format=medium", commit];
        gitArgs.Add("--");
        gitArgs.Add(path ?? ".");
        return await Git(workspace, gitArgs, ct);
    }

    /// <summary><c>commit</c>: stages the named paths (or everything under the workspace) and commits with the message.
    /// Never pushes, and hooks run as they would for the user.</summary>
    private static async Task<JObject> Commit(Workspace workspace, JObject args, CancellationToken ct)
    {
        string message = args["message"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(message))
        {
            return Fail("message is required: what the commit is for.");
        }
        if (message.Length > MaxMessageChars)
        {
            return Fail($"The message is too long (over {MaxMessageChars} characters).");
        }
        JArray paths = args["paths"] as JArray;
        List<string> stage = [];
        if (paths is { Count: > 0 })
        {
            foreach (JToken token in paths)
            {
                string requested = token.ToString();
                if (!PathSandbox.TryResolve(workspace.Root, requested, out string full, out string error))
                {
                    return Fail(error);
                }
                string relative = PathSandbox.Relative(workspace.Root, full);
                if (relative.Split('/').Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                {
                    return Fail("Files inside .git are not committed by this tool.");
                }
                stage.Add(relative);
            }
        }
        List<string> addArgs = ["add", "-A", "--"];
        addArgs.AddRange(stage.Count > 0 ? stage : ["."]);
        JObject staged = await Git(workspace, addArgs, ct);
        if (staged["success"]?.Value<bool>() != true)
        {
            return staged;
        }
        // The pathspec keeps the commit to what was just staged: anything else in the index (staged before this call,
        // possibly outside the workspace) stays staged and uncommitted.
        List<string> commitArgs = ["commit", "-m", message, "--"];
        commitArgs.AddRange(stage.Count > 0 ? stage : ["."]);
        JObject committed = await Git(workspace, commitArgs, ct);
        committed["staged"] = new JArray(stage);
        return committed;
    }

    /// <summary><c>branch</c>: with no arguments lists the branches; with <c>name</c> creates and switches to it (or switches to it when it exists);
    /// with <c>name</c> and <c>delete</c> deletes it (git's safe delete, which refuses an unmerged branch).</summary>
    private static async Task<JObject> Branch(Workspace workspace, JObject args, CancellationToken ct)
    {
        string name = args["name"]?.ToString()?.Trim();
        bool delete = args["delete"]?.Value<bool>() == true;
        if (string.IsNullOrEmpty(name))
        {
            if (delete)
            {
                return Fail("delete needs the branch's name.");
            }
            JObject current = await Git(workspace, ["branch", "--show-current"], ct, maxChars: 4_000);
            JObject list = await Git(workspace, ["branch", "--format=%(refname:short)%09%(HEAD)"], ct);
            if (list["success"]?.Value<bool>() != true)
            {
                return list;
            }
            JArray branches = [];
            foreach (string line in (list["stdout"]?.ToString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t');
                if (parts.Length == 2)
                {
                    branches.Add(new JObject { ["name"] = parts[0].TrimStart('*', ' '), ["current"] = parts[1] == "*" });
                }
            }
            return new JObject { ["success"] = true, ["current"] = current["stdout"]?.ToString().Trim(), ["branches"] = branches };
        }
        if (name.StartsWith('-') || name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '/' or '.')))
        {
            return Fail("The branch name has characters git does not allow.");
        }
        if (delete)
        {
            return await Git(workspace, ["branch", "-d", name], ct);
        }
        JObject created = await Git(workspace, ["switch", "-c", name], ct);
        if (created["success"]?.Value<bool>() == true)
        {
            return created;
        }
        // The branch exists already: switch to it instead of failing.
        JObject switched = await Git(workspace, ["switch", name], ct);
        switched["created"] = false;
        switched["note"] = $"'{name}' already existed; switched to it.";
        return switched;
    }
}
