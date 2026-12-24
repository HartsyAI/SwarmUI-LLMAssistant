using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Explicit recovery of old change journals without applying their saved baselines.</summary>
public static class LegacyJournalEndpoints
{
    private static Workspace ForChat(Session session, string threadId)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode)) return null;
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread?.Value<string>("mode") is not ("code" or "chat") || !WorkspaceScope.IsChatCodeScopeCurrent(session.User, thread)) return null;
        return WorkspaceService.ResolveForThread(session.User, thread);
    }

    /// <summary>Inspects the original journal and displays the exact current folder before confirmation.</summary>
    public static Task<JObject> LLMAssistantInspectLegacyJournal(Session session, string threadId, string expectedWorkspace, string expectedScope)
    {
        if (string.IsNullOrEmpty(expectedScope)) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm this chat's workspace first." });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBegin(session?.User, threadId, expectedWorkspace, out string error,
            requireCodeExpectation: true, expectedScope: expectedScope);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        Workspace workspace = ForChat(session, threadId);
        if (workspace is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This code workspace is unavailable." });
        JObject candidate = ChangeJournalService.InspectLegacy(session.User, threadId, workspace, expectedScope);
        return Task.FromResult(candidate is null
            ? new JObject { ["success"] = true, ["available"] = false }
            : new JObject { ["success"] = true, ["available"] = true, ["journal"] = candidate });
    }

    /// <summary>Binds only the inspected journal after user confirmation; never restores any files.</summary>
    public static Task<JObject> LLMAssistantRecoverLegacyJournal(Session session, string threadId, string expectedWorkspace, string expectedScope, string candidate, bool confirmed = false)
    {
        if (string.IsNullOrEmpty(expectedScope)) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm this chat's workspace first." });
        if (!confirmed) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm the exact folder before recovering the journal." });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session?.User, threadId, expectedWorkspace, out string error, expectedScope: expectedScope);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        Workspace workspace = ForChat(session, threadId);
        if (workspace is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This code workspace is unavailable." });
        string failure = ChangeJournalService.RecoverLegacy(session.User, threadId, workspace, expectedScope, candidate);
        return Task.FromResult(failure is null
            ? new JObject { ["success"] = true }
            : new JObject { ["success"] = false, ["error"] = failure });
    }
}
