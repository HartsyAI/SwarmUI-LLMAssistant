using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Confirms workspace access for Code handlers explicitly enabled on an ordinary Chat assistant.</summary>
public static class ChatCodeScopeEndpoints
{
    private static JObject Fail(string message) => new() { ["success"] = false, ["error"] = message };

    private static bool HasCodeHandlers(Session session, JObject thread, string forceToolId = "")
    {
        if (!session.User.HasPermission(LLMAssistantAPI.PermCodeMode)) return false;
        if (!string.IsNullOrEmpty(forceToolId))
        {
            JObject direct = ToolRegistryService.GetTool(forceToolId, user: session.User);
            return direct?["enabled"]?.Value<bool?>() != false && ToolRegistryService.GetHandler(direct?.Value<string>("handlerId")) is CodeToolBase and not CodeTodoTool;
        }
        JObject settings = SettingsService.GetMergedSettings(session.User);
        string assistant = thread.Value<string>("assistantId");
        if (!ChatEndpoints.EffectiveToolsEnabled(thread, assistant, settings, session.User)) return false;
        List<JObject> tools = SessionManager.NarrowTools(ToolRegistryService.GetEnabledTools(assistant, settings, session.User), thread);
        return tools.Any(tool => ToolRegistryService.GetHandler(tool.Value<string>("handlerId")) is CodeToolBase and not CodeTodoTool);
    }

    private static JObject Candidate(User user, JObject thread)
    {
        if (WorkspaceService.ResolveForThread(user, thread) is null) return null;
        JObject preview = (JObject)thread.DeepClone();
        preview["mode"] = "code";
        preview.Remove("scopeToken");
        WorkspaceScope.ForClient(user, preview);
        if (preview["scopeCandidate"]?.Type != JTokenType.String || preview["scopeCandidateFolders"] is not JArray folders
            || folders.Count == 0 || folders.Any(folder => folder["path"]?.Type != JTokenType.String)) return null;
        return preview;
    }

    /// <summary>Reports whether the current Chat's explicitly enabled Code tools need workspace confirmation.</summary>
    public static Task<JObject> LLMAssistantPreviewChatCodeScope(Session session, string threadId, string expectedWorkspace, string expectedScope = "", string forceToolId = "")
    {
        if (session?.User is null) return Task.FromResult(Fail("Authentication required."));
        JObject initial = ThreadStorageService.GetThread(session.User, threadId);
        if (initial?.Value<string>("mode") != "chat") return Task.FromResult(Fail("This is not a Chat conversation."));
        if (!HasCodeHandlers(session, initial, forceToolId)) return Task.FromResult(new JObject { ["success"] = true, ["hasCodeTools"] = false, ["needsConfirmation"] = false });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string error, requireCodeExpectation: false, allowStaleScope: true);
        if (lease is null) return Task.FromResult(Fail(error));
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread?.Value<string>("mode") != "chat") return Task.FromResult(Fail("This is not a Chat conversation."));
        if (!HasCodeHandlers(session, thread, forceToolId)) return Task.FromResult(new JObject { ["success"] = true, ["hasCodeTools"] = false, ["needsConfirmation"] = false });
        if ((thread.Value<string>("scopeToken") ?? "") != (expectedScope ?? "")) return Task.FromResult(Fail("This chat's workspace changed. Reopen the chat."));
        JObject preview = Candidate(session.User, thread);
        if (preview is null) return Task.FromResult(Fail("The chat's workspace or project is unavailable. Review it in Code mode."));
        string candidate = preview.Value<string>("scopeCandidate");
        return Task.FromResult(new JObject { ["success"] = true, ["hasCodeTools"] = true, ["needsConfirmation"] = candidate != (expectedScope ?? ""),
            ["scopeCandidate"] = candidate, ["folders"] = preview["scopeCandidateFolders"] });
    }

    /// <summary>Binds the exact previewed folders after the user explicitly confirms them.</summary>
    public static Task<JObject> LLMAssistantBindChatCodeScope(Session session, string threadId, string expectedWorkspace, string expectedScope, string expectedCandidateScope)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode)) return Task.FromResult(Fail("Code mode is not available."));
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string error, requireCodeExpectation: false, allowStaleScope: true);
        if (lease is null) return Task.FromResult(Fail(error));
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread?.Value<string>("mode") != "chat" || (thread.Value<string>("scopeToken") ?? "") != (expectedScope ?? ""))
            return Task.FromResult(Fail("This chat changed. Reopen it before confirming."));
        JObject preview = Candidate(session.User, thread);
        if (preview is null || preview.Value<string>("scopeCandidate") != expectedCandidateScope)
            return Task.FromResult(Fail("The workspace changed. Review it again."));
        JObject saved = ThreadStorageService.Mutate(session.User, threadId, current =>
        {
            if (current.Value<string>("mode") != "chat" || (current.Value<string>("scopeToken") ?? "") != (expectedScope ?? "")
                || (current.Value<string>("workspace") ?? "user:default") != (thread.Value<string>("workspace") ?? "user:default")) return false;
            current["scopeToken"] = expectedCandidateScope;
            return true;
        });
        return Task.FromResult(saved is null ? Fail("This chat changed. Reopen it before confirming.") : new JObject { ["success"] = true, ["scopeToken"] = saved["scopeToken"] });
    }
}
