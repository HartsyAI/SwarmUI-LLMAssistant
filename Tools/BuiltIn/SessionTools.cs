using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;

/// <summary>What every session tool shares: the calling chat is the only thing a tool can reach. A tool works on the sessions the calling chat started, found by id and checked
/// against it, so a model cannot read or steer a chat it did not start, and nothing here works outside a saved chat.</summary>
public abstract class SessionToolBase : ToolHandler
{
    /// <summary>The calling user, chat and limits, or a failed result when the call is not from a saved chat.</summary>
    protected static (User User, JObject Parent, SessionLimits Limits, JObject Fail) Caller(ToolExecutionContext ctx)
    {
        User user = ctx.Session?.User;
        if (user is null || string.IsNullOrEmpty(ctx.ThreadId))
        {
            return (null, null, null, Failed("Sessions can only be used from a saved chat."));
        }
        JObject parent = ThreadStorageService.GetThread(user, ctx.ThreadId);
        return parent is null
            ? (null, null, null, Failed("This chat could not be found."))
            : (user, parent, SessionLimits.From(SettingsService.GetMergedSettings(user)), null);
    }

    /// <summary>A failed result.</summary>
    protected static JObject Failed(string error) => new() { ["success"] = false, ["error"] = error };

    /// <summary>The session a call names (its <c>id</c>), only when the calling chat started it; or the failed result to give back.</summary>
    protected static (JObject Child, JObject Fail) Child(User user, JObject parent, ToolExecutionContext ctx)
    {
        string id = ctx.Args["id"]?.ToString();
        if (string.IsNullOrWhiteSpace(id))
        {
            return (null, Failed("id is required."));
        }
        JObject child = SessionManager.OwnedChild(user, parent["id"].ToString(), id);
        return child is null ? (null, Failed($"There is no session '{id.Trim()}' started by this chat. Use session_list to see its sessions.")) : (child, null);
    }

    /// <summary>A text argument, trimmed, or null when it is missing or blank.</summary>
    protected static string Text(ToolExecutionContext ctx, string name)
    {
        string value = ctx.Args[name]?.ToString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}

/// <summary>Starts a session: a chat of its own that works on one job in the background and reports back.</summary>
public sealed class SessionStartTool : SessionToolBase
{
    /// <summary>Advertise isolation even for tool definitions saved before the option existed.</summary>
    public override JObject EnrichForUser(JObject toolDef, Session session, string assistantId = null)
    {
        JObject copy = (JObject)toolDef.DeepClone();
        if (copy["parameters"]?["properties"] is JObject properties)
        {
            properties["isolation"] = new JObject { ["type"] = "string", ["description"] = "For Code projects, one-folder projects default to an approved worktree. Use worktree with workspaceId to isolate one repository, or shared to inherit the parent's workspace. Worktrees copy committed HEAD only, require shell permission and interactive approval, and leave other project folders shared." };
            properties["workspaceId"] = new JObject { ["type"] = "string", ["description"] = "Project repository workspace ID for worktree isolation; required for multi-member projects." };
        }
        return copy;
    }
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionStart;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Exec;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, SessionLimits limits, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return fail;
        }
        string title = Text(ctx, "title");
        string prompt = Text(ctx, "prompt");
        if (title is null || prompt is null)
        {
            return Failed("title and prompt are required.");
        }
        if (prompt.Length > SessionLimits.MaxPromptChars)
        {
            return Failed($"The prompt is too long ({prompt.Length} characters; at most {SessionLimits.MaxPromptChars}).");
        }
        string model = Text(ctx, "model") ?? ctx.ModelId;
        if (string.IsNullOrEmpty(model) || await LLMModelLookup.GetAvailableModelAsync(model, ctx.Session, ctx.Ct) is null)
        {
            return Failed($"There is no model '{model}'. Leave model out to use this chat's own.");
        }
        List<string> tools = ctx.Args["tools"] is JArray list ? [.. list.Select(t => t.ToString().Trim())] : null;
        if (ctx.Args["isolation"] is JToken isolationValue && isolationValue.Type != JTokenType.String
            || ctx.Args["workspaceId"] is JToken memberValue && memberValue.Type != JTokenType.String)
            return Failed("isolation and workspaceId must be strings.");
        string isolation = Text(ctx, "isolation"), requestedMember = Text(ctx, "workspaceId");
        if (isolation is not (null or "worktree" or "shared")) return Failed("isolation must be worktree, shared, or omitted.");
        if (isolation != "worktree" && requestedMember is not null) return Failed("workspaceId is only used with worktree isolation.");
        Workspace source = null, checkout = null;
        string memberId = null, expectedScope = null;
        IDisposable scopeLease = null;
        if (isolation == "worktree")
        {
            string approvedCommit = Text(ctx, "baseCommit");
            if (approvedCommit is null || approvedCommit.Length is not (40 or 64) || !approvedCommit.All(Uri.IsHexDigit))
                return Failed("The worktree base was not approved. Request interactive approval again.");
            if (!user.HasPermission(WebAPI.LLMAssistantAPI.PermToolShellExec)) return Failed("Worktree checkout can run repository hooks or filters and requires LLM Tool Shell Exec permission.");
            if (parent.Value<string>("mode") != "code" || parent["projectId"]?.Type != JTokenType.String
                || parent["projectRevision"]?.Type != JTokenType.Integer) return Failed("Worktree isolation needs a confirmed Code project chat.");
            expectedScope = ctx.ExpectedScope;
            scopeLease = WorkspaceOperationCoordinator.TryBegin(user, ctx.ThreadId, parent.Value<string>("workspace"), out string scopeError,
                requireCodeExpectation: true, expectedScope: expectedScope);
            if (scopeLease is null) return Failed(scopeError);
            (Workspace selectedSource, string memberError) = ProjectStore.ResolveMember(user, parent.Value<string>("projectId"), requestedMember, parent.Value<long>("projectRevision"));
            source = selectedSource;
            if (source is null) { scopeLease.Dispose(); return Failed(memberError); }
            memberId = source.Id;
            checkout = ProjectWorktrees.Resolve(user, parent, source);
            if (checkout is null) { scopeLease.Dispose(); return Failed("The parent workspace is unavailable or changed."); }
        }
        using IDisposable isolatedLease = scopeLease;
        (JObject child, string error) = SessionManager.CreateChild(user, parent, ctx.ModelId, new SessionManager.SpawnRequest(title, Text(ctx, "assistantId"), model, Text(ctx, "approvalMode"), tools, ctx.CallId, memberId),
            limits, SettingsService.GetMergedSettings(user));
        if (child is null)
        {
            return Failed(error);
        }
        string childId = child["id"].ToString();
        JObject createdTree = null;
        if (memberId is not null)
        {
            string nonce = child["worktreePending"]?.Value<string>("nonce");
            if (!user.HasPermission(WebAPI.LLMAssistantAPI.PermToolSessions) || !user.HasPermission(WebAPI.LLMAssistantAPI.PermCodeMode)
                || !user.HasPermission(WebAPI.LLMAssistantAPI.PermToolShellExec))
                return new JObject { ["success"] = false, ["id"] = childId, ["error"] = "Permission was revoked before checkout. The reserved session was not started." };
            (JObject record, string createError) = await ProjectWorktrees.Create(user, source, ctx.Ct, checkout, Text(ctx, "baseCommit"),
                () => user.HasPermission(WebAPI.LLMAssistantAPI.PermToolSessions));
            if (record is null)
                return new JObject { ["success"] = false, ["id"] = childId, ["error"] = createError + " The reserved session was not started; archive it after reviewing any partial Git worktree." };
            (JObject ready, string bindError) = SessionManager.CompleteIsolatedChild(user, ctx.ThreadId, childId, expectedScope, memberId, nonce, record);
            if (ready is null)
                return new JObject { ["success"] = false, ["id"] = childId, ["branch"] = record["branch"], ["error"] = bindError + " The worktree was preserved; inspect git worktree list before cleanup." };
            child = ready;
            createdTree = record;
        }
        string status = BackgroundTurnService.Start(ctx.Session, childId, prompt, limits);
        if (status is null) return new JObject { ["success"] = false, ["id"] = childId,
            ["error"] = "The session could not start because it is no longer available or is already working." + (createdTree is null ? "" : " Its saved worktree was preserved.") };
        JObject result = new()
        {
            ["success"] = true,
            ["id"] = childId,
            ["title"] = child["title"],
            ["status"] = status,
            ["note"] = "The session is working in the background. Use session_wait to wait for its report, or session_read to look at it.",
        };
        if (createdTree is not null)
        {
            result["worktree"] = new JObject { ["workspaceId"] = memberId, ["branch"] = createdTree["branch"]?.DeepClone(), ["baseCommit"] = createdTree["baseCommit"]?.DeepClone() };
            result["note"] += " The selected project member is isolated; other members remain shared.";
        }
        return result;
    }
}

/// <summary>Sends a message to a session. A session that is working takes it when its turn ends; an idle or finished one starts a new turn from it.</summary>
public sealed class SessionSendTool : SessionToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionSend;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Exec;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, SessionLimits limits, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        (JObject child, JObject missing) = Child(user, parent, ctx);
        if (child is null)
        {
            return Task.FromResult(missing);
        }
        string message = Text(ctx, "message");
        if (message is null)
        {
            return Task.FromResult(Failed("message is required."));
        }
        if (message.Length > SessionLimits.MaxPromptChars)
        {
            return Task.FromResult(Failed($"The message is too long (at most {SessionLimits.MaxPromptChars} characters)."));
        }
        string childId = child["id"].ToString();
        if (SessionManager.StatusOf(child) == SessionStatuses.Archived)
        {
            return Task.FromResult(Failed("That session is archived."));
        }
        // A working session takes the message when its turn ends; one that is not working starts a new turn from it. Starting can find the session just taken up by
        // another call, in which case the message waits like the first kind.
        JObject working = new() { ["success"] = true, ["id"] = childId, ["status"] = SessionManager.StatusOf(child), ["note"] = "The session is working. It will read your message when its current turn ends." };
        if (BackgroundTurnService.TryEnqueue(user, childId, message))
        {
            return Task.FromResult(working);
        }
        string status = BackgroundTurnService.Start(ctx.Session, childId, message, limits);
        if (status is null)
        {
            return Task.FromResult(BackgroundTurnService.TryEnqueue(user, childId, message) ? working : Failed("The session could not take the message; try again."));
        }
        return Task.FromResult(new JObject { ["success"] = true, ["id"] = childId, ["status"] = status });
    }
}

/// <summary>Lists the sessions the calling chat started, with how each is doing.</summary>
public sealed class SessionListTool : SessionToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionList;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        SessionManager.Reconcile(user, id => BackgroundTurnService.IsLive(user.UserID, id) || GenerationCancellationRegistry.IsActive(id));
        JArray sessions = [.. SessionManager.ChildrenOf(user, parent["id"].ToString())
            .Select(row => ThreadStorageService.GetThread(user, row["id"].ToString()))
            .Where(t => t is not null)
            .Select(SessionManager.Describe)];
        return Task.FromResult(new JObject { ["success"] = true, ["sessions"] = sessions });
    }
}

/// <summary>Reads a session: how it is doing, its report, and the end of its conversation.</summary>
public sealed class SessionReadTool : SessionToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionRead;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <inheritdoc/>
    public override Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return Task.FromResult(fail);
        }
        (JObject child, JObject missing) = Child(user, parent, ctx);
        if (child is null)
        {
            return Task.FromResult(missing);
        }
        int last = ctx.Args["last"]?.Type == JTokenType.Integer ? ctx.Args["last"].Value<int>() : 6;
        JObject result = SessionManager.Describe(child);
        result["success"] = true;
        result["recent"] = SessionManager.LastMessages(child, last);
        // The model has the report now, so it is not given it again at the next turn.
        SessionManager.ClearNotice(user, parent["id"].ToString(), child["id"].ToString());
        return Task.FromResult(result);
    }
}

/// <summary>Waits for a session to finish, up to a limit, and returns its report. Returns early when the session is waiting for the user, since nothing but the user can clear that.</summary>
public sealed class SessionWaitTool : SessionToolBase
{
    /// <summary>How often the session's state is looked at while waiting.</summary>
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(400);

    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionWait;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Read;

    /// <summary>A wait is meant to outlast the usual limit: it ends at its own, up to <see cref="SessionLimits.MaxWaitSeconds"/>, plus a little.</summary>
    public override TimeSpan TimeoutFor(JObject toolDef) => TimeSpan.FromSeconds(SessionLimits.MaxWaitSeconds + 30);

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return fail;
        }
        (JObject child, JObject missing) = Child(user, parent, ctx);
        if (child is null)
        {
            return missing;
        }
        int seconds = ctx.Args["timeoutSeconds"]?.Type == JTokenType.Integer ? Math.Clamp(ctx.Args["timeoutSeconds"].Value<int>(), 1, SessionLimits.MaxWaitSeconds) : 120;
        string childId = child["id"].ToString();
        string parentId = parent["id"].ToString();
        DateTime until = DateTime.UtcNow.AddSeconds(seconds);
        // While this chat waits it is not using one of the user's places, or a session that is itself a session could hold the place its own child needs.
        BackgroundTurnService.SetWaiting(user.UserID, parentId, true);
        try
        {
            while (true)
            {
                child = ThreadStorageService.GetThread(user, childId);
                if (child is null)
                {
                    return Failed("The session no longer exists.");
                }
                string status = SessionManager.StatusOf(child);
                if (SessionStatuses.IsActive(status) && WorkspaceOperationCoordinator.ScopesOverlap(user, parent, child))
                {
                    return Failed("This session shares your workspace and will run after your current turn finishes. End this turn before waiting for its report.");
                }
                bool stuck = SessionStatuses.IsActive(status) && !BackgroundTurnService.IsLive(user.UserID, childId) && !GenerationCancellationRegistry.IsActive(childId);
                if (stuck)
                {
                    SessionManager.FinishTurn(user, childId, SessionStatuses.Interrupted, "The server stopped before the session finished.");
                    continue;
                }
                if (!SessionStatuses.IsActive(status) || status == SessionStatuses.AwaitingApproval || DateTime.UtcNow >= until)
                {
                    JObject result = SessionManager.Describe(child);
                    result["success"] = true;
                    if (status == SessionStatuses.AwaitingApproval)
                    {
                        result["note"] = "The session is waiting for the user to allow one of its tool calls, which only the user can do (by opening the session). Carry on with something else, or stop it with session_stop.";
                    }
                    else if (SessionStatuses.IsActive(status))
                    {
                        result["note"] = $"The session was still working after {seconds} seconds. Wait again, or read it with session_read.";
                    }
                    else
                    {
                        SessionManager.ClearNotice(user, parentId, childId);
                    }
                    return result;
                }
                await Task.Delay(PollEvery, ctx.Ct);
            }
        }
        finally
        {
            BackgroundTurnService.SetWaiting(user.UserID, parentId, false);
        }
    }
}

/// <summary>Stops a session that is working (what it had is kept, and its status becomes idle).</summary>
public sealed class SessionStopTool : SessionToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionStop;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Write;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return fail;
        }
        (JObject child, JObject missing) = Child(user, parent, ctx);
        if (child is null)
        {
            return missing;
        }
        string childId = child["id"].ToString();
        bool stopped = await BackgroundTurnService.StopAsync(user, childId);
        ToolApprovals.Pending.CancelScope(user.UserID, childId);
        JObject now = ThreadStorageService.GetThread(user, childId);
        return new JObject { ["success"] = true, ["id"] = childId, ["wasRunning"] = stopped, ["status"] = SessionManager.StatusOf(now) };
    }
}

/// <summary>Puts a session away: stops it, hides it from the chat list, and frees its place among the chat's sessions. It stays on disk.</summary>
public sealed class SessionArchiveTool : SessionToolBase
{
    /// <inheritdoc/>
    public override string HandlerId => ToolConstants.SessionArchive;

    /// <inheritdoc/>
    public override ToolRisk Risk => ToolRisk.Write;

    /// <inheritdoc/>
    public override async Task<JObject> Execute(ToolExecutionContext ctx)
    {
        (User user, JObject parent, _, JObject fail) = Caller(ctx);
        if (fail is not null)
        {
            return fail;
        }
        (JObject child, JObject missing) = Child(user, parent, ctx);
        if (child is null)
        {
            return missing;
        }
        string childId = child["id"].ToString();
        await BackgroundTurnService.StopAsync(user, childId);
        ToolApprovals.Pending.CancelScope(user.UserID, childId);
        SessionManager.Archive(user, childId);
        SessionManager.ClearNotice(user, parent["id"].ToString(), childId);
        return new JObject { ["success"] = true, ["id"] = childId, ["status"] = SessionStatuses.Archived };
    }
}
