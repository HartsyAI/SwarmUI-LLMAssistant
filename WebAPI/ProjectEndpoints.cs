using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Personal code projects reference already-authorized workspaces; they do not grant folder access.</summary>
[API.APIClass("Personal code projects.")]
public static class ProjectEndpoints
{
    /// <summary>Lists this user's projects and their workspace IDs, including unavailable members.</summary>
    [API.APIDescription("Lists the current user's code projects.", "\"success\": true, \"projects\": []")]
    public static Task<JObject> LLMAssistantGetProjects(Session session)
    {
        (JArray projects, string error) = ProjectStore.List(session.User);
        return Task.FromResult(error is null
            ? new JObject { ["success"] = true, ["projects"] = projects }
            : new JObject { ["success"] = false, ["error"] = error });
    }

    /// <summary>Creates, updates or unlinks a project using an optimistic revision check.</summary>
    [API.APIDescription("Creates, updates or removes a personal code project; removing it never deletes workspace files.", "\"success\": true, \"project\": {}")]
    public static Task<JObject> LLMAssistantChangeProject(Session session, JObject rawInput)
    {
        (JObject project, string error) = ProjectStore.Change(session.User, rawInput?["command"] as JObject);
        return Task.FromResult(error is null
            ? new JObject { ["success"] = true, ["project"] = project }
            : new JObject { ["success"] = false, ["error"] = error });
    }

    /// <summary>Explicitly refreshes a project chat to an observed revision and selected authorized primary workspace.</summary>
    public static Task<JObject> LLMAssistantRefreshThreadProject(Session session, string threadId, string projectId, long expectedProjectRevision, string workspaceId, string expectedWorkspace)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Code projects are not available to this user." });
        if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(workspaceId) || expectedProjectRevision < 1)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Choose a project, current revision and workspace." });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string leaseError);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = leaseError });
        lock (SettingsService.SettingsLock)
        {
            (Workspace workspace, string error) = ProjectStore.ResolveMember(session.User, projectId, workspaceId, expectedProjectRevision);
            if (workspace is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
            JObject thread = ThreadStorageService.RefreshProject(session.User, threadId, projectId, expectedProjectRevision, expectedWorkspace, workspace.Id);
            return Task.FromResult(thread is null
                ? new JObject { ["success"] = false, ["error"] = "The chat or its project workspace changed. Refresh and try again." }
                : new JObject { ["success"] = true, ["thread"] = thread });
        }
    }
}
