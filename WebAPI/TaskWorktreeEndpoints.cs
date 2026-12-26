using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Explicitly review and create one persistent task-owned repository worktree.</summary>
[API.APIClass("Task worktrees.")]
public static class TaskWorktreeEndpoints
{
    internal const string OwnedField = "taskWorktreeId";

    private static JObject Fail(string message) => new() { ["success"] = false, ["error"] = message };
    private static string Revision(JObject schedule) => ProjectWorktrees.Hash(schedule.ToString(Formatting.None));

    internal static string PermissionError(User user)
    {
        if (Program.NoPersist) return ScheduleStore.NoPersistError;
        if (user is null || !user.MayCreateSessions || !user.HasPermission(LLMAssistantAPI.PermSchedules)
            || !user.HasPermission(LLMAssistantAPI.PermCodeMode)) return "Code tasks are not available to this user.";
        if (!user.HasPermission(LLMAssistantAPI.PermToolShellExec))
            return "Creating a worktree may run Git hooks or filters and requires the LLM Tool Shell Exec permission.";
        return null;
    }

    private static (JObject Schedule, Workspace Source, Workspace Checkout, JObject Project, string Error) Resolve(User user, string scheduleId)
    {
        JObject schedule = ScheduleStore.Get(user, scheduleId);
        string workspaceId = ScheduleWorkspaceScope.ForTask(user, schedule);
        if (schedule?["task"] is not JObject || string.IsNullOrEmpty(workspaceId)
            || schedule.Value<string>(ScheduleWorkspaceScope.Project) is not { Length: > 0 } projectId)
            return (null, null, null, null, "Choose a project repository for this task and review its workspace first.");
        if (ScheduleWorkspaceScope.Error(user, schedule) is string error) return (null, null, null, null, error);
        (JObject project, string projectError) = ProjectStore.Get(user, projectId);
        if (projectError is not null || project?["members"] is not JArray) return (null, null, null, null, projectError ?? "The project is unavailable.");
        (Workspace source, string sourceError) = ProjectStore.ResolveMember(user, projectId, workspaceId, schedule.Value<long?>(ScheduleWorkspaceScope.Revision));
        if (source is null) return (null, null, null, null, sourceError);
        Workspace checkout = ScheduleWorkspaceScope.Resolve(user, schedule);
        return checkout is null ? (null, null, null, null, "The task's selected repository is unavailable.") : (schedule, source, checkout, project, null);
    }

    private static async Task<JObject> Preview(User user, string scheduleId)
    {
        if (PermissionError(user) is string permission) return Fail(permission);
        using IDisposable rootLease = WorkspaceOperationCoordinator.TryBeginRootRead();
        if (rootLease is null) return Fail(WorkspaceOperationCoordinator.ChangeInProgress);
        (JObject schedule, Workspace source, Workspace checkout, JObject project, string error) = Resolve(user, scheduleId);
        if (schedule is null) return Fail(error);
        using IDisposable execution = WorkspaceOperationCoordinator.TryBeginPhysicalRoots(
            [ProjectWorktrees.Canonical(source.Root), ProjectWorktrees.Canonical(checkout.Root)], out string busy);
        if (execution is null) return Fail(busy);
        (string commit, string headError) = await ProjectWorktrees.Head(checkout, Program.GlobalProgramCancel);
        if (headError is not null) return Fail(headError);
        ProcessResult status = await WorkspaceGit.Run(checkout, ["-c", "core.fsmonitor=false", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], Program.GlobalProgramCancel);
        if (status.StartError is not null || status.ExitCode != 0 || status.TimedOut || status.Cancelled || status.Truncated)
            return Fail("The repository changes could not be checked. No worktree was created.");
        JObject descriptor = ScheduleWorkspaceScope.Descriptor(user, schedule);
        JArray shared = [];
        foreach (JObject member in ((JArray)project["members"]).OfType<JObject>())
        {
            string id = member.Value<string>("workspaceId");
            if (id == source.Id) continue;
            (Workspace folder, string memberError) = ProjectWorktrees.ResolveMember(user, descriptor, id);
            if (folder is null) return Fail(memberError ?? "A project folder is unavailable.");
            shared.Add(folder.Root);
        }
        if (PermissionError(user) is string revoked) return Fail(revoked);
        if (!JToken.DeepEquals(schedule, ScheduleStore.Get(user, scheduleId)) || ScheduleWorkspaceScope.Error(user, schedule) is string changed)
            return Fail("The task or project changed. Refresh and review the folders again.");
        return new JObject { ["success"] = true, ["scopeToken"] = schedule[ScheduleWorkspaceScope.Token]?.DeepClone(),
            ["revisionToken"] = Revision(schedule), ["baseCommit"] = commit, ["checkoutPath"] = checkout.Root,
            ["sourcePath"] = source.Root, ["dirty"] = !string.IsNullOrEmpty(status.Stdout), ["sharedFolders"] = shared };
    }

    /// <summary>Review the exact committed base, source folder and other project folders before creating a worktree.</summary>
    public static async Task<JObject> LLMAssistantPreviewTaskWorktree(Session session, JObject rawInput)
    {
        try { return await Preview(session?.User, rawInput?["scheduleId"]?.ToString()); }
        catch (Exception ex) when (ScheduleWorkspaceScope.IsUnavailable(ex) || ex is ScheduleStoreException) { return Fail("The task workspace could not be safely reviewed."); }
    }

    /// <summary>Create and bind one persistent worktree after the user reviewed its base and scope.</summary>
    public static async Task<JObject> LLMAssistantCreateTaskWorktree(Session session, JObject rawInput)
    {
        User user = session?.User;
        if (PermissionError(user) is string permission) return Fail(permission);
        string id = rawInput?["scheduleId"]?.ToString();
        string scope = rawInput?["scopeToken"]?.ToString(), revision = rawInput?["revisionToken"]?.ToString(), head = rawInput?["baseCommit"]?.ToString();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(revision) || string.IsNullOrEmpty(head))
            return Fail("Review the task repository and its committed base before creating a worktree.");
        try
        {
            return await ScheduleService.WithoutOccurrenceAsync(user, id, async () =>
            {
                using IDisposable rootLease = WorkspaceOperationCoordinator.TryBeginRootRead();
                if (rootLease is null) return Fail(WorkspaceOperationCoordinator.ChangeInProgress);
                (JObject schedule, Workspace source, Workspace checkout, JObject _, string error) = Resolve(user, id);
                if (schedule is null) return Fail(error);
                if (scope != schedule.Value<string>(ScheduleWorkspaceScope.Token) || revision != Revision(schedule))
                    return Fail("The task changed. Refresh and review it again.");
                if (schedule.Value<string>(OwnedField) is { Length: > 0 } ownedId
                    && (schedule[ScheduleWorkspaceScope.Worktrees] as JObject)?[source.Id]?["id"]?.ToString() == ownedId)
                    return Fail("This task already has its own worktree for that repository.");
                using IDisposable execution = WorkspaceOperationCoordinator.TryBeginPhysicalRoots(
                    [ProjectWorktrees.Canonical(source.Root), ProjectWorktrees.Canonical(checkout.Root)], out string busy);
                if (execution is null) return Fail(busy);
                (JObject record, string createError) = await ProjectWorktrees.Create(user, source, Program.GlobalProgramCancel, checkout, head,
                    () => PermissionError(user) is null);
                if (record is null) return Fail(createError);
                // Git checkout may wait on repository hooks. The user's account and permissions
                // must still be valid after it returns; never attach a checkout on a stale grant.
                if (PermissionError(user) is string revoked)
                    return Fail(revoked + " The new worktree was left intact for inspection.");
                JObject updated = (JObject)schedule.DeepClone();
                JObject mappings = updated[ScheduleWorkspaceScope.Worktrees] as JObject ?? new JObject();
                mappings[source.Id] = record;
                updated[ScheduleWorkspaceScope.Worktrees] = mappings;
                updated[OwnedField] = record["id"]?.DeepClone();
                updated.Remove(ScheduleWorkspaceScope.PendingWorktree);
                updated["enabled"] = false;
                updated.Remove("nextRunAt");
                updated.Remove("persistentId");
                updated["managedByUser"] = true;
                if (ScheduleWorkspaceScope.Bind(user, updated, false) is string bindError)
                    return Fail(bindError + " The new worktree was left intact for inspection.");
                if (PermissionError(user) is string changedPermission)
                    return Fail(changedPermission + " The new worktree was left intact for inspection.");
                // A new physical folder invalidates workspace-event cursors and pending actions.
                // The ordinary update path clears those and rearms without discarding history.
                if (!ScheduleStore.TryUpdate(user, updated, schedule))
                    return Fail("The task changed before the worktree could be attached. The new worktree was left intact for inspection.");
                return new JObject { ["success"] = true, ["schedule"] = updated };
            }, Fail("This task is starting or running. Stop it or wait for it to finish first."));
        }
        catch (Exception ex) when (ScheduleWorkspaceScope.IsUnavailable(ex) || ex is ScheduleStoreException)
        { return Fail("The task workspace could not be safely updated. Any created worktree was left intact."); }
    }
}
