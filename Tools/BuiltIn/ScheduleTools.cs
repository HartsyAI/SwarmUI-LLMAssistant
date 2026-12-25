using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>The legacy schedule tools work only on schedules a chat made. Only the separate opt-in task tools support activation.</summary>
public abstract class ScheduleToolBase : ToolHandler
{
    /// <summary>The calling user and chat, or a failed result when the call is not from a saved chat.</summary>
    protected static (User User, JObject Chat, JObject Fail) Caller(ToolExecutionContext ctx)
    {
        if (Program.NoPersist)
        {
            return (null, null, Failed(ScheduleStore.NoPersistError));
        }
        User user = ctx.Session?.User;
        if (user is null || string.IsNullOrEmpty(ctx.ThreadId))
        {
            return (null, null, Failed("Schedules can only be used from a saved chat."));
        }
        // The tools are the assistant's way to the same thing the Schedules tab does, so they need the same permission (and the scheduler checks it again when a run is due).
        if (!user.HasPermission(WebAPI.LLMAssistantAPI.PermSchedules))
        {
            return (null, null, Failed("The user does not have permission to use schedules."));
        }
        JObject chat = ThreadStorageService.GetThread(user, ctx.ThreadId);
        if (SessionManager.IsSession(chat) || chat?[ScheduleFields.HostMarker] is not null)
        {
            return (null, null, Failed("Schedules can only be managed from a user chat."));
        }
        return chat is null ? (null, null, Failed("This chat could not be found.")) : (user, chat, null);
    }

    /// <summary>A failed result.</summary>
    protected static JObject Failed(string error) => new() { ["success"] = false, ["error"] = error };

    /// <summary>The schedules the calling chat made.</summary>
    protected static List<JObject> Mine(User user, ToolExecutionContext ctx)
        => [.. ScheduleStore.List(user).OfType<JObject>().Where(s => s["task"] is null && s[ScheduleFields.Source]?.ToString() == ScheduleSources.Assistant && s[ScheduleFields.CreatedBy]?.ToString() == ctx.ThreadId)];

    /// <summary>What a schedule looks like to the model.</summary>
    protected static JObject Describe(JObject schedule, DateTime nowUtc)
    {
        JObject info = new()
        {
            ["id"] = schedule[ScheduleFields.Id],
            ["title"] = schedule[ScheduleFields.Title],
            ["enabled"] = schedule[ScheduleFields.Enabled],
            ["when"] = TaskRules.Describe(schedule, nowUtc),
            ["approvalMode"] = schedule[ScheduleFields.ApprovalMode],
            ["runs"] = schedule[ScheduleFields.RunCount],
        };
        if (schedule[ScheduleFields.Task]?["mode"]?.ToString() is string mode)
        {
            info["mode"] = mode;
            info["delivery"] = mode switch
            {
                "independent" => "Assistant replies go to a separate chat for each run. They are not posted to this chat. Open runs in Tasks > History and state.",
                "persistent" => "Assistant replies go to a dedicated chat shared across runs. They are not posted to this chat. Open runs in Tasks > History and state.",
                "linked" => "The assistant can add its final reply to this chat. Busy or changed chats can prevent delivery.",
                "silent" => "No assistant replies. Check Tasks > History and state for outcomes.",
                _ => "Check the task's mode in Tasks.",
            };
        }
        foreach (string field in new[] { ScheduleFields.NextRunAt, ScheduleFields.LastRunAt, ScheduleFields.LastSkipped })
        {
            if (schedule[field] is { Type: not JTokenType.Null } value)
            {
                info[field] = value;
            }
        }
        return info;
    }
}

/// <summary>Makes a schedule: a prompt that runs on a timetable as a session. It is saved switched off, and the result says so.</summary>
public sealed class ScheduleCreateTool : ScheduleToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.ScheduleCreate;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Exec;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject chat, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        (JObject trigger, int given) = Timer(ctx.Args);
        if (given != 1)
        {
            return Task.FromResult(Failed("Say when with exactly one of everyMinutes, cron or at."));
        }
        return Save(ctx, user, chat, trigger);
    }

    /// <summary>The chat tools' short form for a time trigger, and how many times were given.</summary>
    internal static (JObject Trigger, int Given) Timer(JObject args)
    {
        JObject trigger = new();
        int given = 0;
        if (args["everyMinutes"] is { Type: not JTokenType.Null } every)
        {
            trigger["kind"] = ScheduleTrigger.Every;
            // Models often send a number as text ("30"); that is still a number.
            trigger["everyMinutes"] = every.Type == JTokenType.String && int.TryParse(every.ToString().Trim(), out int minutes) ? minutes : every;
            given++;
        }
        if (args["cron"]?.ToString()?.Trim() is { Length: > 0 } cron)
        {
            trigger["kind"] = ScheduleTrigger.Cron;
            trigger["cron"] = cron;
            given++;
        }
        if (args["at"]?.ToString()?.Trim() is { Length: > 0 } at)
        {
            trigger["kind"] = ScheduleTrigger.At;
            trigger["at"] = at;
            given++;
        }
        return (trigger, given);
    }

    /// <summary>Validates and saves the legacy schedule as a draft.</summary>
    private static Task<JObject> Save(ToolExecutionContext ctx, User user, JObject chat, JObject trigger)
    {
        bool hasWorktree = chat?[ProjectWorktrees.Field] is not null;
        using IDisposable sourceLease = hasWorktree ? WorkspaceOperationCoordinator.TryBegin(user, ctx.ThreadId, chat.Value<string>("workspace"), out _,
            requireCodeExpectation: true, expectedScope: chat.Value<string>("scopeToken")) : null;
        if (hasWorktree && sourceLease is null) return Task.FromResult(Failed("The chat's workspace changed. Reopen it and try again."));
        DateTime now = DateTime.UtcNow;
        JObject request = new()
        {
            [ScheduleFields.Title] = ctx.Args["title"],
            [ScheduleFields.Prompt] = ctx.Args["prompt"],
            [ScheduleFields.Trigger] = trigger,
            [ScheduleFields.TimeZone] = ctx.Args["timezone"],
            [ScheduleFields.ApprovalMode] = ctx.Args["approvalMode"],
            [ScheduleFields.ToolIds] = ctx.Args["tools"],
            [ScheduleFields.Model] = ctx.Args["model"]?.ToString()?.Trim() is { Length: > 0 } model ? model : ctx.ModelId,
        };
        // A schedule can use only tools this chat could, can be no looser about approvals than this chat is, and starts off.
        (JObject schedule, string error) = ScheduleRules.Build(request, null, ScheduleSources.Assistant, ctx.ThreadId, chat["approvalMode"]?.ToString(), SessionManager.EffectiveToolIds(user, chat), now);
        if (schedule is null)
        {
            return Task.FromResult(Failed(error));
        }
        if (hasWorktree)
        {
            if (chat.Value<string>("mode") != "code" || string.IsNullOrEmpty(chat.Value<string>("workspace")))
                return Task.FromResult(Failed("Choose a confirmed Code project workspace before scheduling its worktree."));
            schedule[ScheduleWorkspaceScope.LegacyWorkspace] = chat["workspace"].DeepClone();
        }
        // A legacy Chat schedule with Code tools uses the default workspace. It may inherit
        // an already-confirmed matching chat scope; otherwise the user reviews it in Tasks.
        using IDisposable scopeLease = !string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, schedule))
            ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if (!string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, schedule)))
        {
            if (scopeLease is null) return Task.FromResult(Failed("Workspace settings are changing. Try again."));
            try
            {
                if (hasWorktree)
                {
                    JObject current = ThreadStorageService.GetThread(user, ctx.ThreadId);
                    if (ScheduleWorkspaceScope.Capture(user, schedule, current) is string captureError) return Task.FromResult(Failed(captureError));
                    if (ScheduleWorkspaceScope.Error(user, schedule) is string scopeError) return Task.FromResult(Failed(scopeError));
                }
                string token = chat.Value<string>("scopeToken");
                string expected = WorkspaceScope.Compute(user, ScheduleWorkspaceScope.Descriptor(user, schedule));
                if (!string.IsNullOrEmpty(token) && token == expected) schedule[ScheduleWorkspaceScope.Token] = token;
            }
            catch (Exception failure) when (ScheduleWorkspaceScope.IsUnavailable(failure)) { /* The draft remains unbound for user review. */ }
        }
        // The prompt is the model's: written with a document in reach, its runs may save to memory no more freely than this chat.
        if (ChatDocuments.ReachedByDocuments(user, chat))
        {
            schedule[ScheduleFields.FromDocuments] = true;
        }
        if (!ScheduleStore.Save(user, schedule))
        {
            return Task.FromResult(Failed($"You can have at most {ScheduleLimits.MaxPerUser} schedules. Cancel one first."));
        }
        JObject result = Describe(schedule, now);
        result["success"] = true;
        result["note"] = "Saved, but switched off. Nothing runs until the user turns it on in Settings > Schedules. Tell them it is waiting for them.";
        return Task.FromResult(result);
    }
}

/// <summary>Lists the schedules the calling chat made.</summary>
public sealed class ScheduleListTool : ScheduleToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.ScheduleList;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        DateTime now = DateTime.UtcNow;
        return Task.FromResult(new JObject { ["success"] = true, ["schedules"] = new JArray(Mine(user, ctx).Select(s => Describe(s, now))) });
    }
}

/// <summary>Cancels a schedule the calling chat made: it is deleted, and runs it already started are left to finish.</summary>
public sealed class ScheduleCancelTool : ScheduleToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.ScheduleCancel;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Write;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        string id = ctx.Args["id"]?.ToString()?.Trim();
        // An id that is missing, the user's own schedule, or another chat's all give the same answer.
        JObject schedule = string.IsNullOrEmpty(id) ? null : Mine(user, ctx).FirstOrDefault(s => s[ScheduleFields.Id]?.ToString() == id);
        if (schedule is null)
        {
            return Task.FromResult(Failed($"There is no schedule '{id}' made by this chat. Use schedule_list to see its schedules."));
        }
        return Task.FromResult(ScheduleStore.Delete(user, id, schedule)
            ? new JObject { ["success"] = true, ["id"] = id }
            : Failed("This schedule changed. List the schedules again before cancelling."));
    }
}
