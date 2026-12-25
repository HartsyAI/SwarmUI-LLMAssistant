using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Personal code projects reference already-authorized workspaces; they do not grant folder access.</summary>
[API.APIClass("Personal code projects.")]
public static class ProjectEndpoints
{
    /// <summary>After reviewing the target, detach a project chat to one authorized standalone workspace.</summary>
    public static Task<JObject> LLMAssistantDetachThreadProject(Session session, string threadId, string expectedProjectId,
        string workspaceId, string expectedWorkspace, string expectedScope, string expectedTargetScope, string expectedUnboundSource = null)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Code projects are not available to this user." });
        if (string.IsNullOrEmpty(expectedProjectId) || string.IsNullOrEmpty(workspaceId) || string.IsNullOrEmpty(expectedTargetScope))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Choose and review a standalone workspace." });
        string error;
        using IDisposable lease = string.IsNullOrEmpty(expectedScope)
            ? WorkspaceOperationCoordinator.TryBeginUnboundProjectDetach(session.User, threadId, expectedWorkspace, expectedUnboundSource, out error)
            : WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out error, expectedScope: expectedScope, allowStaleScope: true);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        JObject binding = ThreadStorageService.GetThread(session.User, threadId);
        if (binding?[ProjectWorktrees.Field] is not null)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "This chat has worktrees. Start a new standalone chat; the existing worktree files will be preserved." });
        if (binding?.Value<string>("mode") != "code" || binding.Value<string>("projectId") != expectedProjectId
            || WorkspaceService.Resolve(session.User, workspaceId == "user:default" ? "" : workspaceId) is null)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "The chat or target workspace is unavailable." });
        string savedScope = binding.Value<string>("scopeToken");
        binding.Remove("projectId");
        binding.Remove("projectRevision");
        binding["workspace"] = workspaceId;
        string token = WorkspaceScope.Compute(session.User, binding);
        if (token is null || token != expectedTargetScope)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "The target workspace changed. Review it again." });
        (JObject detached, string dependencyError) = SessionManager.ChangeScope(session.User, threadId,
            current => string.IsNullOrEmpty(expectedScope) && WorkspaceScope.UnboundProjectCandidate(current) != expectedUnboundSource
                ? null : ThreadStorageService.DetachProject(session.User, threadId, expectedProjectId, savedScope, workspaceId, token));
        return Task.FromResult(detached is null ? new JObject { ["success"] = false, ["error"] = dependencyError }
            : new JObject { ["success"] = true, ["thread"] = detached });
    }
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
    public static Task<JObject> LLMAssistantRefreshThreadProject(Session session, string threadId, string projectId, long expectedProjectRevision, string workspaceId, string expectedWorkspace, string expectedScope = null, string expectedTargetScope = null)
    {
        if (session?.User is null || !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Code projects are not available to this user." });
        if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(workspaceId) || expectedProjectRevision < 1)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Choose a project, current revision and workspace." });
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(session.User, threadId, expectedWorkspace, out string leaseError, expectedScope: expectedScope, allowStaleScope: true);
        if (lease is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = leaseError });
        // The exclusive workspace lease also reserves the shared root/project registry.
        (Workspace workspace, string error) = ProjectStore.ResolveMember(session.User, projectId, workspaceId, expectedProjectRevision);
        if (workspace is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        JObject binding = ThreadStorageService.GetThread(session.User, threadId);
        if (binding is null || binding.Value<string>("projectId") != projectId) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Chat project changed." });
        bool revisionChanged = binding["projectRevision"]?.Type != JTokenType.Integer || binding.Value<long?>("projectRevision") != expectedProjectRevision;
        binding["workspace"] = workspace.Id;
        binding["projectRevision"] = expectedProjectRevision;
        string scopeToken = WorkspaceScope.Compute(session.User, binding);
        if (scopeToken is null) return Task.FromResult(new JObject { ["success"] = false, ["error"] = "The project scope could not be bound." });
        if ((revisionChanged || WorkspaceScope.NeedsRootConfirmation(session.User, binding)) && scopeToken != expectedTargetScope)
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "Confirm the target project folders before refreshing this chat." });
        JObject current = ThreadStorageService.GetThread(session.User, threadId);
        if (current?.Value<string>("workspace") == workspace.Id && current.Value<long?>("projectRevision") == expectedProjectRevision
            && current.Value<string>("scopeToken") == scopeToken)
            return Task.FromResult(new JObject { ["success"] = true, ["thread"] = current });
        (JObject thread, string changeError) = SessionManager.ChangeScope(session.User, threadId,
            _ => ThreadStorageService.RefreshProject(session.User, threadId, projectId, expectedProjectRevision, expectedWorkspace, workspace.Id, scopeToken));
        return Task.FromResult(thread is null
            ? new JObject { ["success"] = false, ["error"] = changeError }
            : new JObject { ["success"] = true, ["thread"] = thread });
    }
}
