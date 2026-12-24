using System.Text.RegularExpressions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>
/// User-owned project definitions. A project contains workspace IDs, never paths or credentials;
/// retaining an ID here does not grant access to the workspace it names.
/// </summary>
public static class ProjectStore
{
    /// <summary>The per-user GenericData key used by this extension.</summary>
    public const string DataKey = "code_projects";
    /// <summary>Maximum projects in one user's store.</summary>
    public const int MaxProjects = 100;
    /// <summary>Maximum workspace members in one project.</summary>
    public const int MaxMembers = 16;
    /// <summary>Maximum project name length.</summary>
    public const int MaxNameLength = 80;

    // Lock order: SettingsLock -> GenericDataCache/DBLock (when listing workspaces) -> DBLock.
    // Do not call WorkspaceService.List/Resolve while holding DBLock: its settings cache takes its own lock first.
    private static JObject Empty() => new() { ["version"] = 1, ["projects"] = new JArray() };
    private static string Text(JObject value, string key) => value?[key]?.Type == JTokenType.String ? value.Value<string>(key) : null;
    private static bool ValidName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxNameLength && !value.Any(char.IsControl);
    private static bool ValidAlias(string value) => value is { Length: > 0 and <= 40 } && Regex.IsMatch(value, "^[A-Za-z0-9][A-Za-z0-9_-]*$");
    private static bool ValidId(string value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out _);
    private static bool ValidWorkspaceId(string value)
    {
        if (value is null) return false;
        if (value.StartsWith(WorkspaceService.UserPrefix, StringComparison.Ordinal)) return WorkspaceService.IsValidName(value[WorkspaceService.UserPrefix.Length..]);
        if (value.StartsWith(WorkspaceService.RootPrefix, StringComparison.Ordinal)) return WorkspaceService.IsValidName(value[WorkspaceService.RootPrefix.Length..]);
        return false;
    }
    private static bool TryRevision(JToken token, out long revision)
    {
        revision = 0;
        return token?.Type == JTokenType.Integer && long.TryParse(token.ToString(Formatting.None), out revision) && revision >= 1;
    }
    private static bool Allowed(User user) => user is not null && user.MayCreateSessions && user.HasPermission(LLMAssistantAPI.PermCodeMode);

    /// <summary>Reads without caching: a deleted/recreated account must not inherit another user's stale records.</summary>
    private static JObject Read(User user, out string error)
    {
        error = null;
        string raw = user.GetGenericData(ThreadStorageService.DataName, DataKey);
        if (string.IsNullOrEmpty(raw)) return Empty();
        try
        {
            JObject data = JObject.Parse(raw);
            if (data["version"]?.Type != JTokenType.Integer || data.Value<int>("version") != 1
                || data["projects"] is not JArray projects || projects.Count > MaxProjects)
            {
                error = "The saved projects could not be read.";
                return null;
            }
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (JToken item in projects)
            {
                if (item is not JObject project || !ValidId(Text(project, "id")) || !ids.Add(Text(project, "id"))
                    || !ValidName(Text(project, "name")) || !TryRevision(project["revision"], out _)
                    || project["members"] is not JArray members
                    || ValidateMembers(members) is not null)
                {
                    error = "The saved projects could not be read.";
                    return null;
                }
            }
            return data;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException)
        {
            // A damaged store must not be replaced with an empty one by the next update.
            error = "The saved projects could not be read.";
            return null;
        }
    }

    private static string ValidateMembers(JArray members)
    {
        if (members.Count > MaxMembers) return $"A project can contain at most {MaxMembers} workspaces.";
        HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (JToken item in members)
        {
            if (item is not JObject member || !ValidAlias(Text(member, "alias")) || !ValidWorkspaceId(Text(member, "workspaceId"))
                || !aliases.Add(Text(member, "alias")) || !ids.Add(Text(member, "workspaceId")))
            {
                return "Choose distinct workspace IDs and aliases (letters, digits, dashes and underscores; up to 40 characters).";
            }
        }
        return null;
    }

    /// <summary>Gets a detached copy of this user's project records, including currently unavailable members.</summary>
    public static (JArray Projects, string Error) List(User user)
    {
        if (!Allowed(user)) return (null, "Code projects are not available to this user.");
        lock (user.SessionHandlerSource.DBLock)
        {
            if (!Allowed(user)) return (null, "Code projects are not available to this user.");
            JObject data = Read(user, out string error);
            return error is null ? ((JArray)data["projects"].DeepClone(), null) : (null, error);
        }
    }

    /// <summary>Gets one detached project only from the caller's own store.</summary>
    public static (JObject Project, string Error) Get(User user, string projectId)
    {
        if (!ValidId(projectId)) return (null, "Project not found.");
        (JArray projects, string error) = List(user);
        if (error is not null) return (null, error);
        JObject project = projects.OfType<JObject>().FirstOrDefault(p => Text(p, "id") == projectId);
        return project is null ? (null, "Project not found.") : (project, null);
    }

    /// <summary>
    /// Resolves a member against both project membership and the caller's current workspace allowlist.
    /// When a project has multiple members, callers must identify the member explicitly.
    /// Pass the observed revision when executing work so an edited project cannot silently be substituted.
    /// A caller coordinating a turn still must hold its scope lease and revalidate at dispatch.
    /// </summary>
    public static (Workspace Workspace, string Error) ResolveMember(User user, string projectId, string workspaceId, long? expectedRevision = null)
    {
        if (!Allowed(user)) return (null, "Code projects are not available to this user.");
        lock (SettingsService.SettingsLock)
        {
            (JObject project, string error) = Get(user, projectId);
            if (error is not null) return (null, error);
            if (expectedRevision is not null && project.Value<long>("revision") != expectedRevision.Value)
            {
                return (null, "The project changed. Refresh and try again.");
            }
            JArray members = (JArray)project["members"];
            if (string.IsNullOrEmpty(workspaceId))
            {
                if (members.Count != 1) return (null, "Choose a workspace in this project.");
                workspaceId = members[0].Value<string>("workspaceId");
            }
            if (!members.OfType<JObject>().Any(member => Text(member, "workspaceId") == workspaceId))
            {
                return (null, "That workspace is not part of this project.");
            }
            Workspace workspace = WorkspaceService.Resolve(user, workspaceId);
            // Account deletion can race the filesystem/settings lookup. Recheck under core's user-store lock.
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!Allowed(user)) return (null, "Code projects are not available to this user.");
                return workspace is null || workspace.Id != workspaceId ? (null, "This project workspace is no longer available.") : (workspace, null);
            }
        }
    }

    /// <summary>
    /// Creates, replaces, or unlinks a project. Updates and deletion require the observed revision.
    /// Unlinking only changes metadata and never deletes workspace files or changes saved chats or schedules.
    /// </summary>
    public static (JObject Project, string Error) Change(User user, JObject command)
    {
        if (Program.NoPersist) return (null, "Code projects cannot be saved while SwarmUI is running with --no_persist.");
        if (!Allowed(user)) return (null, "Code projects are not available to this user.");
        if (command is null) return (null, "Choose a project operation.");
        using IDisposable change = WorkspaceOperationCoordinator.TryBeginRootChange();
        if (change is null) return (null, "A workspace is in use. Wait for active work to finish before changing projects.");
        // The allowlist must be read before DBLock: shared settings use GenericDataCache's lock -> DBLock.
        lock (SettingsService.SettingsLock)
        {
            HashSet<string> available = WorkspaceService.List(user).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!Allowed(user)) return (null, "Code projects are not available to this user.");
                JObject data = Read(user, out string error);
                if (error is not null) return (null, error);
                (JObject changed, string changeError) = Apply(data, command, available);
                if (changeError is not null) return (null, changeError);
                string serialized = data.ToString(Formatting.None);
                user.SaveGenericData(ThreadStorageService.DataName, DataKey, serialized);
                if (!user.MayCreateSessions || user.GetGenericData(ThreadStorageService.DataName, DataKey) != serialized)
                {
                    return (null, "The project could not be saved.");
                }
                return (changed is null ? null : (JObject)changed.DeepClone(), null);
            }
        }
    }

    /// <summary>Applies one checked intent to an in-memory store. The caller persists it atomically.</summary>
    internal static (JObject Project, string Error) Apply(JObject data, JObject command, HashSet<string> available)
    {
        JArray projects = (JArray)data["projects"];
        string action = Text(command, "action"), id = Text(command, "projectId");
        if (action is not ("create" or "update" or "delete")) return (null, "Choose a project operation.");
        JObject old = null;
        if (action != "create")
        {
            old = projects.OfType<JObject>().FirstOrDefault(project => Text(project, "id") == id);
            if (old is null) return (null, "Project not found.");
            if (!TryRevision(command["expectedRevision"], out long expected) || expected != old.Value<long>("revision"))
                return (null, "The project changed. Refresh and try again.");
        }
        if (action == "delete")
        {
            old.Remove();
            return (null, null);
        }
        if (action == "create" && projects.Count >= MaxProjects) return (null, "Too many projects.");
        string name = Text(command, "name")?.Trim();
        if (!ValidName(name)) return (null, "Choose a project name (1–80 characters).");
        if (command["members"] is not JArray members) return (null, "Choose project workspaces.");
        string memberError = ValidateMembers(members);
        if (memberError is not null) return (null, memberError);
        HashSet<string> previous = old is null ? new(StringComparer.Ordinal)
            : ((JArray)old["members"]).OfType<JObject>().Select(member => Text(member, "workspaceId")).ToHashSet(StringComparer.Ordinal);
        foreach (JObject member in members.OfType<JObject>())
        {
            string workspace = Text(member, "workspaceId");
            // A temporarily unavailable existing member may remain so it can be repaired or removed;
            // it never resolves for use and an unlisted new workspace may not be added.
            if (!available.Contains(workspace) && !previous.Contains(workspace)) return (null, "That workspace is not available to you.");
        }
        JArray clean = new(members.OfType<JObject>().Select(member => new JObject { ["alias"] = Text(member, "alias"), ["workspaceId"] = Text(member, "workspaceId") }));
        if (old is null)
        {
            JObject created = new() { ["id"] = Guid.NewGuid().ToString("N"), ["name"] = name, ["revision"] = 1L, ["members"] = clean };
            projects.Add(created);
            return (created, null);
        }
        long revision = old.Value<long>("revision");
        if (revision == long.MaxValue) return (null, "The project revision limit has been reached.");
        old["name"] = name;
        old["members"] = clean;
        old["revision"] = revision + 1;
        return (old, null);
    }
}
