using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Explicit worktree creation for a project chat.</summary>
[API.APIClass("Project worktrees.")]
public static class ProjectWorktreeEndpoints
{
    /// <summary>Creates an isolated checkout of the selected member's committed HEAD and attaches it to a project chat.</summary>
    [API.APIDescription("Creates a worktree for one project member and binds it to the current Code chat.", "\"success\": true, \"thread\": {}, \"worktree\": {}")]
    public static async Task<JObject> LLMAssistantCreateProjectWorktree(Session session, string threadId, string workspaceId, string expectedWorkspace, string expectedScope)
    {
        static JObject Fail(string message) => new() { ["success"] = false, ["error"] = message };
        User user = session?.User;
        if (user is null || !user.HasPermission(LLMAssistantAPI.PermCodeMode) || !user.MayCreateSessions)
            return Fail("Code projects are not available to this user.");
        if (Program.NoPersist) return Fail(ProjectWorktrees.NoPersistError);
        // Git checkout may run repository-configured filters and hooks, even if code_bash is disabled.
        if (!user.HasPermission(LLMAssistantAPI.PermToolShellExec))
            return Fail("Creating a worktree can run repository-configured checkout hooks or filters and requires the LLM Tool Shell Exec permission.");
        if (string.IsNullOrEmpty(workspaceId) || string.IsNullOrEmpty(expectedWorkspace) || string.IsNullOrEmpty(expectedScope))
            return Fail("Choose and confirm a project workspace.");
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(user, threadId, expectedWorkspace, out string error, expectedScope: expectedScope);
        if (lease is null) return Fail(error);
        JObject thread = ThreadStorageService.GetThread(user, threadId);
        if (thread?.Value<string>("mode") != "code" || string.IsNullOrEmpty(thread.Value<string>("projectId")))
            return Fail("Open a project Code chat first.");
        if (thread[ProjectWorktrees.Field] is JToken existing && existing is not JObject)
            return Fail("The saved worktree binding is invalid.");
        if ((thread[ProjectWorktrees.Field] as JObject)?[workspaceId] is not null)
            return Fail("This chat already has a worktree for that project member.");
        (Workspace source, string memberError) = ProjectStore.ResolveMember(user, thread.Value<string>("projectId"), workspaceId, thread.Value<long?>("projectRevision"));
        if (source is null) return Fail(memberError);
        (JObject checkedThread, string checkError) = SessionManager.ChangeScope(user, threadId, current => current);
        if (checkedThread is null) return Fail(checkError);
        (JObject record, string createError) = await ProjectWorktrees.Create(user, source, CancellationToken.None);
        if (record is null) return Fail(createError);
        JObject binding = (JObject)thread.DeepClone();
        JObject mappings = binding[ProjectWorktrees.Field] as JObject ?? new JObject();
        mappings[workspaceId] = record;
        binding[ProjectWorktrees.Field] = mappings;
        string newScope = WorkspaceScope.Compute(user, binding);
        if (newScope is null) return Fail("The worktree was created but its binding could not be verified; its files were left intact.");
        (JObject changed, string changeError) = SessionManager.ChangeScope(user, threadId, current =>
            ThreadStorageService.Mutate(user, threadId, saved =>
            {
                if (saved.Value<string>("scopeToken") != expectedScope || saved.Value<string>("projectId") != thread.Value<string>("projectId")) return false;
                saved[ProjectWorktrees.Field] = mappings.DeepClone();
                saved["scopeToken"] = newScope;
                ThreadStorageService.InvalidateChecks(saved);
                return true;
            }));
        if (changed is null) return Fail((changeError ?? "The chat changed.") + " The new worktree was left intact.");
        return new JObject { ["success"] = true, ["thread"] = changed,
            ["worktree"] = new JObject { ["workspaceId"] = workspaceId, ["branch"] = record["branch"]?.DeepClone(), ["baseCommit"] = record["baseCommit"]?.DeepClone() } };
    }
}
