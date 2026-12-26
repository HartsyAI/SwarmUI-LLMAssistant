using System.IO;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Schedules and tasks share the same routes and ids. All operations need <c>llm_schedules</c> and work on the caller's own records.</summary>
public static class ScheduleEndpoints
{
    /// <summary>Return the caller's schedules and editor choices. The summary poll sends no prompts, variable contents or conversation text.</summary>
    public static Task<JObject> LLMAssistantGetSchedules(Session session, JObject rawInput)
        => Guard(() => GetSchedules(session, rawInput));

    private static JObject GetSchedules(Session session, JObject rawInput)
    {
        User user = session.User;
        JArray schedules = ScheduleStore.List(user);
        if (rawInput["summaryOnly"] is JValue { Type: JTokenType.Boolean, Value: true })
        {
            return Summary(user, schedules, rawInput["typingThreadId"]?.ToString());
        }
        string userId = user.UserID;
        SessionManager.Reconcile(user, id => BackgroundTurnService.IsLive(userId, id) || GenerationCancellationRegistry.IsActive(id));
        List<JObject> index = [.. ThreadStorageService.GetThreadIndex(user).OfType<JObject>()];
        DateTime now = DateTime.UtcNow;
        foreach (JObject schedule in schedules.OfType<JObject>())
        {
            schedule["triggerText"] = TaskRules.Describe(schedule, now);
            schedule["scopeHasWorktrees"] = schedule[ScheduleWorkspaceScope.Worktrees] is JObject { Count: > 0 };
            schedule["scopeSharedWorktrees"] = schedule["scopeHasWorktrees"].Value<bool>();
            string workspaceId = ScheduleWorkspaceScope.ForTask(user, schedule);
            JObject ownedRecord = (schedule[ScheduleWorkspaceScope.Worktrees] as JObject)?[workspaceId ?? ""] as JObject;
            bool owned = schedule.Value<string>(TaskWorktreeEndpoints.OwnedField) is { Length: > 0 } ownedId
                && ownedRecord?.Value<string>("id") == ownedId;
            schedule["canCreateTaskWorktree"] = !owned && schedule["task"] is JObject && !string.IsNullOrEmpty(workspaceId)
                && !string.IsNullOrEmpty(schedule.Value<string>(ScheduleWorkspaceScope.Project))
                && user.HasPermission(LLMAssistantAPI.PermCodeMode) && user.HasPermission(LLMAssistantAPI.PermToolShellExec);
            try
            {
                if (!string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, schedule)))
                {
                    using IDisposable scopeLease = WorkspaceOperationCoordinator.TryBeginRootRead();
                    if (scopeLease is not null && owned && ScheduleWorkspaceScope.Error(user, schedule) is null
                        && ScheduleWorkspaceScope.Resolve(user, schedule) is Workspace taskTree)
                        schedule["taskWorktree"] = new JObject { ["branch"] = ownedRecord["branch"]?.DeepClone(), ["path"] = taskTree.Root };
                    // Pending users may choose shared access without Shell Exec permission.
                    // Only expose a complete set of paths for a currently confirmed scope.
                    if (scopeLease is not null && schedule[ScheduleWorkspaceScope.PendingWorktree] is { Type: not JTokenType.Null }
                        && ScheduleWorkspaceScope.Error(user, schedule) is null)
                    {
                        JObject descriptor = ScheduleWorkspaceScope.Descriptor(user, schedule);
                        List<string> folders = [];
                        bool available = true;
                        if (descriptor.Value<string>("projectId") is { Length: > 0 } projectId)
                        {
                            (JObject project, string projectError) = ProjectStore.Get(user, projectId);
                            if (projectError is not null || project?["members"] is not JArray members) available = false;
                            else foreach (JObject member in members.OfType<JObject>())
                            {
                                (Workspace folder, _) = ProjectWorktrees.ResolveMember(user, descriptor, member.Value<string>("workspaceId"));
                                if (folder is null) { available = false; break; }
                                folders.Add(folder.Root);
                            }
                        }
                        else if (ScheduleWorkspaceScope.Resolve(user, schedule) is Workspace folder) folders.Add(folder.Root);
                        else available = false;
                        if (available && folders.Count > 0)
                        {
                            schedule["pendingScopeFolders"] = new JArray(folders);
                            schedule["pendingScopeToken"] = schedule[ScheduleWorkspaceScope.Token]?.DeepClone();
                        }
                    }
                    if (scopeLease is not null && ScheduleWorkspaceScope.Error(user, schedule) is string scopeError)
                    {
                        schedule["scopeReviewError"] = scopeError;
                        JObject preview = (JObject)schedule.DeepClone();
                        if (ScheduleWorkspaceScope.Bind(user, preview, true) is null)
                        {
                            List<string> roots = [];
                            if (preview.Value<string>(ScheduleWorkspaceScope.Project) is { Length: > 0 } projectId)
                            {
                                (JObject project, _) = ProjectStore.Get(user, projectId);
                                roots.AddRange((project?["members"] as JArray ?? []).OfType<JObject>().Select(m => m.Value<string>("workspaceId")));
                            }
                            else roots.Add(ScheduleWorkspaceScope.ForTask(user, preview));
                            JObject descriptor = ScheduleWorkspaceScope.Descriptor(user, preview);
                            schedule["scopeReviewFolders"] = new JArray(roots.Select(id => descriptor.Value<string>("projectId") is { Length: > 0 }
                                    ? ProjectWorktrees.ResolveMember(user, descriptor, id).Workspace?.Root : ScheduleWorkspaceScope.Resolve(user, id)?.Root)
                                .Where(path => path is not null).Select(path => PathSandbox.RealPath(Path.GetFullPath(path))));
                            schedule["scopeReviewToken"] = preview[ScheduleWorkspaceScope.Token];
                        }
                    }
                }
            }
            catch (Exception failure) when (ScheduleWorkspaceScope.IsUnavailable(failure))
            {
                schedule.Remove("scopeReviewToken");
                schedule.Remove("scopeReviewFolders");
                schedule["scopeReviewError"] = ScheduleWorkspaceScope.UnavailableMessage;
            }
            string last = schedule[ScheduleFields.LastThreadId]?.ToString();
            JObject lastRow = string.IsNullOrEmpty(last) ? null : index.FirstOrDefault(t => t["id"]?.ToString() == last);
            if (lastRow is not null)
            {
                schedule["lastStatus"] = lastRow[SessionFields.Status];
                if (lastRow.Value<bool>("workspaceWait") && TaskRuntime.IsLive(user, schedule.Value<string>("id")))
                {
                    schedule["workspaceWait"] = true;
                    schedule["workspaceWaitSince"] = lastRow["workspaceWaitSince"]?.DeepClone();
                    schedule["workspaceBlocker"] = lastRow["workspaceBlocker"]?.DeepClone();
                }
            }
        }
        JObject settings = SettingsService.GetMergedSettings(user);
        string active = AssistantService.GetActiveAssistantId(settings, user);
        JObject options = ScheduleStore.Options(user);
        JArray assistants = [];
        JObject byAssistant = [];
        foreach (JObject assistant in AssistantService.GetAssistantList(settings, user).OfType<JObject>())
        {
            string id = assistant.Value<string>("id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }
            assistants.Add(Choice(assistant));
            byAssistant[id] = new JArray(ToolRegistryService.GetEnabledTools(id, settings, user).Where(t => Available(t, user)).Select(Choice));
        }
        JArray workspaces = [];
        JArray codeTools = [];
        if (user.HasPermission(LLMAssistantAPI.PermCodeMode))
        {
            workspaces = new JArray(WorkspaceService.List(user).Select(w => new JObject { ["id"] = w.Id, ["name"] = w.Label }));
            codeTools = new JArray(ToolConstants.CodeIds.Select(id => ToolRegistryService.GetTool(id, settings, user)).Where(t => Available(t, user)).Select(Choice));
        }
        JArray threads = [];
        if (user.HasPermission(LLMAssistantAPI.PermThreads))
        {
            Dictionary<string, JObject> projects = new(StringComparer.Ordinal);
            foreach (JObject thread in index.Where(Linkable))
            {
                JObject choice = new() { ["id"] = thread["id"]?.DeepClone(), ["title"] = thread["title"]?.DeepClone(),
                    ["workspace"] = thread["workspace"]?.DeepClone(), ["projectId"] = thread["projectId"]?.DeepClone() };
                if (thread.Value<string>("projectId") is { Length: > 0 } projectId)
                {
                    if (!projects.TryGetValue(projectId, out JObject project))
                    {
                        (project, _) = ProjectStore.Get(user, projectId);
                        projects[projectId] = project;
                    }
                    if (project?.Value<long?>("revision") == thread.Value<long?>("projectRevision") && project?["members"] is JArray members)
                    {
                        choice["projectMemberCount"] = members.Count;
                        choice["canIsolateRepository"] = user.HasPermission(LLMAssistantAPI.PermCodeMode)
                            && user.HasPermission(LLMAssistantAPI.PermToolShellExec)
                            && members.Count == 1 && members[0]?.Value<string>("workspaceId") == thread.Value<string>("workspace");
                    }
                }
                threads.Add(choice);
            }
        }
        return new JObject
        {
            ["success"] = true, ["schedules"] = schedules, ["max"] = ScheduleLimits.MaxPerUser,
            ["toolChoices"] = byAssistant[active] ?? new JArray(), ["toolsByAssistant"] = byAssistant, ["assistants"] = assistants,
            ["threads"] = threads, ["workspaces"] = workspaces, ["codeTools"] = codeTools,
            ["paused"] = Program.NoPersist || options.Value<bool>("paused"), ["autoActivate"] = !Program.NoPersist && options.Value<bool>("autoActivate"),
        };
    }

    private static JObject Choice(JObject item) => new() { ["id"] = item["id"], ["name"] = item["name"] };

    private static bool Linkable(JObject thread) => thread is not null && !SessionManager.IsSession(thread) && thread[ScheduleFields.HostMarker] is null;

    private static bool Available(JObject tool, User user)
    {
        string handler = tool?["handlerId"]?.ToString();
        return !string.IsNullOrEmpty(handler) && tool["enabled"]?.Value<bool>() != false
            && !ScheduleRules.BarredFromTasks.Contains(tool["id"]?.ToString()) && !ScheduleRules.BarredFromTasks.Contains(handler)
            && (ToolExecutorService.RequiredPermission(handler) is not PermInfo permission || user.HasPermission(permission));
    }

    private static JObject Summary(User user, JArray schedules, string typing)
    {
        HashSet<string> linked = [];
        JArray notices = [];
        foreach (JObject schedule in schedules.OfType<JObject>())
        {
            if (schedule["notice"] is JObject notice)
            {
                notices.Add(new JObject
                {
                    ["id"] = schedule["id"], ["at"] = notice["at"], ["status"] = notice["status"],
                    ["threadId"] = notice["threadId"], ["leafId"] = notice["leafId"],
                });
            }
            if (schedule["task"] is JObject task && task.Value<string>("threadId") is { Length: > 0 } threadId
                && (task.Value<string>("mode") == "linked" || TaskEvents.Triggers(schedule).Any(t => t.Value<string>("kind") == "idle")))
            {
                linked.Add(threadId);
            }
        }
        if (linked.Contains(typing) && user.HasPermission(LLMAssistantAPI.PermThreads))
        {
            TaskRuntime.NoteTyping(user, typing);
        }
        return new JObject { ["success"] = true, ["notices"] = notices, ["linkedThreadIds"] = new JArray(linked) };
    }

    /// <summary>Save a schedule or a task definition, update a personal switch, answer an approval or set a variable.</summary>
    public static Task<JObject> LLMAssistantSaveSchedule(Session session, JObject rawInput)
        => Guard(() => Program.NoPersist ? Fail(ScheduleStore.NoPersistError)
            : rawInput["schedule"] is null ? Control(session.User, rawInput) : Save(session.User, JsonInput.ReadObject(rawInput["schedule"])));

    private static Task<JObject> Guard(Func<JObject> action)
    {
        try
        {
            return Task.FromResult(action());
        }
        catch (ScheduleStoreException ex)
        {
            return Task.FromResult(Fail(ex.Message));
        }
    }

    private static JObject Control(User user, JObject request)
    {
        foreach (string key in new[] { "paused", "autoActivate" })
        {
            if (request[key] is not JToken option)
            {
                continue;
            }
            if (option.Type != JTokenType.Boolean || key == "autoActivate" && !user.HasPermission(LLMAssistantAPI.PermToolSchedules))
            {
                return Fail("Invalid or unavailable task setting.");
            }
            JArray list = ScheduleStore.List(user);
            ScheduleStore.UpdateObject(user, "options", options => options[key] = option);
            if (key == "paused")
            {
                TaskEvents.Subscribe(user, list);
                if (option.Value<bool>())
                {
                    foreach (JObject item in list.OfType<JObject>())
                    {
                        TaskRuntime.Cancel(user, item.Value<string>("id"));
                    }
                }
            }
            return new JObject { ["success"] = true };
        }
        string id = request["scheduleId"]?.ToString();
        JObject schedule = ScheduleStore.Get(user, id);
        if (request["stopRun"] is JValue { Type: JTokenType.Boolean, Value: true })
        {
            if (schedule is null || !TaskRuntime.TryCancel(user, id)) return Fail("There is no active run to stop.");
            return new JObject { ["success"] = true, ["id"] = id };
        }
        if (request["unlinkChat"] is JValue { Type: JTokenType.String } chat)
        {
            if (schedule is null) return Fail("There is no such task.");
            return ScheduleService.WithoutOccurrence(user, id, () => Unlink(user, schedule, chat.ToString()),
                Fail("This task is starting or running. Wait for it to finish before unlinking."));
        }
        if (request["cancelPendingIsolation"] is JValue { Type: JTokenType.Boolean, Value: true })
        {
            if (schedule?[ScheduleWorkspaceScope.PendingWorktree] is null) return Fail("This task is not waiting for worktree setup.");
            return ScheduleService.WithoutOccurrence(user, id, () =>
            {
                JObject updated = (JObject)schedule.DeepClone();
                updated.Remove(ScheduleWorkspaceScope.PendingWorktree);
                updated.Remove(ScheduleWorkspaceScope.Token);
                updated[ScheduleWorkspaceScope.ReviewRequired] = true;
                updated["enabled"] = false;
                updated.Remove("nextRunAt");
                return ScheduleStore.TryUpdate(user, updated, schedule) ? new JObject { ["success"] = true, ["schedule"] = updated }
                    : Fail("The task changed. Refresh and try again.");
            }, Fail("This task is starting or running. Stop it or wait for it to finish first."));
        }
        if (request["confirmSharedWorkspace"] is JValue { Type: JTokenType.String } sharedScope)
        {
            if (schedule?[ScheduleWorkspaceScope.PendingWorktree] is null) return Fail("This task is not waiting for a worktree choice.");
            return ScheduleService.WithoutOccurrence(user, id, () =>
            {
                using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootRead();
                if (lease is null) return Fail(WorkspaceOperationCoordinator.ChangeInProgress);
                if (string.IsNullOrEmpty(sharedScope.ToString()) || sharedScope.ToString() != schedule.Value<string>(ScheduleWorkspaceScope.Token)
                    || ScheduleWorkspaceScope.Error(user, schedule) is not null)
                    return Fail("The workspace changed. Refresh and review its folders before choosing shared access.");
                JObject updated = (JObject)schedule.DeepClone();
                updated.Remove(ScheduleWorkspaceScope.PendingWorktree);
                updated["enabled"] = false;
                updated.Remove("nextRunAt");
                return ScheduleStore.TryUpdate(user, updated, schedule) ? new JObject { ["success"] = true, ["schedule"] = updated }
                    : Fail("The task changed. Refresh and review it again.");
            }, Fail("This task is starting or running. Stop it or wait for it to finish first."));
        }
        if (schedule is not null && request["confirmWorkspaceScope"] is JValue { Type: JTokenType.String } confirmed)
        {
            using IDisposable scopeLease = WorkspaceOperationCoordinator.TryBeginRootRead();
            if (scopeLease is null) return Fail("Workspace settings are changing. Refresh and try again.");
            JObject updated = (JObject)schedule.DeepClone();
            if (ScheduleWorkspaceScope.Bind(user, updated, true) is string scopeError) return Fail(scopeError);
            if (updated.Value<string>(ScheduleWorkspaceScope.Token) != confirmed.ToString()) return Fail("The workspace changed. Refresh and review it again.");
            updated.Remove(ScheduleWorkspaceScope.ReviewRequired);
            return ScheduleStore.TryUpdate(user, updated, schedule, preserveWorkspaceStamp: true) ? new JObject { ["success"] = true, ["id"] = id }
                : Fail("The task changed. Refresh and try again.");
        }
        if (schedule is not null && request["enabled"]?.Type == JTokenType.Boolean)
        {
            // Toggle the stored definition instead of overwriting it with an older list response.
            // Pausing must still work if a referenced workspace, assistant or conversation was removed.
            JObject updated = (JObject)schedule.DeepClone();
            if (request.Value<bool>("enabled"))
            {
                if (TaskRules.Enable(updated, DateTime.UtcNow) is string error)
                {
                    return Fail(error);
                }
            }
            else
            {
                updated["enabled"] = false;
                updated.Remove("nextRunAt");
            }
            return ScheduleStore.TryUpdate(user, updated, schedule) ? new JObject { ["success"] = true, ["id"] = id }
                : Fail("The task changed. Refresh and try again.");
        }
        if (schedule?["task"] is not JObject)
        {
            return Fail("There is no such task.");
        }
        if (request["approvalId"] is JValue { Type: JTokenType.String } approval)
        {
            if (request["approve"]?.Type != JTokenType.Boolean || schedule["pendingAction"]?["id"]?.ToString() != approval.ToString()
                || !TaskRuntime.Approvals.TryResolve(user.UserID, approval.ToString(), request.Value<bool>("approve")))
            {
                return Fail("This task approval is invalid or expired.");
            }
            return new JObject { ["success"] = true };
        }
        if (request["stateKey"]?.Type == JTokenType.String && request["stateValue"] is JToken value)
        {
            string error = TaskRuntime.SetState(user, id, request.Value<string>("stateKey"), value, schedule);
            return error is null ? new JObject { ["success"] = true } : Fail(error);
        }
        return Fail("Choose a task operation.");
    }

    /// <summary>Detach only the specified source chat, retaining the approved workspace, history and task definition.</summary>
    internal static JObject Unlink(User user, JObject schedule, string chatId)
    {
        if (schedule is null || string.IsNullOrWhiteSpace(chatId)) return Fail("There is no such task or conversation.");
        JObject task = schedule["task"] as JObject;
        bool linked = task?.Value<string>("threadId") == chatId;
        bool creator = schedule.Value<string>(ScheduleFields.CreatedBy) == chatId;
        if (!linked && !creator) return Fail("This task is no longer linked to that conversation. Refresh and try again.");
        if (linked)
        {
            bool chatTrigger = TaskEvents.Triggers(schedule).Any(t => t.Value<string>("kind") == "idle"
                || t.Value<string>("kind") == "event" && t.Value<string>("event") is "message" or "reply");
            bool chatRules = task.Descendants().OfType<JObject>().Any(item => item.Value<string>("scope") == "chat"
                || item.Value<string>("field")?.StartsWith("chat.", StringComparison.Ordinal) == true);
            if (chatTrigger || chatRules) return Fail("Edit the task's chat triggers and chat conditions or actions before unlinking it.");
        }
        JObject updated = (JObject)schedule.DeepClone();
        if (creator)
        {
            updated.Remove(ScheduleFields.CreatedBy);
            updated["managedByUser"] = true;
        }
        if (linked)
        {
            JObject nextTask = (JObject)updated["task"];
            nextTask.Remove("threadId");
            if (nextTask.Value<string>("mode") == "linked") nextTask["mode"] = "independent";
            updated.Remove("persistentId");
        }
        // This changes the task's context. Require explicit review before any unattended execution resumes.
        updated["enabled"] = false;
        updated.Remove("nextRunAt");
        if (!ScheduleStore.TryUnlink(user, updated, schedule)) return Fail("The task changed. Refresh and try again.");
        return new JObject { ["success"] = true, ["schedule"] = updated };
    }

    private static JObject Save(User user, JObject request)
    {
        if (request is null)
        {
            return Fail("schedule must be an object or a JSON string.");
        }
        string id = request[ScheduleFields.Id]?.ToString();
        JObject existing = string.IsNullOrEmpty(id) ? null : ScheduleStore.Get(user, id);
        if (!string.IsNullOrEmpty(id) && existing is null)
        {
            return Fail("There is no such schedule.");
        }
        JObject settings = SettingsService.GetMergedSettings(user);
        string assistantId = request[ScheduleFields.AssistantId]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(settings, user);
        }
        else if ((settings["assistants"] as JObject)?[assistantId] is null)
        {
            return Fail($"There is no assistant '{assistantId}'.");
        }
        HashSet<string> allowed = SessionManager.EffectiveToolIds(user, null, assistantId);
        string linkedId = ((request["task"] ?? existing?["task"]) as JObject)?["threadId"]?.ToString();
        // A new link and a worktree bind must not pass their checks concurrently. Existing linked
        // schedules already prevent a chat's workspace from being changed and remain editable.
        bool linkChanged = linkedId != existing?["task"]?["threadId"]?.ToString();
        bool newLink = !string.IsNullOrEmpty(linkedId) && linkChanged;
        string requestedWorkspace = ((request["task"] ?? existing?["task"]) as JObject)?["workspace"]?.ToString();
        if (existing?[ScheduleWorkspaceScope.PendingWorktree] is { Type: not JTokenType.Null }
            && (linkChanged || requestedWorkspace != existing?["task"]?["workspace"]?.ToString()))
            return Fail("Finish the worktree review or choose the shared workspace before changing the task's project or conversation.");
        bool needsLinkLease = !string.IsNullOrEmpty(linkedId) && (newLink || existing is null
            || requestedWorkspace != existing?["task"]?["workspace"]?.ToString());
        using IDisposable linkedLease = needsLinkLease ? WorkspaceOperationCoordinator.TryBegin(user, linkedId, null, out _) : null;
        if (needsLinkLease && linkedLease is null) return Fail("This conversation's workspace is unavailable or changing. Open it and try again.");
        if ((request["task"] ?? existing?["task"]) is JObject task)
        {
            if (task["threadId"]?.ToString() is { Length: > 0 } chatId
                && (!user.HasPermission(LLMAssistantAPI.PermThreads) || !Linkable(ThreadStorageService.GetThread(user, chatId))))
            {
                return Fail("Choose one of your own conversations.");
            }
            if (task["workspace"]?.ToString() is { Length: > 0 } workspace)
            {
                if (!user.HasPermission(LLMAssistantAPI.PermCodeMode) || string.IsNullOrWhiteSpace(workspace) || WorkspaceService.Resolve(user, workspace) is null)
                {
                    return Fail("Choose an available workspace.");
                }
                allowed.UnionWith(ToolConstants.CodeIds);
            }
            else if (task["triggers"] is JArray triggers && triggers.OfType<JObject>().Any(t => t["event"]?.ToString() == "workspace"))
            {
                return Fail("Choose a workspace for the workspace event.");
            }
            allowed.RemoveWhere(tool => !Available(ToolRegistryService.GetTool(tool, settings, user), user));
        }
        (JObject schedule, string error) = ScheduleRules.Build(request, existing, ScheduleSources.User, "", null, allowed, DateTime.UtcNow);
        if (schedule is null)
        {
            return Fail(error);
        }
        string workspaceForScope = ScheduleWorkspaceScope.ForTask(user, schedule);
        using IDisposable scopeLease = !string.IsNullOrEmpty(workspaceForScope) ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if (!string.IsNullOrEmpty(workspaceForScope))
        {
            if (scopeLease is null) return Fail("Workspace settings are changing. Try again.");
            if (existing is null || workspaceForScope != ScheduleWorkspaceScope.ForTask(user, existing) || linkChanged)
            {
                // A selector shows an identifier, not necessarily the current physical folders.
                // Explicit review binds that scope after the saved task can display the roots.
                schedule.Remove(ScheduleWorkspaceScope.Token);
                schedule.Remove(ScheduleWorkspaceScope.Project);
                schedule.Remove(ScheduleWorkspaceScope.Revision);
                schedule.Remove(ScheduleWorkspaceScope.Worktrees);
                schedule.Remove(TaskWorktreeEndpoints.OwnedField);
                if (!string.IsNullOrEmpty(linkedId))
                {
                    JObject source = ThreadStorageService.GetThread(user, linkedId);
                    if (ScheduleWorkspaceScope.Capture(user, schedule, source, capturePlainProject: true) is string captureError) return Fail(captureError);
                }
            }
        }
        else
        {
            schedule.Remove(ScheduleWorkspaceScope.Token);
            schedule.Remove(ScheduleWorkspaceScope.Project);
            schedule.Remove(ScheduleWorkspaceScope.Revision);
            schedule.Remove(ScheduleWorkspaceScope.Worktrees);
            schedule.Remove(TaskWorktreeEndpoints.OwnedField);
            // Explicitly saving a chat-only task removes the need for a Code workspace review.
            if (request["task"] is JObject) schedule.Remove(ScheduleWorkspaceScope.ReviewRequired);
        }
        bool newIsolation = existing is null && request["requestTaskWorktree"]?.Type == JTokenType.Boolean
            && request.Value<bool>("requestTaskWorktree");
        if (newIsolation)
        {
            if (schedule["task"] is not JObject || string.IsNullOrEmpty(workspaceForScope)
                || string.IsNullOrEmpty(schedule.Value<string>(ScheduleWorkspaceScope.Project)))
                return Fail("Choose a project repository before requesting a task worktree.");
            schedule[ScheduleWorkspaceScope.PendingWorktree] = true;
            schedule["enabled"] = false;
            schedule.Remove("nextRunAt");
        }
        else if (existing?[ScheduleWorkspaceScope.PendingWorktree] is { Type: not JTokenType.Null } && schedule.Value<bool>("enabled"))
        {
            return Fail(ScheduleWorkspaceScope.PendingWorktreeError);
        }
        if (schedule["task"]?["branches"] is JArray branches)
        {
            List<string> targets = [.. branches.OfType<JObject>().SelectMany(b => b["actions"].OfType<JObject>())
                .Where(a => a.Value<string>("kind") == "trigger").Select(a => a.Value<string>("id"))];
            if (targets.Count > 0)
            {
                HashSet<string> available = [.. ScheduleStore.List(user).OfType<JObject>().Where(t => t["task"] is JObject).Select(t => t.Value<string>("id"))];
                if (targets.Any(target => target == id || !available.Contains(target)))
                {
                    return Fail("Choose another task you own as the target.");
                }
            }
        }
        if (existing is not null)
        {
            // An edited definition can carry permissions or context outside the originating chat. A simple on/off toggle preserves the owner's choice of chat controls.
            string[] fields = ["title", "prompt", "trigger", "task", "timezone", "approvalMode", "toolIds", "assistantId", "model"];
            if (schedule["task"] is not null && existing.Value<string>("source") == ScheduleSources.Assistant
                && fields.Any(key => !JToken.DeepEquals(existing[key], schedule[key])))
            {
                schedule["managedByUser"] = true;
            }
            if (!ScheduleStore.TryUpdate(user, schedule, existing))
            {
                return Fail("The task changed during the save. Refresh and try again.");
            }
        }
        else if (!ScheduleStore.Save(user, schedule))
        {
            return Fail($"You can have at most {ScheduleLimits.MaxPerUser} schedules.");
        }
        return new JObject { ["success"] = true, ["id"] = schedule[ScheduleFields.Id] };
    }

    /// <summary>Deletes a schedule. The chat that listed its runs, and the runs, stay.</summary>
    public static Task<JObject> LLMAssistantDeleteSchedule(Session session, string scheduleId)
        => Guard(() => Program.NoPersist ? Fail(ScheduleStore.NoPersistError)
            : ScheduleStore.Delete(session.User, scheduleId) ? new JObject { ["success"] = true } : Fail("There is no such schedule."));

    /// <summary>Run now leaves the next time untouched. An optional event is an authenticated external trigger,
    /// accepted only by an enabled task subscribed to that source. The caller cannot supply internal event fields.</summary>
    public static async Task<JObject> LLMAssistantRunSchedule(Session session, JObject rawInput)
    {
        try
        {
            return await RunSchedule(session, rawInput);
        }
        catch (ScheduleStoreException ex)
        {
            return Fail(ex.Message);
        }
    }

    private static async Task<JObject> RunSchedule(Session session, JObject rawInput)
    {
        if (Program.NoPersist)
        {
            return Fail(ScheduleStore.NoPersistError);
        }
        string scheduleId = rawInput["scheduleId"]?.ToString();
        if (ScheduleStore.Get(session.User, scheduleId) is null)
        {
            return Fail("There is no such schedule.");
        }
        ScheduleRunResult result;
        if (rawInput["event"] is JToken external)
        {
            if (external is not JObject data || data["sourceId"] is { Type: not JTokenType.String }
                || data["text"] is { Type: not JTokenType.String } || data["status"] is { Type: not JTokenType.String }
                || data["count"] is { Type: not JTokenType.Integer } || !int.TryParse(data["count"]?.ToString() ?? "0", out int count)
                || data["sourceId"]?.ToString().Length > 256 || data["status"]?.ToString().Length > 256)
            {
                return Fail("Invalid external event. Supply sourceId, text, status or an integer count.");
            }
            DateTime now = DateTime.UtcNow;
            JObject signal = new()
            {
                ["kind"] = "external", ["at"] = now.ToString("o"), ["sourceId"] = data.Value<string>("sourceId") ?? "",
                ["text"] = TaskEvents.Clip(data.Value<string>("text")), ["status"] = data.Value<string>("status") ?? "", ["count"] = count,
            };
            result = await ScheduleService.StartOccurrence(session.User, scheduleId, now, signal);
        }
        else
        {
            result = await ScheduleService.RunNowAsync(session.User, scheduleId);
        }
        JObject reply = new() { ["success"] = true, ["started"] = result.Started };
        if (result.Started)
        {
            reply["threadId"] = result.ThreadId;
            reply["status"] = result.Status;
        }
        else
        {
            reply["reason"] = result.Reason;
        }
        return reply;
    }

    /// <summary>Legacy <c>{trigger, timezone?, count?}</c> previews include local and UTC times. A task preview takes
    /// <c>{schedule, facts?}</c> and evaluates the chosen branch against sample facts only. No model or tool is called.</summary>
    public static Task<JObject> LLMAssistantPreviewSchedule(Session session, JObject rawInput)
    {
        DateTime now = DateTime.UtcNow;
        int count = int.TryParse(rawInput["count"]?.ToString(), out int requested) ? Math.Clamp(requested, 1, 10) : 5;
        if (rawInput["schedule"] is JToken input)
        {
            JObject schedule = JsonInput.ReadObject(input);
            if (schedule?["task"] is not JObject task || rawInput["facts"] is not (null or JObject))
            {
                return Task.FromResult(Fail("A preview needs a task and optional sample facts."));
            }
            (List<DateTime> upcoming, string invalid) = TaskRules.Preview(schedule, now, count);
            if (invalid is not null)
            {
                return Task.FromResult(Fail(invalid));
            }
            (int branch, JArray actions, string failure) = TaskRules.Select(task, rawInput["facts"] as JObject ?? []);
            return Task.FromResult(failure is not null ? Fail(failure) : new JObject
            {
                ["success"] = true, ["times"] = new JArray(upcoming.Select(t => t.ToString("o"))), ["branch"] = branch, ["actions"] = actions,
            });
        }
        JObject triggerJson = JsonInput.ReadObject(rawInput["trigger"]);
        if (!ScheduleTrigger.TryFromJson(triggerJson, rawInput["timezone"]?.ToString(), now, out ScheduleTrigger trigger, out string error))
        {
            return Task.FromResult(Fail(error));
        }
        JArray times = [.. trigger.Preview(now, count).Select(t => new JObject
        {
            ["utc"] = t.ToString("o"),
            ["local"] = trigger.ToLocal(t).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        })];
        return Task.FromResult(new JObject { ["success"] = true, ["times"] = times, ["zone"] = trigger.ZoneId });
    }

    /// <summary>A failed reply.</summary>
    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };
}
