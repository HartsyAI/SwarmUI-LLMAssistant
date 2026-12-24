using Newtonsoft.Json.Linq;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using SwarmUI.Accounts;
using System.IO;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>The workspace scope approved for a schedule, independent of its disposable host chat.</summary>
internal static class ScheduleWorkspaceScope
{
    internal const string Token = "workspaceScopeToken", Project = "workspaceProjectId", Revision = "workspaceProjectRevision";
    internal const string UnavailableMessage = "The task's workspace or project cannot be safely accessed. Review it in Tasks.";
    internal static bool IsUnavailable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException
        or NotSupportedException or FormatException or OverflowException or InvalidCastException or System.Security.SecurityException;
    internal static string Workspace(JObject schedule) => schedule?["task"]?.Value<string>("workspace");

    internal static JObject Descriptor(JObject schedule) => new()
    {
        ["mode"] = "code", ["workspace"] = Workspace(schedule),
        ["projectId"] = schedule[Project]?.DeepClone(), ["projectRevision"] = schedule[Revision]?.DeepClone()
    };

    /// <summary>Copy binding fields, removing absent values so a non-project chat remains non-project.</summary>
    internal static void ApplyToThread(JObject schedule, JObject thread)
    {
        foreach ((string source, string target) in new[] { (Token, "scopeToken"), (Project, "projectId"), (Revision, "projectRevision") })
        {
            if (schedule[source] is { Type: not JTokenType.Null } value) thread[target] = value.DeepClone();
            else thread.Remove(target);
        }
    }

    /// <summary>Caller holds a root-read lease while checking or binding.</summary>
    internal static string Error(User user, JObject schedule)
    {
        try { return Check(user, schedule); }
        catch (Exception error) when (IsUnavailable(error)) { return UnavailableMessage; }
    }

    private static string Check(User user, JObject schedule)
    {
        string workspace = Workspace(schedule);
        if (string.IsNullOrEmpty(workspace)) return null;
        if (!user.HasPermission(LLMAssistantAPI.PermCodeMode) || WorkspaceService.Resolve(user, workspace) is null)
            return "The task's workspace is no longer available. Review it in Tasks.";
        string saved = schedule.Value<string>(Token);
        string live = WorkspaceScope.Compute(user, Descriptor(schedule));
        return string.IsNullOrEmpty(saved) || live is null || saved != live
            ? "The task's workspace needs review. Open Tasks and confirm its current folders before running it." : null;
    }

    /// <summary>Bind a user-confirmed scope. A project must still contain the selected workspace.</summary>
    internal static string Bind(User user, JObject schedule, bool refreshProject)
    {
        try { return BindCurrent(user, schedule, refreshProject); }
        catch (Exception error) when (IsUnavailable(error)) { return UnavailableMessage; }
    }

    private static string BindCurrent(User user, JObject schedule, bool refreshProject)
    {
        string workspace = Workspace(schedule);
        if (string.IsNullOrEmpty(workspace) || !user.HasPermission(LLMAssistantAPI.PermCodeMode) || WorkspaceService.Resolve(user, workspace) is null)
            return "Choose an available workspace.";
        if (schedule.Value<string>(Project) is { Length: > 0 } projectId)
        {
            (JObject project, string error) = ProjectStore.Get(user, projectId);
            if (error is not null || !(project["members"] as JArray ?? []).OfType<JObject>().Any(m => m.Value<string>("workspaceId") == workspace))
                return "The project or its selected folder is unavailable. Edit the task to choose an available workspace.";
            if ((project["members"] as JArray ?? []).OfType<JObject>().Any(m => WorkspaceService.Resolve(user, m.Value<string>("workspaceId")) is null))
                return "A project folder is unavailable. Review the project before confirming this task.";
            if (refreshProject) schedule[Revision] = project.Value<long>("revision");
        }
        string token = WorkspaceScope.Compute(user, Descriptor(schedule));
        if (token is null) return "The workspace could not be confirmed. Review its project and folders.";
        schedule[Token] = token;
        return null;
    }
}
