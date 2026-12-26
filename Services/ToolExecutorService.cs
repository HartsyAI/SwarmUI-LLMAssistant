using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Hartsy.Extensions.LLMAssistant.Services.Hooks;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Validates and executes tools by ID with args. Wraps exceptions into structured error results.</summary>
public static class ToolExecutorService
{
    /// <summary>Default single-folder project agents to an approved worktree; multi-folder projects require an explicit choice.</summary>
    internal static string DefaultAgentIsolation(JObject parent, JObject project, JObject args)
    {
        if (parent?.Value<string>("mode") != "code" || string.IsNullOrEmpty(parent.Value<string>("projectId"))
            || args?["isolation"] is JToken value && value.Type != JTokenType.Null && (value.Type != JTokenType.String || !string.IsNullOrWhiteSpace(value.Value<string>()))) return null;
        if (args?["workspaceId"] is JToken member && member.Type != JTokenType.Null && !string.IsNullOrWhiteSpace(member.ToString()))
            return "Choose worktree isolation when specifying a project folder.";
        if (project?["members"] is not JArray members || members.Count == 0)
            return "The project folders are unavailable. Review the project before starting a coding session.";
        if (members.Count != 1)
            return "Choose a project folder for a worktree, or explicitly choose shared workspace. Other project folders remain shared.";
        string workspace = members[0]?.Value<string>("workspaceId");
        if (string.IsNullOrEmpty(workspace)) return "The project's folder is unavailable. Review the project before starting a coding session.";
        args["isolation"] = "worktree";
        args["workspaceId"] = workspace;
        return null;
    }
    /// <summary>Maps built-in tool <b>handler IDs</b> to the permission required to execute them.
    /// Keyed on the handler (the code that actually runs), not the tool definition's id alias —
    /// otherwise a user could define a custom tool <c>{ id: "harmless", handlerId: "shell_exec" }</c>
    /// and bypass the shell_exec permission gate. Custom handlers (no entry here) require an
    /// explicit entry to run; if none, the tool runs with no permission gate beyond enable-state.</summary>
    private static readonly Dictionary<string, PermInfo> HandlerPermissions = new()
    {
        [ToolConstants.GenerateImage] = LLMAssistantAPI.PermToolGenerateImage,
        [ToolConstants.CreateImagePreset] = LLMAssistantAPI.PermToolCreateImagePreset,
        [ToolConstants.CaptionImage] = LLMAssistantAPI.PermToolVision,
        [ToolConstants.FuseImageDescriptions] = LLMAssistantAPI.PermToolVision,
        [ToolConstants.BatchCaptionFolder] = LLMAssistantAPI.PermToolVision,
        [ToolConstants.WebSearch] = LLMAssistantAPI.PermToolWebSearch,
        [ToolConstants.FileRead] = LLMAssistantAPI.PermToolFileRead,
        [ToolConstants.FileList] = LLMAssistantAPI.PermToolFileRead,
        [ToolConstants.FileWrite] = LLMAssistantAPI.PermToolFileWrite,
        [ToolConstants.HttpRequest] = LLMAssistantAPI.PermToolHttpRequest,
        [ToolConstants.ShellExec] = LLMAssistantAPI.PermToolShellExec,
        [ToolConstants.MemoryWrite] = LLMAssistantAPI.PermToolMemory,
        [ToolConstants.MemoryRead] = LLMAssistantAPI.PermToolMemory,
        [ToolConstants.SwarmDocs] = LLMAssistantAPI.PermToolSwarmDocs,
        [ToolConstants.ListImageModels] = LLMAssistantAPI.PermToolImageCatalog,
        [ToolConstants.ListLoras] = LLMAssistantAPI.PermToolImageCatalog,
        [ToolConstants.ListWildcards] = LLMAssistantAPI.PermToolImageCatalog,
        [ToolConstants.ListPresets] = LLMAssistantAPI.PermToolImageCatalog,
        [ToolConstants.SetLedProfile] = LLMAssistantAPI.PermToolDeviceAction,
        [ToolConstants.SetVolume] = LLMAssistantAPI.PermToolDeviceAction,
        [ToolConstants.MuteMic] = LLMAssistantAPI.PermToolDeviceAction,
        [ToolConstants.Mcp] = LLMAssistantAPI.PermToolMcp,
        [ToolConstants.Skill] = LLMAssistantAPI.PermToolSkills,
        [ToolConstants.SessionStart] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionSend] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionList] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionRead] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionWait] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionStop] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SessionArchive] = LLMAssistantAPI.PermToolSessions,
        [ToolConstants.SearchKnowledge] = LLMAssistantAPI.PermToolKnowledge,
        [ToolConstants.ScheduleCreate] = LLMAssistantAPI.PermToolSchedules,
        [ToolConstants.ScheduleList] = LLMAssistantAPI.PermToolSchedules,
        [ToolConstants.ScheduleCancel] = LLMAssistantAPI.PermToolSchedules,
    };

    static ToolExecutorService()
    {
        foreach (string id in ToolConstants.CodeIds)
        {
            HandlerPermissions[id] = LLMAssistantAPI.PermCodeMode;
        }
        foreach (string id in ToolConstants.TaskIds)
        {
            HandlerPermissions[id] = LLMAssistantAPI.PermToolSchedules;
        }
    }

    /// <summary>The permission a handler needs to run, or null when it needs none beyond being enabled. The same table <see cref="ExecuteTool"/> checks, so a report about who may run what
    /// cannot disagree with what actually happens.</summary>
    public static PermInfo RequiredPermission(string handlerId) => ToolRegistryService.GetHandler(handlerId) is Tools.BuiltIn.CodeToolBase ? LLMAssistantAPI.PermCodeMode
        : handlerId is not null && HandlerPermissions.TryGetValue(handlerId, out PermInfo permission) ? permission : null;

    /// <summary>Executes a tool by ID with the given arguments and request context. <paramref name="gate"/> is the turn's approval gate
    /// (null for a call the user made themselves, which is never gated), <paramref name="callId"/> is the model's id for the call and
    /// <paramref name="hooks"/> is the turn's hooks (null for a call the user made themselves, which hooks never touch).</summary>
    public static async Task<JObject> ExecuteTool(string toolId, JObject args, Session session, string assistantId = null, string threadId = null, string modelId = null, CancellationToken ct = default,
        ToolApprovalGate gate = null, string callId = null, ToolHookRunner hooks = null, Action<string, string> output = null, string expectedScope = null)
    {
        // Whether the call still has to pass the approval gate (its pre hooks run first, and the gate may wait for the user): a Stop then ends a
        // call that was never allowed to run.
        bool unapproved = false;
        try
        {
            JObject tool = ToolRegistryService.GetTool(toolId, user: session?.User);
            if (tool is null)
            {
                return Error($"Tool not found: {toolId}");
            }
            if (tool["enabled"]?.Value<bool>() == false)
            {
                return Error($"Tool is disabled: {toolId}");
            }
            // Enforce the assistant's resolved allowlist (null assistantId = dev "Run Test", perms only).
            // ToolsEnabled is deliberately not checked: the per-thread toggle may override it on.
            if (!string.IsNullOrEmpty(assistantId))
            {
                ResolvedAssistant resolved = AssistantResolver.Resolve(assistantId, session?.User);
                if (!resolved.EnabledToolIds.Contains(toolId) && !CodeModeService.GrantsTool(toolId, session?.User, threadId) && !PromptAssets.PromptAssetService.GrantsTool(toolId, session?.User, threadId) && !Tools.BuiltIn.RecallHistoryTool.GrantsTool(toolId, session?.User, threadId))
                {
                    return Error($"Tool '{toolId}' is not enabled for assistant '{assistantId}'.");
                }
                // A session the assistant started has its own, narrower list, fixed when it was made.
                if (!Sessions.SessionManager.AllowsTool(session?.User, threadId, toolId))
                {
                    return Error($"Tool '{toolId}' is not available to this session.");
                }
            }
            string handlerId = tool["handlerId"]?.ToString();
            if (Schedules.TaskBudget.NestedModel(handlerId) && session?.User is User taskUser && !string.IsNullOrEmpty(threadId)
                && ThreadStorageService.GetThread(taskUser, threadId)?.Value<bool>("taskBudgeted") == true)
            {
                return Error("A task with a model budget cannot use tools that make separate model calls.");
            }
            ToolHandler handler = ToolRegistryService.GetHandler(handlerId);
            if (handler is null)
            {
                return Error($"No handler registered for tool: {toolId} (handlerId={handlerId})");
            }
            // Extensions may register a workspace-backed handler under any ID. Code permission is tied to behavior, not a naming convention.
            if (handler is Tools.BuiltIn.CodeToolBase && (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode)))
                return Error("You do not have permission to use Code tools. Ask an admin to grant LLM Code Mode.");
            // A standalone retry or voice call has no confirmed workspace identity. Never silently run it in the default folder.
            if (handler is Tools.BuiltIn.CodeToolBase and not Tools.BuiltIn.CodeTodoTool && string.IsNullOrEmpty(threadId))
                return Error("Workspace tools need a chat with a confirmed workspace. Open a chat and run the tool there.");
            // Check the resolved handler too: an alias or a saved session from an older version can
            // otherwise reach a control tool that is no longer offered to that kind of session.
            if (Schedules.ScheduleRules.BarredFromTasks.Contains(handlerId) && session?.User is User owner && !string.IsNullOrEmpty(threadId))
            {
                JObject thread = ThreadStorageService.GetThread(owner, threadId);
                if (thread?["taskRunId"] is not null || Sessions.SessionManager.IsSession(thread) && (!ToolConstants.SessionIds.Contains(handlerId)
                    || ThreadStorageService.GetThread(owner, thread[Sessions.SessionFields.Parent].ToString())?[Schedules.ScheduleFields.HostMarker] is not null))
                {
                    return Error("This tool is not available to background runs.");
                }
            }
            // Per-handler permission check. Keyed on handlerId so custom tool aliases can't
            // escape the perm gate of the underlying handler.
            if (HandlerPermissions.TryGetValue(handlerId, out PermInfo requiredPerm))
            {
                User user = session?.User;
                if (user is null || !user.HasPermission(requiredPerm))
                {
                    Logs.Warning($"[LLMAssistant] User {(user?.UserID ?? "<none>")} lacks permission '{requiredPerm.ID}' to run handler {handlerId} (via tool {toolId})");
                    return Error($"You do not have permission to use the '{toolId}' tool (handler: {handlerId}). Ask an admin to grant '{requiredPerm.DisplayName}'.");
                }
            }
            // Apply the default before policy hooks so they can inspect or deny the actual requested isolation.
            bool projectAgentIsolationSelected = false;
            if (handler is Tools.BuiltIn.SessionStartTool && session?.User is not null && !string.IsNullOrEmpty(threadId))
            {
                JObject parent = ThreadStorageService.GetThread(session.User, threadId);
                JObject project = null;
                if (parent?.Value<string>("mode") == "code" && parent.Value<string>("projectId") is { Length: > 0 } projectId)
                    (project, _) = ProjectStore.Get(session.User, projectId);
                args ??= new JObject();
                if (DefaultAgentIsolation(parent, project, args) is string defaultError) return Error(defaultError);
                projectAgentIsolationSelected = parent?.Value<string>("mode") == "code" && !string.IsNullOrEmpty(parent.Value<string>("projectId"))
                    && args["isolation"]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace(args.Value<string>("isolation"));
            }
            // Pre hooks: policy written by an admin or the user. They run after permissions (so a user who may not run the tool is not
            // told about it by a hook) and before validation and approval, and can refuse the call, change its arguments or force the
            // user to be asked.
            bool forceAsk = false;
            List<string> hookNotes = [];
            unapproved = gate is not null;
            if (hooks is { IsEmpty: false })
            {
                PreHookOutcome pre = await hooks.PreAsync(toolId, handlerId, args, ct);
                if (pre.Denied)
                {
                    JObject blocked = new() { ["success"] = false, ["denied"] = true, ["deniedBy"] = "hook", ["hook"] = pre.HookName, ["error"] = pre.Message };
                    AuditLogService.RecordToolCall(handlerId, toolId, session?.User, assistantId, threadId, args, blocked);
                    return blocked;
                }
                args = pre.Arguments;
                forceAsk = pre.ForceAsk;
                hookNotes.AddRange(pre.Notes);
            }
            if (projectAgentIsolationSelected && (args?["isolation"] is null or { Type: JTokenType.Null }
                || args["isolation"].Type == JTokenType.String && string.IsNullOrWhiteSpace(args.Value<string>("isolation"))))
                return Error("The session isolation choice was removed by a policy hook. Choose worktree or shared explicitly.");
            // Basic validation: ensure required params are present
            string validationError = ValidateArgs(tool["parameters"] as JObject, args);
            if (validationError is not null)
            {
                return Error(validationError);
            }
            if (handler.ValidateCall(tool, args) is string handlerError)
            {
                return Error(handlerError);
            }
            Workspace selectedWorkspace = null;
            string grantScope = null;
            string selectedRoot = null;
            if (handler is Tools.BuiltIn.CodeToolBase && handler is not Tools.BuiltIn.CodeTodoTool)
            {
                if (ValidateWorkspaceScope(session, threadId, expectedScope) is JObject scopeError) return scopeError;
                ToolExecutionContext scope = new() { Args = args ?? new JObject(), Session = session, ThreadId = threadId };
                selectedWorkspace = Tools.BuiltIn.CodeToolBase.GetWorkspace(scope, out JObject scopeFailure);
                if (selectedWorkspace is null) return scopeFailure;
                // The exact member is part of the approval request, even for a single-root project.
                args ??= new JObject();
                args["workspaceId"] = selectedWorkspace.Id;
                selectedRoot = PathSandbox.RealPath(Path.GetFullPath(selectedWorkspace.Root));
                JObject scopedThread = string.IsNullOrEmpty(threadId) ? null : ThreadStorageService.GetThread(session.User, threadId);
                grantScope = new JArray(selectedWorkspace.Id, selectedRoot,
                    scopedThread?["projectId"]?.DeepClone(), scopedThread?["projectRevision"]?.DeepClone(), scopedThread?["scopeToken"]?.DeepClone()).ToString(Newtonsoft.Json.Formatting.None);
            }
            bool isolatedSession = handler is Tools.BuiltIn.SessionStartTool && args?["isolation"]?.Type == JTokenType.String
                && args.Value<string>("isolation")?.Trim() == "worktree";
            if (isolatedSession && (session?.User?.HasPermission(WebAPI.LLMAssistantAPI.PermToolShellExec) != true || gate?.InteractiveChat != true))
                return Error("An isolated session requires shell permission and an interactive approval in chat.");
            if (isolatedSession && ValidateWorkspaceScope(session, threadId, expectedScope) is JObject isolationScopeError) return isolationScopeError;
            if (isolatedSession)
            {
                if (SwarmUI.Core.Program.NoPersist) return Error(ProjectWorktrees.NoPersistError);
                if (args["workspaceId"] is JToken selectedId && selectedId.Type != JTokenType.String) return Error("workspaceId must be a string.");
                JObject parent = ThreadStorageService.GetThread(session.User, threadId);
                (Workspace checkout, string memberError) = ProjectWorktrees.ResolveMember(session.User, parent, args.Value<string>("workspaceId")?.Trim());
                if (checkout is null) return Error(memberError);
                (string commit, string headError) = await ProjectWorktrees.Head(checkout, ct);
                if (headError is not null) return Error(headError);
                // These are computed by the server, not trusted model arguments, and are shown in the approval.
                args["workspaceId"] = checkout.Id;
                args["baseCommit"] = commit;
            }
            if (isolatedSession) forceAsk = true;
            // Approval: ask the user (or refuse, in plan mode) before anything that changes something. Placed after permissions, so a user who may
            // not run the tool is never asked, and before the rate limit, so a refused call does not use up the budget. Waiting here is not
            // part of the tool's own timeout, which starts below.
            if (gate is not null)
            {
                // A call that is riskier than its tool usually is (wildcard samples) is always asked about: "allow for this chat" was given for the usual calls.
                ToolRisk callRisk = handler.RiskForCall(tool, args);
                if (handler is Tools.BuiltIn.AssistantTaskTool taskTool)
                {
                    forceAsk |= taskTool.NeedsApproval(session?.User, threadId, args, gate);
                }
                JObject refusal = await gate.CheckAsync(toolId, callRisk, args, callId, ct, forceAsk || callRisk != handler.RiskFor(tool), grantScope, selectedWorkspace?.Id);
                unapproved = false;
                if (refusal is not null)
                {
                    AuditLogService.RecordToolCall(handlerId, toolId, session?.User, assistantId, threadId, args, refusal);
                    return refusal;
                }
            }
            if (selectedWorkspace is not null)
            {
                if (ValidateWorkspaceScope(session, threadId, expectedScope) is JObject scopeError) return scopeError;
                ToolExecutionContext scope = new() { Args = args, Session = session, ThreadId = threadId };
                Workspace current = Tools.BuiltIn.CodeToolBase.GetWorkspace(scope, out JObject scopeFailure);
                if (current is null) return scopeFailure;
                if (current.Id != selectedWorkspace.Id || !string.Equals(PathSandbox.RealPath(Path.GetFullPath(current.Root)), selectedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return Error("The workspace changed while approval was pending. Please try again.");
            }
            if (isolatedSession && ValidateWorkspaceScope(session, threadId, expectedScope) is JObject isolationChanged) return isolationChanged;
            if (isolatedSession && (session?.User?.HasPermission(LLMAssistantAPI.PermToolSessions) != true
                || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode) || !session.User.HasPermission(LLMAssistantAPI.PermToolShellExec)))
                return Error("Session, Code Mode or shell permission was revoked while approval was pending.");
            // Permission may have been revoked while a hook or approval was waiting. Recheck every
            // Code handler, including aliases and noninteractive calls, just before it can run.
            if (handler is Tools.BuiltIn.CodeToolBase && (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode)))
                return Error("You do not have permission to use Code tools. Ask an admin to grant LLM Code Mode.");
            // Per-user-per-hour rate limit. Applied AFTER perms so a permission-denied caller
            // doesn't poison their own rate budget. No-op for handlers without a default limit
            // and for users who explicitly disabled the limit via their tool config.
            (bool allowed, int limit, int currentCount, TimeSpan retryAfter) = ToolRateLimitService.TryAcquire(session?.User, handlerId);
            if (!allowed)
            {
                int retryMinutes = (int)Math.Ceiling(retryAfter.TotalMinutes);
                if (retryMinutes < 1) { retryMinutes = 1; }
                Logs.Warning($"[LLMAssistant] Rate limit hit for user {session?.User?.UserID ?? "<none>"} on handler {handlerId} ({currentCount}/{limit}/hr).");
                return new JObject
                {
                    ["success"] = false,
                    ["error"] = $"Rate limit exceeded for '{toolId}' ({limit}/hour). Try again in ~{retryMinutes} minute{(retryMinutes == 1 ? "" : "s")}.",
                    ["rateLimited"] = true,
                    ["retryAfterSeconds"] = (int)retryAfter.TotalSeconds,
                };
            }
            Logs.Debug($"[LLMAssistant] Executing tool {toolId} (handler {handlerId}, assistant {assistantId ?? "<none>"}) with args: {args?.ToString(Newtonsoft.Json.Formatting.None)}");
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(handler.TimeoutFor(tool));
            ToolExecutionContext context = new()
            {
                Args = args ?? new JObject(),
                Session = session,
                AssistantId = assistantId,
                ThreadId = threadId,
                ModelId = modelId,
                ApprovalMode = gate?.Mode,
                ExpectedScope = expectedScope,
                ToolId = toolId,
                CallId = callId,
                ToolDef = tool,
                Ct = timeoutCts.Token,
                Output = output
            };
            JObject result = await handler.Execute(context);
            if (result is null)
            {
                result = Error("Tool returned null result.");
            }
            if (result["success"] is null)
            {
                result["success"] = true;
            }
            if (selectedWorkspace is not null) result["workspaceId"] = selectedWorkspace.Id;
            // Post hooks see the finished result and can add notes to it. A note travels with the result, so the model reads it next round.
            if (hooks is { IsEmpty: false })
            {
                hookNotes.AddRange(await hooks.PostAsync(toolId, handlerId, args, result, ct));
            }
            if (hookNotes.Count > 0)
            {
                result["hookNotes"] = new JArray(hookNotes);
            }
            // Audit the call after execution so we capture the outcome (success/failure + error).
            // No-op for non-audited handlers and when the audit flag is off.
            AuditLogService.RecordToolCall(handlerId, toolId, session?.User, assistantId, threadId, args, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            JObject cancelled = Error("Tool execution timed out or was cancelled.");
            if (unapproved)
            {
                cancelled["unfinished"] = true;
            }
            // Still audit cancellations — long-running shell/file operations that get killed are
            // exactly the events an admin would want to see post-incident.
            AuditLogService.RecordToolCall(GetHandlerIdSafe(toolId, session), toolId, session?.User, assistantId, threadId, args, cancelled);
            return cancelled;
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Tool {toolId} threw: {ex.Message}");
            JObject err = Error(ex.Message);
            AuditLogService.RecordToolCall(GetHandlerIdSafe(toolId, session), toolId, session?.User, assistantId, threadId, args, err);
            return err;
        }
    }

    /// <summary>Best-effort handler-id lookup for the audit path on the exception branches.
    /// We've already left the scope where handlerId was a local, so re-resolve. Returns empty
    /// string on any failure so the audit call is still a safe no-op.</summary>
    private static string GetHandlerIdSafe(string toolId, Session session)
    {
        try { return ToolRegistryService.GetTool(toolId, user: session?.User)?["handlerId"]?.ToString() ?? ""; }
        catch { return ""; }
    }

    /// <summary>Recheck live filesystem identities before resolving a tool and after any approval wait.</summary>
    private static JObject ValidateWorkspaceScope(Session session, string threadId, string expectedScope)
    {
        if (string.IsNullOrEmpty(threadId)) return null;
        JObject thread = ThreadStorageService.GetThread(session?.User, threadId);
        if (thread is null) return Error("This chat is no longer available. Reopen it before using Code tools.");
        string saved = thread.Value<string>("scopeToken");
        string mode = thread.Value<string>("mode");
        string current = mode == "code" ? WorkspaceScope.Compute(session?.User, thread) : WorkspaceScope.ComputeForCodeTools(session?.User, thread);
        if (string.IsNullOrEmpty(saved) || saved != current || mode != "code" && string.IsNullOrEmpty(expectedScope)
            || !string.IsNullOrEmpty(expectedScope) && expectedScope != saved)
            return Error("This chat's workspace changed. Reopen and review it before using Code tools.");
        return null;
    }

    private static JObject Error(string message)
    {
        return new JObject
        {
            ["success"] = false,
            ["error"] = message
        };
    }

    private static string ValidateArgs(JObject schema, JObject args)
    {
        if (schema is null)
        {
            return null;
        }
        if (schema["required"] is JArray required)
        {
            foreach (JToken req in required)
            {
                string name = req.ToString();
                if (args is null || args[name] is null || args[name].Type == JTokenType.Null)
                {
                    return $"Missing required parameter: {name}";
                }
            }
        }
        return null;
    }
}
