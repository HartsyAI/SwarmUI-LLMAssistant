using System.IO;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Explicit, checked changes to managed worktree bindings.</summary>
[API.APIClass("Project worktree lifecycle.")]
public static class ProjectWorktreeLifecycleEndpoints
{
    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };

    private static (JObject Thread, Workspace Source, string Error) Current(User user, string threadId, string workspaceId, string expectedWorkspace, string expectedScope, bool allowStale = false, bool requireShell = true)
    {
        if (user is null || !user.MayCreateSessions || !user.HasPermission(LLMAssistantAPI.PermCodeMode)) return (null, null, "Code mode is required.");
        if (requireShell && !user.HasPermission(LLMAssistantAPI.PermToolShellExec)) return (null, null, "Shell execution permission is required.");
        if (Program.NoPersist) return (null, null, ProjectWorktrees.NoPersistError);
        JObject thread = ThreadStorageService.GetThread(user, threadId);
        if (thread?.Value<string>("mode") != "code" || string.IsNullOrEmpty(thread.Value<string>("projectId"))
            || string.IsNullOrEmpty(workspaceId) || string.IsNullOrEmpty(expectedWorkspace) || string.IsNullOrEmpty(expectedScope)
            || thread.Value<string>("workspace") != expectedWorkspace || thread.Value<string>("scopeToken") != expectedScope
            || !allowStale && WorkspaceScope.Compute(user, thread) != expectedScope) return (null, null, "The project or chat changed. Reopen it before continuing.");
        (Workspace source, string error) = ProjectStore.ResolveMember(user, thread.Value<string>("projectId"), workspaceId, thread.Value<long?>("projectRevision"));
        return source is null ? (null, null, error) : (thread, source, null);
    }

    /// <summary>Construct the complete target binding before showing or accepting an explicit release.</summary>
    private static (JObject Target, string Scope, JArray Folders) DetachTarget(User user, JObject thread, string workspaceId, bool all)
    {
        JObject target = (JObject)thread.DeepClone();
        if (target[ProjectWorktrees.Field] is not JObject mappings || mappings[workspaceId] is null) return (null, null, null);
        if (all) target.Remove(ProjectWorktrees.Field);
        else
        {
            mappings.Remove(workspaceId);
            if (!mappings.HasValues) target.Remove(ProjectWorktrees.Field);
        }
        string scope = WorkspaceScope.Compute(user, target);
        if (scope is null) return (null, null, null);
        (JObject project, string error) = ProjectStore.Get(user, target.Value<string>("projectId"));
        if (error is not null) return (null, null, null);
        JArray folders = [];
        foreach (JObject member in ((JArray)project["members"]).OfType<JObject>())
        {
            string id = member.Value<string>("workspaceId");
            (Workspace workspace, _) = ProjectWorktrees.ResolveMember(user, target, id);
            if (workspace is null) return (null, null, null);
            folders.Add(new JObject { ["workspaceId"] = id, ["path"] = PathSandbox.RealPath(Path.GetFullPath(workspace.Root)) });
        }
        return (target, scope, folders);
    }

    /// <summary>Review the exact source folders before releasing one or more saved worktree bindings.</summary>
    [API.APIDescription("Preview the target folders before detaching a worktree, including stale worktree repair.", "\"success\": true, \"scopeCandidate\": \"...\", \"folders\": []")]
    public static Task<JObject> LLMAssistantPreviewWorktreeDetach(Session session, string threadId, string workspaceId, string expectedWorkspace, string expectedScope)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootChange();
        if (lease is null) return Task.FromResult(Fail("Wait for current workspace operations to finish."));
        User user = session?.User;
        (JObject thread, _, string error) = Current(user, threadId, workspaceId, expectedWorkspace, expectedScope, allowStale: true, requireShell: false);
        if (error is not null) return Task.FromResult(Fail(error));
        (JObject allowed, string dependencyError) = SessionManager.ChangeScope(user, threadId, saved => saved);
        if (allowed is null) return Task.FromResult(Fail(dependencyError));
        (JObject target, string scope, JArray folders) = DetachTarget(user, thread, workspaceId, false);
        bool all = false;
        if (target is null)
        {
            (target, scope, folders) = DetachTarget(user, thread, workspaceId, true);
            all = true;
        }
        if (target is null) return Task.FromResult(Fail("The original project folders are unavailable. Review the project before releasing this worktree."));
        return Task.FromResult(new JObject { ["success"] = true, ["scopeCandidate"] = scope, ["folders"] = folders, ["releaseAllRequired"] = all });
    }

    private static async Task<(JObject Entry, string Error)> Reviewed(User user, Workspace source, string worktreeId, string expectedHead, string expectedBranch)
    {
        if (!Guid.TryParseExact(worktreeId, "N", out _) || string.IsNullOrEmpty(expectedHead) || expectedBranch is null)
            return (null, "Review a managed worktree before continuing.");
        (JArray trees, string error) = await ProjectWorktrees.ListManaged(user, source, CancellationToken.None);
        if (error is not null) return (null, error);
        JObject entry = trees.OfType<JObject>().FirstOrDefault(t => string.Equals(t.Value<string>("id"), worktreeId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Value<string>("head") != expectedHead || (entry.Value<string>("branch") ?? "") != expectedBranch)
            return (null, "The worktree changed or is unavailable. Refresh the list and review it again.");
        if (entry.Value<bool>("locked")) return (null, "This worktree is locked in Git.");
        if (!await WorktreeLifecycle.SameRepository(source, entry, CancellationToken.None)) return (null, "The worktree's repository pointer could not be verified.");
        return (entry, null);
    }

    /// <summary>Bind an unreferenced managed worktree to one member of this chat's project.</summary>
    [API.APIDescription("Reattach an unreferenced managed worktree to a project chat after review.", "\"success\": true, \"thread\": {}")]
    public static async Task<JObject> LLMAssistantAttachProjectWorktree(Session session, string threadId, string workspaceId, string worktreeId,
        string expectedWorkspace, string expectedScope, string expectedHead, string expectedBranch)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootChange();
        if (lease is null) return Fail("Wait for current workspace operations to finish.");
        User user = session?.User;
        (JObject thread, Workspace source, string error) = Current(user, threadId, workspaceId, expectedWorkspace, expectedScope);
        if (error is not null) return Fail(error);
        if ((thread[ProjectWorktrees.Field] as JObject)?[workspaceId] is not null) return Fail("Detach the current worktree first.");
        (JObject entry, string reviewedError) = await Reviewed(user, source, worktreeId, expectedHead, expectedBranch);
        if (entry is null) return Fail(reviewedError);
        JObject record;
        try { record = WorktreeLifecycle.Binding(source, entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail("The worktree could not be verified."); }
        (JObject changed, string changeError) = SessionManager.ChangeScope(user, threadId, saved =>
        {
            if (Current(user, threadId, workspaceId, expectedWorkspace, expectedScope).Error is not null) return null;
            WorktreeLifecycle.References refs = WorktreeLifecycle.ReadReferences(user, threadId);
            if (refs.Error is not null || refs.Counts.GetValueOrDefault(worktreeId) != 0) return null;
            JObject target = (JObject)saved.DeepClone();
            JObject mappings = target[ProjectWorktrees.Field] as JObject ?? new JObject();
            if (mappings[workspaceId] is not null) return null;
            mappings[workspaceId] = record.DeepClone();
            target[ProjectWorktrees.Field] = mappings;
            string scope = WorkspaceScope.Compute(user, target);
            if (scope is null) return null;
            return ThreadStorageService.Mutate(user, threadId, current =>
            {
                if (current.Value<string>("scopeToken") != expectedScope) return false;
                current[ProjectWorktrees.Field] = mappings.DeepClone();
                current["scopeToken"] = scope;
                ThreadStorageService.InvalidateChecks(current);
                return true;
            });
        });
        return changed is null ? Fail(changeError ?? "The worktree is in use or the chat changed. Refresh and try again.")
            : new JObject { ["success"] = true, ["thread"] = changed };
    }

    /// <summary>Unbind this chat from one worktree, leaving its files intact and restoring the original project member.</summary>
    [API.APIDescription("Detach a worktree from a project chat without deleting any files.", "\"success\": true, \"thread\": {}")]
    public static Task<JObject> LLMAssistantDetachProjectWorktree(Session session, string threadId, string workspaceId, string expectedWorkspace, string expectedScope, string expectedTargetScope, bool detachAll = false)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootChange();
        if (lease is null) return Task.FromResult(Fail("Wait for current workspace operations to finish."));
        User user = session?.User;
        (JObject thread, _, string error) = Current(user, threadId, workspaceId, expectedWorkspace, expectedScope, allowStale: true, requireShell: false);
        if (error is not null) return Task.FromResult(Fail(error));
        if (string.IsNullOrEmpty(expectedTargetScope)) return Task.FromResult(Fail("Review the target folders before releasing the worktree."));
        (JObject changed, string changeError) = SessionManager.ChangeScope(user, threadId, saved =>
        {
            if (Current(user, threadId, workspaceId, expectedWorkspace, expectedScope, allowStale: true, requireShell: false).Error is not null) return null;
            (JObject target, string scope, _) = DetachTarget(user, saved, workspaceId, detachAll);
            if (target is null || scope != expectedTargetScope) return null;
            return ThreadStorageService.Mutate(user, threadId, current =>
            {
                if (current.Value<string>("scopeToken") != expectedScope) return false;
                if (target[ProjectWorktrees.Field] is JObject mappings) current[ProjectWorktrees.Field] = mappings.DeepClone(); else current.Remove(ProjectWorktrees.Field);
                current["scopeToken"] = scope;
                ThreadStorageService.InvalidateChecks(current);
                return true;
            });
        });
        return Task.FromResult(changed is null ? Fail(changeError ?? "The chat changed. Reopen it and try again.")
            : new JObject { ["success"] = true, ["thread"] = changed });
    }

    /// <summary>Remove only a clean, unlocked, unreferenced managed worktree. Branches are never deleted.</summary>
    [API.APIDescription("Remove a clean unreferenced managed worktree after review; never delete its Git branch.", "\"success\": true")]
    public static async Task<JObject> LLMAssistantRemoveProjectWorktree(Session session, string threadId, string workspaceId, string worktreeId,
        string expectedWorkspace, string expectedScope, string expectedHead, string expectedBranch)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootChange();
        if (lease is null) return Fail("Wait for current workspace operations to finish.");
        User user = session?.User;
        (_, Workspace source, string error) = Current(user, threadId, workspaceId, expectedWorkspace, expectedScope);
        if (error is not null) return Fail(error);
        (JObject entry, string reviewedError) = await Reviewed(user, source, worktreeId, expectedHead, expectedBranch);
        if (entry is null) return Fail(reviewedError);
        if (string.IsNullOrEmpty(entry.Value<string>("branch"))) return Fail("A detached HEAD may contain unreferenced commits. Create a branch before removing this worktree.");
        WorktreeLifecycle.References refs = WorktreeLifecycle.ReadReferences(user, threadId);
        if (refs.Error is not null) return Fail(refs.Error);
        if (refs.Counts.GetValueOrDefault(worktreeId) != 0) return Fail("A chat, session or task still uses this worktree.");
        if (WorktreeLifecycle.OverlapsSharedRoot(entry.Value<string>("path")) || WorktreeLifecycle.OverlapsProtected(user, entry.Value<string>("path")))
            return Fail("A shared workspace or protected Swarm folder overlaps this worktree.");
        (bool? dirty, bool submodules) = await WorktreeLifecycle.Inspect(source, entry, CancellationToken.None);
        if (dirty is null || dirty == true || submodules) return Fail("Only clean worktrees without ignored files or submodules can be removed. Preserve or move your files first.");
        if (Current(user, threadId, workspaceId, expectedWorkspace, expectedScope).Error is not null) return Fail("The project or permissions changed.");
        (JObject rechecked, string againError) = await Reviewed(user, source, worktreeId, expectedHead, expectedBranch);
        if (rechecked is null) return Fail(againError);
        refs = WorktreeLifecycle.ReadReferences(user, threadId);
        if (refs.Error is not null || refs.Counts.GetValueOrDefault(worktreeId) != 0 || WorktreeLifecycle.OverlapsSharedRoot(rechecked.Value<string>("path"))
            || WorktreeLifecycle.OverlapsProtected(user, rechecked.Value<string>("path")))
            return Fail("The worktree is in use or could not be safely checked.");
        (dirty, submodules) = await WorktreeLifecycle.Inspect(source, rechecked, CancellationToken.None);
        if (dirty is null || dirty == true || submodules) return Fail("The worktree is no longer clean.");
        if (Current(user, threadId, workspaceId, expectedWorkspace, expectedScope).Error is not null) return Fail("The project or permissions changed.");
        ProcessResult result = await WorkspaceGit.Run(source, ["worktree", "remove", rechecked.Value<string>("path")], CancellationToken.None);
        if (result.StartError is not null || result.ExitCode != 0 || result.TimedOut || result.Cancelled || result.Truncated)
            return Fail("Git could not safely remove the worktree. Check its status before trying again.");
        return new JObject { ["success"] = true };
    }
}
