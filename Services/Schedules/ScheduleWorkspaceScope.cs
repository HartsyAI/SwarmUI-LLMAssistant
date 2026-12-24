using Newtonsoft.Json.Linq;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using SwarmUI.Accounts;
using System.IO;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>The workspace scope approved for a schedule, independent of its disposable host chat.</summary>
internal static class ScheduleWorkspaceScope
{
    internal const string Token = "workspaceScopeToken", Project = "workspaceProjectId", Revision = "workspaceProjectRevision";
    internal const string UnavailableMessage = "The task's workspace or project cannot be safely accessed. Review it in Tasks.";
    internal const string WorktreeUnsupported = "Tasks cannot yet be created or linked from a chat with worktrees. Start a separate chat without worktrees for this task.";
    internal static string ThreadError(JObject thread) => thread?[ProjectWorktrees.Field] is not null ? WorktreeUnsupported : null;
    internal static bool IsUnavailable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException
        or NotSupportedException or FormatException or OverflowException or InvalidCastException or System.Security.SecurityException;
    internal static string Workspace(JObject schedule) => schedule?["task"]?.Value<string>("workspace");

    /// <summary>Legacy Chat schedules can explicitly enable Code handlers without naming a workspace; they use the default.</summary>
    internal static string ForTask(User user, JObject schedule)
    {
        string workspace = Workspace(schedule);
        if (!string.IsNullOrEmpty(workspace)) return workspace;
        if (schedule?[ScheduleFields.ToolIds] is not JArray ids) return null;
        JObject settings = null;
        foreach (JToken item in ids)
        {
            if (item.Type != JTokenType.String) continue;
            string id = item.Value<string>();
            settings ??= SettingsService.GetMergedSettings(user);
            string handler = ToolRegistryService.GetTool(id, settings, user)?.Value<string>("handlerId");
            // Resolve aliases before deciding: code_todo can be remapped, and aliases can point to it.
            handler ??= id;
            if (handler != ToolConstants.CodeTodo && (ToolConstants.CodeIds.Contains(handler)
                || ToolRegistryService.GetHandler(handler) is CodeToolBase and not CodeTodoTool)) return "user:default";
        }
        return null;
    }

    internal static Workspace Resolve(User user, string id)
        => WorkspaceService.Resolve(user, id == "user:default" ? "" : id);

    internal static JObject Descriptor(User user, JObject schedule) => new()
    {
        ["mode"] = "code", ["workspace"] = ForTask(user, schedule),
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
        string workspace = ForTask(user, schedule);
        if (string.IsNullOrEmpty(workspace)) return null;
        if (!user.HasPermission(LLMAssistantAPI.PermCodeMode) || Resolve(user, workspace) is null)
            return "The task's workspace is no longer available. Review it in Tasks.";
        string saved = schedule.Value<string>(Token);
        string live = WorkspaceScope.Compute(user, Descriptor(user, schedule));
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
        string workspace = ForTask(user, schedule);
        if (string.IsNullOrEmpty(workspace) || !user.HasPermission(LLMAssistantAPI.PermCodeMode) || Resolve(user, workspace) is null)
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
        string token = WorkspaceScope.Compute(user, Descriptor(user, schedule));
        if (token is null) return "The workspace could not be confirmed. Review its project and folders.";
        schedule[Token] = token;
        return null;
    }
}
