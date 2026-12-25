using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>One opt-in handler per task operation. The task's owner, assistant, chat and workspace come from the caller.
/// User-created tasks, tasks taken over in the editor and the legacy draft-only schedules are outside this interface.</summary>
public sealed class AssistantTaskTool(string handlerId) : ScheduleToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => handlerId;

    /// <inheritdoc/>
    public override ToolRisk Risk => handlerId switch
    {
        ToolConstants.TaskList or ToolConstants.TaskGet or ToolConstants.TaskHistory or ToolConstants.TaskState => ToolRisk.Read,
        ToolConstants.TaskPause or ToolConstants.TaskCancel => ToolRisk.Write,
        _ => ToolRisk.Exec
    };

    /// <inheritdoc/>
    public override ToolRisk RiskForCall(JObject toolDef, JObject args)
        => handlerId == ToolConstants.TaskState && (args?["key"] is not null || args?["value"] is not null) ? ToolRisk.Write : Risk;

    /// <summary>A chat-wide allow grant must not enable unattended work. Only a separate personal opt-in can do so,
    /// and only on a direct user turn before tools can feed instructions into the model. Editing or running an existing
    /// task refers to a saved definition the user cannot see in the call arguments, so always confirm those operations.</summary>
    internal bool NeedsApproval(User user, string threadId, JObject args, ToolApprovalGate gate)
    {
        if (handlerId is ToolConstants.TaskUpdate or ToolConstants.TaskResume or ToolConstants.TaskRun)
        {
            return true;
        }
        if (handlerId != ToolConstants.TaskCreate || args?["activate"] is not JValue { Type: JTokenType.Boolean, Value: true })
        {
            return false;
        }
        if (user is null || string.IsNullOrEmpty(threadId) || gate.Mode != ApprovalModes.Auto || gate.HasPriorCall || !gate.InteractiveChat
            || !ScheduleStore.Options(user).Value<bool>("autoActivate"))
        {
            return true;
        }
        JObject chat = ThreadStorageService.GetThread(user, threadId);
        // Project instruction files are injected separately from conversation history.
        return !DirectRequest(chat) || SessionManager.EffectiveToolIds(user, chat).Overlaps(ToolConstants.CodeIds);
    }

    /// <summary>A saved tool result, session report or document anywhere in context also rules out automatic activation.</summary>
    internal static bool DirectRequest(JObject chat)
    {
        if (chat is null || SessionManager.IsSession(chat) || chat[ScheduleFields.HostMarker] is not null || ChatDocuments.IsMarked(chat)
            || CodeModeService.IsCodeThread(chat) || !string.IsNullOrEmpty(chat.Value<string>("workspace")))
        {
            return false;
        }
        List<JObject> path = ThreadStorageService.GetActivePath(chat);
        return path.LastOrDefault()?["role"]?.ToString() == Roles.User
            && !path.Any(m => m["kind"] is not null || m["media"] is JArray { Count: > 0 } || m["toolCalls"] is JArray { Count: > 0 } || ChatDocuments.HasDocuments(m));
    }

    /// <summary>The same check is used for listings and operations by id.</summary>
    internal static bool Owns(JObject record, string chatId, string assistantId)
        => record?["task"] is JObject task && record.Value<bool>("managedByUser") == false
            && record["source"]?.ToString() == ScheduleSources.Assistant && record["createdBy"]?.ToString() == chatId
            && task["threadId"]?.ToString() == chatId && record["assistantId"]?.ToString() == assistantId;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject chat, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return fail;
        }
        string assistant = chat["assistantId"]?.ToString();
        if (string.IsNullOrWhiteSpace(assistant))
        {
            assistant = AssistantService.GetActiveAssistantId(SettingsService.GetMergedSettings(user), user);
        }
        if (!string.IsNullOrEmpty(ctx.AssistantId) && ctx.AssistantId != assistant)
        {
            return Failed("Task tools require the assistant of the current chat.");
        }
        DateTime now = DateTime.UtcNow;
        if (handlerId == ToolConstants.TaskCreate)
        {
            return SaveTask(ctx, user, chat, assistant, null, now);
        }
        if (handlerId == ToolConstants.TaskList)
        {
            IEnumerable<JObject> tasks = ScheduleStore.List(user).OfType<JObject>().Where(s => Owns(s, ctx.ThreadId, assistant));
            return new JObject { ["success"] = true, ["tasks"] = new JArray(tasks.Select(s => Describe(s, now))) };
        }
        string id = ctx.Args["id"]?.ToString()?.Trim();
        JObject record = ScheduleStore.Get(user, id);
        if (!Owns(record, ctx.ThreadId, assistant))
        {
            return Failed("No such task managed by this chat. Use task_list to see the available tasks.");
        }
        JObject result = Describe(record, now);
        result["success"] = true;
        switch (handlerId)
        {
            case ToolConstants.TaskGet:
                foreach (string key in new[] { "prompt", "task", "timezone", "assistantId", "model", "toolIds" })
                {
                    result[key] = record[key];
                }
                break;
            case ToolConstants.TaskHistory:
                result["history"] = record["history"] ?? new JArray();
                break;
            case ToolConstants.TaskCancel:
                return ScheduleStore.Delete(user, id, record) ? new JObject { ["success"] = true, ["id"] = id } : Failed("The task changed or was deleted.");
            case ToolConstants.TaskPause:
                JObject paused = (JObject)record.DeepClone();
                paused["enabled"] = false;
                paused.Remove("nextRunAt");
                return Commit(user, paused, record, now);
            case ToolConstants.TaskResume:
            case ToolConstants.TaskUpdate:
                return SaveTask(ctx, user, chat, assistant, record, now);
            case ToolConstants.TaskRun:
                if (ApprovalPolicy.Stricter(MaxMode(ctx, chat), record.Value<string>("approvalMode")) != record.Value<string>("approvalMode")
                    || !SessionManager.EffectiveToolIds(user, chat, assistant).IsSupersetOf(record["toolIds"].Values<string>())
                    || record["task"]["workspace"]?.ToString() != WorkspaceFor(chat))
                {
                    return Failed("This task's permissions or workspace have changed. Review it in Tasks first.");
                }
                ScheduleRunResult run = await ScheduleService.RunNowAsync(user, id, record);
                return new JObject { ["success"] = run.Started, ["id"] = id, ["threadId"] = run.ThreadId, ["status"] = run.Status, ["reason"] = run.Reason };
            case ToolConstants.TaskState:
                if (ctx.Args["key"] is not null || ctx.Args["value"] is not null)
                {
                    if (ctx.Args["key"]?.Type != JTokenType.String || ctx.Args["value"] is null)
                    {
                        return Failed("Setting a variable requires both key and value.");
                    }
                    if (TaskRuntime.SetState(user, id, ctx.Args.Value<string>("key"), ctx.Args["value"], record) is string error)
                    {
                        return Failed(error);
                    }
                    record = ScheduleStore.Get(user, id);
                    if (!Owns(record, ctx.ThreadId, assistant))
                    {
                        return Failed("The task changed or was deleted.");
                    }
                }
                result["state"] = record?["state"] ?? new JObject();
                break;
            default:
                return Failed("Unknown task operation.");
        }
        return result;
    }

    private static string MaxMode(ToolExecutionContext ctx, JObject chat)
        => ApprovalPolicy.Stricter(ctx.ApprovalMode, chat["approvalMode"]?.ToString());

    private static string WorkspaceFor(JObject chat)
        => chat["workspace"]?.ToString() ?? (CodeModeService.IsCodeThread(chat) ? WorkspaceService.UserPrefix + WorkspaceService.DefaultName : null);

    /// <summary>Use only fields exposed by the chat schema. In particular, the tool cannot nominate an owner, thread, workspace or assistant.</summary>
    private JObject SaveTask(ToolExecutionContext ctx, User user, JObject chat, string assistant, JObject previous, DateTime now)
    {
        JObject args = handlerId == ToolConstants.TaskResume ? new JObject { ["activate"] = true } : ctx.Args;
        if (args["activate"] is { Type: not JTokenType.Boolean } || args["tools"] is not (null or JArray) || args["task"] is not (null or JObject))
        {
            return Failed("activate must be a boolean, tools a list and task an object.");
        }
        if (previous is not null && previous["task"]["workspace"]?.ToString() != WorkspaceFor(chat))
        {
            return Failed("This chat has changed workspace. Review the task in Tasks first.");
        }
        bool enabled = args.Value<bool?>("activate") ?? previous?.Value<bool>("enabled") ?? false;
        (JObject timer, int given) = ScheduleCreateTool.Timer(args);
        if (given > 1 || (given == 1 && args["task"]?["triggers"] is JArray { Count: > 0 }))
        {
            return Failed("Use one timer or task.triggers.");
        }
        JObject task = (JObject)(args["task"] ?? previous?["task"] ?? new JObject()).DeepClone();
        if (given == 1)
        {
            task["triggers"] = new JArray(timer);
        }
        else
        {
            task["triggers"] ??= previous?["task"]["triggers"] ?? new JArray();
        }
        task["threadId"] = ctx.ThreadId;
        task.Remove("workspace");
        if (WorkspaceFor(chat) is string workspace)
        {
            task["workspace"] = workspace;
        }
        JObject request = new()
        {
            ["title"] = args["title"] ?? previous?["title"],
            ["prompt"] = args["prompt"] ?? previous?["prompt"],
            ["timezone"] = args["timezone"] ?? previous?["timezone"],
            ["approvalMode"] = args["approvalMode"] ?? previous?["approvalMode"],
            ["toolIds"] = args["tools"] ?? previous?["toolIds"],
            ["model"] = previous?["model"]?.ToString() ?? ctx.ModelId,
            ["assistantId"] = assistant,
            ["enabled"] = enabled,
            ["task"] = task,
        };
        JObject settings = SettingsService.GetMergedSettings(user);
        HashSet<string> allowed = SessionManager.EffectiveToolIds(user, chat, assistant);
        allowed.RemoveWhere(id => ToolRegistryService.GetTool(id, settings, user) is not JObject def || def["enabled"]?.Value<bool>() != true
            || ScheduleRules.BarredFromTasks.Contains(def["handlerId"]?.ToString()));
        (JObject record, string error) = ScheduleRules.Build(request, previous, ScheduleSources.Assistant, ctx.ThreadId, MaxMode(ctx, chat), allowed, now, approved: enabled);
        if (record is null || (error = ScopeError((JObject)record["task"])) is not null)
        {
            return Failed(error);
        }
        using IDisposable chatScopeLease = chat[ProjectWorktrees.Field] is not null
            ? WorkspaceOperationCoordinator.TryBegin(user, ctx.ThreadId, chat.Value<string>("workspace"), out _,
                requireCodeExpectation: true, expectedScope: chat.Value<string>("scopeToken")) : null;
        if (chat[ProjectWorktrees.Field] is not null && chatScopeLease is null) return Failed("This chat's workspace changed. Reopen it and try again.");
        using IDisposable scopeLease = !string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, record))
            ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if (!string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, record)))
        {
            if (scopeLease is null) return Failed("Workspace settings are changing. Try again.");
            JObject currentChat = ThreadStorageService.GetThread(user, ctx.ThreadId);
            if (currentChat is null || currentChat.Value<string>("scopeToken") != chat.Value<string>("scopeToken")
                || !JToken.DeepEquals(currentChat[ProjectWorktrees.Field], chat[ProjectWorktrees.Field]))
                return Failed("This chat's workspace changed. Reopen it and try again.");
            if (previous is null)
            {
                record[ScheduleWorkspaceScope.Project] = chat["projectId"]?.DeepClone();
                record[ScheduleWorkspaceScope.Revision] = chat["projectRevision"]?.DeepClone();
                record[ScheduleWorkspaceScope.Token] = chat["scopeToken"]?.DeepClone();
                if (ScheduleWorkspaceScope.Capture(user, record, currentChat) is string captureError) return Failed(captureError);
            }
            else if (!JToken.DeepEquals(previous[ScheduleWorkspaceScope.Worktrees], currentChat[ProjectWorktrees.Field])
                && (previous[ScheduleWorkspaceScope.Worktrees] is not null || currentChat[ProjectWorktrees.Field] is not null))
                return Failed("The chat's worktrees changed. Review this task in Tasks before editing it here.");
            if (ScheduleWorkspaceScope.Error(user, record) is string scopeError) return Failed(scopeError);
        }
        if (ChatDocuments.ReachedByDocuments(user, chat))
        {
            record[ScheduleFields.FromDocuments] = true;
        }
        return Commit(user, record, previous, now);
    }

    /// <summary>Chaining, external sources and writes to shared variables require the user's own configuration in Tasks.</summary>
    internal static string ScopeError(JObject task)
    {
        foreach (JObject trigger in task["triggers"].OfType<JObject>())
        {
            if (trigger["sourceId"] is not null || (trigger["kind"]?.ToString() == "event" && trigger["event"]?.ToString() is not ("message" or "reply" or "batch" or "state" or "workspace")))
            {
                return "Choose this chat's events, or configure other event sources in Tasks.";
            }
            if (trigger["event"]?.ToString() == "workspace" && string.IsNullOrEmpty(task["workspace"]?.ToString()))
            {
                return "Choose a workspace in this chat before asking to watch it.";
            }
        }
        if (task["branches"] is JArray branches)
        {
            foreach (JObject condition in branches.OfType<JObject>().Select(b => b["when"]).OfType<JObject>().SelectMany(w => w.DescendantsAndSelf().OfType<JObject>()))
            {
                if (condition.Value<string>("field")?.Split('.')[0] is "chat" or "assistant")
                {
                    return "Configure access to shared variables in Tasks.";
                }
            }
            foreach (JObject action in branches.OfType<JObject>().SelectMany(b => b["actions"].OfType<JObject>()))
            {
                if (action["kind"]?.ToString() == "trigger" || action["scope"]?.ToString() is "chat" or "assistant")
                {
                    return "Configure task dependencies and shared state changes in Tasks.";
                }
            }
        }
        return null;
    }

    private static JObject Commit(User user, JObject record, JObject previous, DateTime now)
    {
        if (previous is null ? !ScheduleStore.Save(user, record) : !ScheduleStore.TryUpdate(user, record, previous))
        {
            return Failed(previous is null ? $"You can have at most {ScheduleLimits.MaxPerUser} tasks." : "The task changed. Read it again before editing.");
        }
        JObject result = Describe(record, now);
        result["success"] = true;
        result["note"] = record.Value<bool>("enabled") ? "Enabled." : "Saved paused. It won't run until enabled.";
        return result;
    }
}
