using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Routes for workspaces: the folders a chat's code tools work in. Using one needs <c>llm_code_mode</c>; allowing a folder outside the user's own
/// space needs <c>llm_workspace_roots</c>.</summary>
public static class WorkspaceEndpoints
{
    /// <summary>Shows the exact target roots for a workspace change without changing the chat.</summary>
    public static Task<JObject> LLMAssistantPreviewWorkspaceBinding(Session session, string threadId, string workspaceId,
        string expectedWorkspace, string expectedScope, long expectedProjectRevision = 0, bool detachProject = false, string expectedUnboundSource = null)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Code mode is not available." });
        string error;
        using IDisposable lease = detachProject && string.IsNullOrEmpty(expectedScope)
            ? WorkspaceOperationCoordinator.TryBeginUnboundProjectDetach(session.User, threadId, expectedWorkspace, expectedUnboundSource, out error)
            : WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out error, expectedScope: expectedScope, allowStaleScope: true);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null || thread.Value<string>("mode") != "code")
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This is not a Code chat." });
        string originalScope = thread.Value<string>("scopeToken");
        workspaceId = string.IsNullOrEmpty(workspaceId) ? "user:default" : workspaceId;
        string projectId = thread.Value<string>("projectId");
        bool revisionChanged = !detachProject && !string.IsNullOrEmpty(projectId)
            && (thread["projectRevision"]?.Type != JTokenType.Integer || thread.Value<long?>("projectRevision") != expectedProjectRevision);
        if (detachProject)
        {
            if (string.IsNullOrEmpty(projectId)) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This chat is not bound to a project." });
            thread.Remove("projectId");
            thread.Remove("projectRevision");
            thread.Remove(ProjectWorktrees.Field);
        }
        if (!detachProject && projectId is not null)
        {
            (Workspace target, string failure) = ProjectStore.ResolveMember(session.User, projectId, workspaceId, expectedProjectRevision);
            if (target is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = failure });
            thread["projectRevision"] = expectedProjectRevision;
        }
        else if (WorkspaceService.Resolve(session.User, workspaceId == "user:default" ? "" : workspaceId) is null)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "That workspace is not available." });
        thread["workspace"] = workspaceId;
        thread.Remove("scopeToken");
        WorkspaceScope.ForClient(session.User, thread);
        if (detachProject || originalScope != thread.Value<string>("scopeCandidate"))
        {
            (JObject allowed, string dependencyError) = SessionManager.ChangeScope(session.User, threadId, current => current);
            if (allowed is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = dependencyError });
        }
        return Task.FromResult(new JObject { ["success"] = true, ["requiresConfirmation"] = detachProject || revisionChanged || WorkspaceScope.NeedsRootConfirmation(session.User, thread),
            ["scopeCandidate"] = thread["scopeCandidate"], ["folders"] = thread["scopeCandidateFolders"] });
    }
    /// <summary>After explicit user confirmation, binds an older Code chat to its current project and workspace roots.</summary>
    public static Task<JObject> LLMAssistantBindLegacyWorkspace(Session session, string threadId, string expectedWorkspace, string expectedCandidateScope)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Code mode is not available." });
        if (string.IsNullOrEmpty(expectedWorkspace) || string.IsNullOrEmpty(expectedCandidateScope))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm the current workspace first." });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string error,
            requireCodeExpectation: false, allowStaleScope: true);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread?.Value<string>("mode") != "code" || !string.IsNullOrEmpty(thread.Value<string>("scopeToken")))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This chat is already bound or is not a Code chat." });
        string token = WorkspaceScope.Compute(session.User, thread);
        if (token is null || token != expectedCandidateScope) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "The project or workspace changed. Reopen the chat and confirm again." });
        JObject bound = ThreadStorageService.Mutate(session.User, threadId, current =>
        {
            if (!string.IsNullOrEmpty(current.Value<string>("scopeToken"))) return false;
            current["scopeToken"] = token;
            return true;
        });
        return Task.FromResult(bound is null
            ? new JObject { ["success"] = false, ["error"] = "This chat changed. Reopen it and try again." }
            : new JObject { ["success"] = true, ["thread"] = bound });
    }
    /// <summary>The workspaces the caller may use. Request: none. Returns <c>{success, workspaces[], canUseCode, canManageRoots}</c>, each workspace
    /// <c>{id, label, userOwned}</c>. An allowed folder's path is not sent (see <see cref="LLMAssistantGetWorkspaceRoots"/>).</summary>
    public static Task<JObject> LLMAssistantGetWorkspaces(Session session)
    {
        bool canUse = session.User?.HasPermission(LLMAssistantAPI.PermCodeMode) ?? false;
        bool sharedOutput = !Program.ServerSettings.Paths.AppendUserNameToOutputPath;
        JArray list = [];
        if (canUse && session.User is not null)
        {
            WorkspaceService.Create(session.User, WorkspaceService.DefaultName, out _);
            foreach (Workspace workspace in WorkspaceService.List(session.User))
            {
                list.Add(DescribeWorkspace(workspace, sharedOutput));
            }
        }
        return Task.FromResult(new JObject
        {
            ["success"] = true,
            ["workspaces"] = list,
            ["canUseCode"] = canUse,
            ["sharedOutputWorkspaces"] = sharedOutput,
            ["canManageRoots"] = session.User?.HasPermission(LLMAssistantAPI.PermWorkspaceRoots) ?? false,
        });
    }

    /// <summary>Shared output paths make even user-prefixed workspaces physically shared between accounts.</summary>
    internal static JObject DescribeWorkspace(Workspace workspace, bool sharedOutput)
    {
        bool owned = workspace.UserOwned && !sharedOutput;
        return new JObject { ["id"] = workspace.Id, ["label"] = workspace.Label, ["userOwned"] = owned, ["shared"] = !owned };
    }

    /// <summary>Makes one of the caller's own workspaces. Request: <c>{ name, template? }</c>, where <c>template</c> is one of
    /// <see cref="ProjectInstructionsScaffold.TemplateIds"/> (default <c>blank</c>). A template's starter instructions are only written into a workspace this call made,
    /// never into one that was already there. Returns <c>{success, id, instructions?}</c>, <c>instructions</c> being the file written.</summary>
    public static Task<JObject> LLMAssistantCreateWorkspace(Session session, string name, string template = "")
    {
        if (session.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Workspaces need the LLM Code Mode permission." });
        }
        string wanted = string.IsNullOrWhiteSpace(template) ? ProjectInstructionsScaffold.Blank : template.Trim().ToLowerInvariant();
        if (!ProjectInstructionsScaffold.TemplateIds.Contains(wanted))
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = $"There is no instructions template named '{template}'." });
        }
        using IDisposable rootLease = WorkspaceOperationCoordinator.TryBeginRootRead();
        if (rootLease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = WorkspaceOperationCoordinator.ChangeInProgress });
        string id = WorkspaceService.Create(session.User, name, out string error, out bool created);
        if (id is null)
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        }
        JObject reply = new() { ["success"] = true, ["id"] = id };
        if (created && wanted != ProjectInstructionsScaffold.Blank && WorkspaceService.Resolve(session.User, id) is Workspace made)
        {
            using IDisposable execution = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([ProjectWorktrees.Canonical(made.Root)], out string busyError);
            if (execution is null)
            {
                reply["warning"] = busyError;
                return Task.FromResult(reply);
            }
            string written = ProjectInstructionsScaffold.Write(made, wanted, CodeModePromptService.SharedCodeSettings(), out string scaffoldError);
            if (written is null)
            {
                reply["warning"] = scaffoldError;
            }
            else
            {
                reply["instructions"] = written;
            }
        }
        return Task.FromResult(reply);
    }

    /// <summary>Adds starter instructions to a chat's workspace. Request: <c>{ threadId, template? }</c> (default <c>swarmui</c>). Writes <c>AGENTS.md</c>, or
    /// <see cref="ProjectInstructionsService.LocalFileName"/> when the workspace already has the project's own file; never replaces a file. Returns <c>{success, path}</c>.
    /// Needs <c>llm_code_mode</c>; a user action, not a model call, so it is not approved, hooked or journalled.</summary>
    public static Task<JObject> LLMAssistantAddWorkspaceInstructions(Session session, string threadId, string template = "", string expectedWorkspace = null, string expectedScope = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = scopeError });
        using IDisposable execution = WorkspaceOperationCoordinator.TryBeginExecution(session.User, threadId, out string executionError, direct: true);
        if (execution is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = executionError });
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure);
        if (workspace is null)
        {
            return Task.FromResult(failure);
        }
        // Only the user's own folders: an admin-allowed folder is shared, and what is written there goes into every user's prompt for it.
        if (!workspace.UserOwned)
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Instructions can be added only to one of your own workspaces, not a folder an admin allowed." });
        }
        string wanted = string.IsNullOrWhiteSpace(template) ? ProjectInstructionsScaffold.SwarmUI : template.Trim().ToLowerInvariant();
        string written = ProjectInstructionsScaffold.Write(workspace, wanted, CodeModePromptService.SharedCodeSettings(), out string error);
        return Task.FromResult(written is null ? new JObject { ["success"] = false, ["error"] = error } : new JObject { ["success"] = true, ["path"] = written });
    }

    /// <summary>Picks the workspace a chat's code tools work in. Request: <c>{ threadId, workspaceId }</c>; an empty <c>workspaceId</c> goes back to the
    /// caller's default. Only a workspace the caller may use is accepted.</summary>
    public static Task<JObject> LLMAssistantSetThreadWorkspace(Session session, string threadId, string workspaceId = "", string expectedWorkspace = null, string expectedScope = null, string expectedTargetScope = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string busy,
            expectedScope: expectedScope, allowStaleScope: true);
        if (lease is null)
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = busy });
        }
        if (!string.IsNullOrEmpty(workspaceId) && (session.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode) || WorkspaceService.Resolve(session.User, workspaceId) is null))
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "That workspace is not available to you." });
        }
        JObject binding = ThreadStorageService.GetThread(session.User, threadId);
        if (binding is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Chat not found." });
        bool stale = binding.Value<string>("mode") == "code" && binding.Value<string>("scopeToken") != WorkspaceScope.Compute(session.User, binding);
        binding["workspace"] = string.IsNullOrEmpty(workspaceId) ? "user:default" : workspaceId;
        string scopeToken = WorkspaceScope.Compute(session.User, binding);
        if (binding.Value<string>("mode") == "code" && (stale || WorkspaceScope.NeedsRootConfirmation(session.User, binding)) && (scopeToken is null || scopeToken != expectedTargetScope))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm the target workspace folders before changing this chat." });
        string targetId = string.IsNullOrEmpty(workspaceId) ? "user:default" : workspaceId;
        JObject current = ThreadStorageService.GetThread(session.User, threadId);
        if ((current?.Value<string>("workspace") ?? "user:default") == targetId && current?.Value<string>("scopeToken") == scopeToken)
            return Task.FromResult(new JObject { ["success"] = true, ["workspace"] = current["workspace"], ["scopeToken"] = current["scopeToken"] });
        (JObject thread, string changeError) = SessionManager.ChangeScope(session.User, threadId,
            _ => ThreadStorageService.SetWorkspace(session.User, threadId, workspaceId, scopeToken));
        return Task.FromResult(thread is null
            ? new JObject { ["success"] = false, ["error"] = changeError }
            : new JObject { ["success"] = true, ["workspace"] = thread["workspace"], ["scopeToken"] = thread["scopeToken"] });
    }

    /// <summary>The most entries one folder listing returns.</summary>
    public const int MaxListed = 1000;

    /// <summary>Lists one folder of a chat's workspace, for the files panel. Request: <c>{ threadId, path?, search? }</c>. Search matches workspace-relative file paths. Returns
    /// <c>{success, path, entries[], truncated}</c>, each entry <c>{name, type, size}</c> with <c>type</c> <c>dir</c> or <c>file</c>, folders first. Links are left out
    /// (they could lead outside), and nothing names a host path. Needs <c>llm_code_mode</c>; not a model call, so it is not approved, hooked or audited.</summary>
    public static Task<JObject> LLMAssistantListWorkspaceFiles(Session session, string threadId, string path = "", string search = "", string expectedWorkspace = null, string expectedScope = null, string workspaceId = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = scopeError });
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure, workspaceId);
        if (workspace is null)
        {
            return Task.FromResult(failure);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            return Task.FromResult(WithWorkspace(SearchFiles(workspace, search.Trim()), workspace));
        }
        return Task.FromResult(WithWorkspace(ListFolder(workspace, path), workspace));
    }

    /// <summary>Find paths with the same sandbox, link exclusions and traversal limit as the code tools.</summary>
    internal static JObject SearchFiles(Workspace workspace, string search)
    {
        JArray entries = [];
        int visited = 0;
        foreach (string file in CodeToolBase.WalkFiles(workspace.Root, CodeGlobTool.MaxVisited, CancellationToken.None))
        {
            visited++;
            string relative = PathSandbox.Relative(workspace.Root, file);
            if (!relative.Contains(search, StringComparison.OrdinalIgnoreCase) || System.IO.Path.GetFileName(file).StartsWith(".llma-", StringComparison.Ordinal))
            {
                continue;
            }
            entries.Add(new JObject { ["name"] = relative, ["type"] = "file" });
            if (entries.Count == CodeGlobTool.MaxResults)
            {
                break;
            }
        }
        bool truncated = entries.Count == CodeGlobTool.MaxResults || visited == CodeGlobTool.MaxVisited;
        return new JObject { ["success"] = true, ["entries"] = entries, ["truncated"] = truncated };
    }

    /// <summary>The listing of one folder in <paramref name="workspace"/>; separate from the route so it can be tested without a session.</summary>
    internal static JObject ListFolder(Workspace workspace, string path)
    {
        if (!PathSandbox.TryResolve(workspace.Root, path, out string full, out string error))
        {
            return new JObject { ["success"] = false, ["error"] = error };
        }
        if (!System.IO.Directory.Exists(full))
        {
            return new JObject { ["success"] = false, ["error"] = "That folder does not exist." };
        }
        List<JObject> entries = [];
        try
        {
            foreach (string directory in System.IO.Directory.EnumerateDirectories(full))
            {
                if (new System.IO.DirectoryInfo(directory).LinkTarget is null)
                {
                    entries.Add(new JObject { ["name"] = System.IO.Path.GetFileName(directory), ["type"] = "dir", ["size"] = 0 });
                }
            }
            foreach (string file in System.IO.Directory.EnumerateFiles(full))
            {
                System.IO.FileInfo info = new(file);
                if (info.LinkTarget is null && !info.Name.StartsWith(".llma-", StringComparison.Ordinal))
                {
                    entries.Add(new JObject { ["name"] = info.Name, ["type"] = "file", ["size"] = info.Length });
                }
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return new JObject { ["success"] = false, ["error"] = "That folder cannot be read." };
        }
        List<JObject> sorted = [.. entries.OrderBy(e => e["type"]!.ToString() == "dir" ? 0 : 1).ThenBy(e => e["name"]!.ToString(), StringComparer.OrdinalIgnoreCase)];
        return new JObject
        {
            ["success"] = true,
            ["path"] = PathSandbox.Relative(workspace.Root, full),
            ["entries"] = new JArray(sorted.Take(MaxListed)),
            ["truncated"] = sorted.Count > MaxListed,
        };
    }

    /// <summary>Reads a text file of a chat's workspace for the viewer, a range of lines at a time (the same reader the model's <c>code_read</c> uses). Request:
    /// <c>{ threadId, path, offset?, limit? }</c>. Returns <c>{success, path, content, startLine, endLine, totalLines, truncated}</c>. Needs <c>llm_code_mode</c>.</summary>
    public static async Task<JObject> LLMAssistantReadWorkspaceFile(Session session, string threadId, string path, int offset = 1, int limit = 2000, string expectedWorkspace = null, string expectedScope = null, string workspaceId = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return new JObject { ["success"] = false, ["error"] = scopeError };
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure, workspaceId);
        if (workspace is null)
        {
            return failure;
        }
        return WithWorkspace(await Tools.BuiltIn.CodeReadTool.Run(workspace, new JObject { ["path"] = path, ["offset"] = offset, ["limit"] = limit }, Program.GlobalProgramCancel), workspace);
    }

    /// <summary>The files changed in the chat's workspace, in one of two views. <c>source</c> <c>session</c> (the default): what the chat's file tools
    /// changed that now differ from before, from the change journal — <c>{success, changes[]}</c>, each <c>{path, status (created | modified | deleted), added, removed,
    /// binary, large, revertable, conflict}</c>. <c>source</c> <c>head</c>: everything that differs from the repository's HEAD (the workspace must be in a git
    /// repository; the same fields plus <c>truncated</c>, and <c>revertable</c> is always false — putting a file back is git's job, not the journal's).
    /// Request: <c>{ threadId, source? }</c>. Needs <c>llm_code_mode</c>. Changes made by <c>code_bash</c> commands are not tracked in the session view.</summary>
    public static async Task<JObject> LLMAssistantListWorkspaceChanges(Session session, string threadId, string source = "session", string expectedWorkspace = null, string expectedScope = null, string workspaceId = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return new JObject { ["success"] = false, ["error"] = scopeError };
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure, workspaceId);
        if (workspace is null)
        {
            return failure;
        }
        if (source == "head")
        {
            WorkspaceGit.HeadChanges head = await WorkspaceGit.HeadChangesAsync(workspace, Program.GlobalProgramCancel);
            if (head.Error is not null)
            {
                return new JObject { ["success"] = false, ["error"] = head.Error };
            }
            return new JObject { ["success"] = true, ["workspaceId"] = workspace.Id, ["changes"] = new JArray(head.Changes.Select(c => ChangeJson(c, includeDiff: false))), ["truncated"] = head.Truncated };
        }
        string journalError = ChangeJournalService.Availability(session.User, threadId, workspace);
        if (journalError is not null)
        {
            return new JObject { ["success"] = false, ["error"] = journalError };
        }
        List<ChangeJournalService.FileChange> changes = ChangeJournalService.List(session.User, threadId, workspace);
        return new JObject { ["success"] = true, ["workspaceId"] = workspace.Id, ["changes"] = new JArray(changes.Select(ChangeJson)) };
    }

    /// <summary>One changed file with its diff: <c>{success, change}</c>, the change as in <see cref="LLMAssistantListWorkspaceChanges"/> plus <c>diff</c> (unified, drawn as coloured
    /// rows) and <c>diffTruncated</c>. Request: <c>{ threadId, path, source? }</c>. Needs <c>llm_code_mode</c>.</summary>
    public static async Task<JObject> LLMAssistantGetWorkspaceChange(Session session, string threadId, string path, string source = "session", string expectedWorkspace = null, string expectedScope = null, string workspaceId = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return new JObject { ["success"] = false, ["error"] = scopeError };
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure, workspaceId);
        if (workspace is null)
        {
            return failure;
        }
        if (source == "head")
        {
            WorkspaceGit.HeadChanges head = await WorkspaceGit.HeadChangesAsync(workspace, Program.GlobalProgramCancel, withDiff: true, onlyPath: path ?? "");
            if (head.Error is not null)
            {
                return new JObject { ["success"] = false, ["error"] = head.Error };
            }
            ChangeJournalService.FileChange change = head.Changes.FirstOrDefault();
            return change is null
                ? new JObject { ["success"] = false, ["error"] = "That file has no change to show." }
                : new JObject { ["success"] = true, ["workspaceId"] = workspace.Id, ["change"] = ChangeJson(change, includeDiff: true) };
        }
        string journalError = ChangeJournalService.Availability(session.User, threadId, workspace);
        if (journalError is not null)
        {
            return new JObject { ["success"] = false, ["error"] = journalError };
        }
        ChangeJournalService.FileChange journal = ChangeJournalService.List(session.User, threadId, workspace, withDiff: true, onlyPath: path ?? "").FirstOrDefault();
        return journal is null
            ? new JObject { ["success"] = false, ["error"] = "That file has no change to show (it may have been put back already)." }
            : new JObject { ["success"] = true, ["workspaceId"] = workspace.Id, ["change"] = ChangeJson(journal, includeDiff: true) };
    }

    /// <summary>Puts a changed file back as it was before the chat's file tools touched it (a file the assistant created is deleted). Request: <c>{ threadId, path?, force? }</c>;
    /// with no <c>path</c> every changed file is put back. A file that changed since the assistant last wrote it (by the user, or by a command) is left alone unless <c>force</c>
    /// is true, and reported under <c>conflicts</c>. Returns <c>{success, reverted[], conflicts[], failed[]}</c>. Needs <c>llm_code_mode</c>.</summary>
    public static Task<JObject> LLMAssistantRevertWorkspaceChange(Session session, string threadId, string path = "", bool force = false, string expectedWorkspace = null, string expectedScope = null, string workspaceId = null)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, expectedWorkspace, out string scopeError, requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = scopeError });
        using IDisposable execution = WorkspaceOperationCoordinator.TryBeginExecution(session.User, threadId, out string executionError, direct: true);
        if (execution is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = executionError });
        Workspace workspace = WorkspaceFor(session, threadId, out JObject failure, workspaceId);
        if (workspace is null)
        {
            return Task.FromResult(failure);
        }
        ChangeJournalService.RevertResult result = ChangeJournalService.Revert(session.User, threadId, workspace, string.IsNullOrEmpty(path) ? null : path, force, Program.GlobalProgramCancel);
        if (result.Reverted.Count > 0)
        {
            ThreadStorageService.InvalidateChecks(session.User, threadId);
        }
        return Task.FromResult(WithWorkspace(RevertReply(result), workspace));
    }

    /// <summary>The reply of <see cref="LLMAssistantRevertWorkspaceChange"/>. <c>error</c> is present only when the call failed: SwarmUI's API layer answers any reply that
    /// has an <c>error</c> key, even a null one, as a failure, which turned every successful revert into an error for the page.</summary>
    internal static JObject RevertReply(ChangeJournalService.RevertResult result)
    {
        bool nothing = result.Reverted.Count == 0 && result.Conflicts.Count == 0 && result.Failed.Count == 0;
        JObject reply = new()
        {
            // A revert where some files went back and one did not is still a result to show (the failures are listed), not a failure of the call.
            ["success"] = !nothing && (result.Failed.Count == 0 || result.Reverted.Count > 0),
            ["reverted"] = new JArray(result.Reverted),
            ["conflicts"] = new JArray(result.Conflicts),
            ["failed"] = new JArray(result.Failed.Select(f => new JObject { ["path"] = f.Path, ["error"] = f.Error })),
        };
        string error = nothing ? "There is nothing to put back." : result.Failed.Count > 0 && result.Reverted.Count == 0 ? result.Failed[0].Error : null;
        if (error is not null)
        {
            reply["error"] = error;
        }
        return reply;
    }

    /// <summary>A file change as the routes return it.</summary>
    private static JObject ChangeJson(ChangeJournalService.FileChange change) => ChangeJson(change, includeDiff: false);

    /// <summary>A file change as the routes return it, with its diff when asked.</summary>
    private static JObject ChangeJson(ChangeJournalService.FileChange change, bool includeDiff)
    {
        JObject json = new()
        {
            ["path"] = change.Path,
            ["status"] = change.Status,
            ["added"] = change.Added,
            ["removed"] = change.Removed,
            ["binary"] = change.Binary,
            ["large"] = change.Large,
            ["revertable"] = change.Revertable,
            ["conflict"] = change.Conflict,
        };
        if (includeDiff)
        {
            json["diff"] = change.Diff;
            json["diffTruncated"] = change.DiffTruncated;
        }
        return json;
    }

    /// <summary>The workspace of one of the caller's chats, or null with the failure to return. The caller needs <c>llm_code_mode</c> and must own the chat.</summary>
    private static JObject WithWorkspace(JObject result, Workspace workspace)
    {
        result["workspaceId"] = workspace.Id;
        return result;
    }

    private static Workspace WorkspaceFor(Session session, string threadId, out JObject failure, string workspaceId = null)
    {
        failure = null;
        if (session.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
        {
            failure = new JObject { ["success"] = false, ["error"] = "The workspace needs the LLM Code Mode permission." };
            return null;
        }
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null)
        {
            failure = new JObject { ["success"] = false, ["error"] = $"Chat '{threadId}' not found." };
            return null;
        }
        Workspace workspace = WorkspaceService.ResolveForThread(session.User, thread);
        if (workspace is null)
        {
            failure = new JObject { ["success"] = false, ["error"] = "This chat's workspace or project is unavailable. Refresh its project binding." };
            return null;
        }
        if (!string.IsNullOrEmpty(workspaceId) && thread["projectId"]?.Type == JTokenType.String)
        {
            if (thread["projectRevision"]?.Type != JTokenType.Integer || !long.TryParse(thread["projectRevision"].ToString(), out long revision))
            {
                failure = new JObject { ["success"] = false, ["error"] = "This chat's project binding is invalid." };
                return null;
            }
            (Workspace member, string error) = ProjectWorktrees.ResolveMember(session.User, thread, workspaceId);
            if (member is null)
            {
                failure = new JObject { ["success"] = false, ["error"] = error };
                return null;
            }
            workspace = member;
        }
        else if (!string.IsNullOrEmpty(workspaceId) && workspace?.Id != workspaceId)
        {
            failure = new JObject { ["success"] = false, ["error"] = "That workspace is not the workspace of this chat." };
            return null;
        }
        if (workspace is null)
        {
            failure = new JObject { ["success"] = false, ["error"] = "This chat's workspace is not available. Pick another one for the chat." };
        }
        return workspace;
    }

    /// <summary>The folders an admin has allowed, with their paths. Request: none. Needs <c>llm_workspace_roots</c>. Returns <c>{success, roots[]}</c>,
    /// each <c>{id, label, path, exists}</c>.</summary>
    public static Task<JObject> LLMAssistantGetWorkspaceRoots(Session session)
    {
        if (session.User is null || !session.User.HasPermission(LLMAssistantAPI.PermWorkspaceRoots))
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Listing allowed folders needs the LLM Workspace Roots permission." });
        }
        JArray roots = new(WorkspaceService.AllowedRoots().Select(r => new JObject { ["id"] = r.Id, ["label"] = r.Label, ["path"] = r.Path, ["exists"] = System.IO.Directory.Exists(r.Path) }));
        return Task.FromResult(new JObject { ["success"] = true, ["roots"] = roots });
    }

    /// <summary>Allows a folder on the host as a workspace for every user who may use code mode. Request: <c>{ id, path, label? }</c>. Needs <c>llm_workspace_roots</c>.</summary>
    public static Task<JObject> LLMAssistantSaveWorkspaceRoot(Session session, string id, string path, string label = "")
    {
        string saved = WorkspaceService.SaveRoot(id, path, label, session.User, out string error);
        return Task.FromResult(saved is null ? new JObject { ["success"] = false, ["error"] = error } : new JObject { ["success"] = true, ["id"] = saved });
    }

    /// <summary>Stops allowing a folder. Request: <c>{ id }</c>. Needs <c>llm_workspace_roots</c>. A chat that used it falls back to its owner's default workspace
    /// only if it is set again; until then the code tools report that the workspace is not available.</summary>
    public static Task<JObject> LLMAssistantDeleteWorkspaceRoot(Session session, string id)
    {
        return Task.FromResult(WorkspaceService.DeleteRoot(id, session.User, out string error)
            ? new JObject { ["success"] = true }
            : new JObject { ["success"] = false, ["error"] = error });
    }
}
