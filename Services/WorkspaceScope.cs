using System.IO;
using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Fingerprint of the root identities and project membership displayed when a code chat was bound.</summary>
public static class WorkspaceScope
{
    /// <summary>Identifies the saved metadata of an unbound project chat, without asserting that its old folders still exist.</summary>
    public static string UnboundProjectCandidate(JObject thread)
    {
        if (thread?.Value<string>("mode") != "code" || string.IsNullOrEmpty(thread.Value<string>("projectId"))
            || !string.IsNullOrEmpty(thread.Value<string>("scopeToken"))) return null;
        string material = new JArray("unbound-project-detach", thread.Value<string>("id"), thread.Value<string>("projectId"),
            thread["projectRevision"]?.DeepClone(), thread.Value<string>("workspace") ?? "user:default", thread[ProjectWorktrees.Field]?.DeepClone()).ToString(Formatting.None);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
    /// <summary>Computes Code workspace identity for an ordinary Chat that explicitly offers Code tools.</summary>
    public static string ComputeForCodeTools(User user, JObject thread)
    {
        if (thread is null) return null;
        JObject scope = (JObject)thread.DeepClone();
        scope["mode"] = "code";
        return Compute(user, scope);
    }

    /// <summary>Whether a Chat's Code tools are bound to its current workspace identity.</summary>
    public static bool IsChatCodeScopeCurrent(User user, JObject thread)
    {
        if (thread?.Value<string>("mode") != "chat") return true;
        string saved = thread.Value<string>("scopeToken");
        return !string.IsNullOrEmpty(saved) && ComputeForCodeTools(user, thread) is string current && saved == current;
    }
    /// <summary>Whether a binding includes a shared root whose current identity needs explicit confirmation.</summary>
    public static bool NeedsRootConfirmation(User user, JObject thread)
    {
        if (thread?.Value<string>("workspace")?.StartsWith(WorkspaceService.RootPrefix, StringComparison.Ordinal) == true) return true;
        string projectId = thread?.Value<string>("projectId");
        if (string.IsNullOrEmpty(projectId)) return false;
        JObject project = ProjectStore.Get(user, projectId).Project;
        return project?["members"] is JArray members && members.OfType<JObject>()
            .Any(member => member.Value<string>("workspaceId")?.StartsWith(WorkspaceService.RootPrefix, StringComparison.Ordinal) == true);
    }
    /// <summary>Computes the live scope without exposing host paths. Call while a workspace lease or the settings lock protects root changes.</summary>
    public static string Compute(User user, JObject thread)
    {
        if (user is null || thread is null || thread.Value<string>("mode") != "code" || thread["worktreePending"] is not null) return null;
        string primary = thread.Value<string>("workspace");
        if (string.IsNullOrEmpty(primary)) primary = "user:default";
        JArray identities = [];
        string projectId = thread.Value<string>("projectId");
        long? projectRevision = thread.Value<long?>("projectRevision");
        JToken worktrees = thread[ProjectWorktrees.Field];
        if (worktrees is not null && (worktrees is not JObject || string.IsNullOrEmpty(projectId))) return null;
        if (!string.IsNullOrEmpty(projectId))
        {
            (JObject project, string error) = ProjectStore.Get(user, projectId);
            if (error is not null || project.Value<long?>("revision") != projectRevision) return null;
            HashSet<string> memberIds = ((JArray)project["members"]).OfType<JObject>().Select(m => m.Value<string>("workspaceId")).ToHashSet(StringComparer.Ordinal);
            if (worktrees is JObject map && map.Properties().Any(p => !memberIds.Contains(p.Name))) return null;
            foreach (JObject member in ((JArray)project["members"]).OfType<JObject>())
            {
                string id = member.Value<string>("workspaceId");
                identities.Add(Identity(user, id));
                if (worktrees is JObject mapped && mapped[id] is not null)
                {
                    (Workspace resolved, _) = ProjectWorktrees.ResolveMember(user, thread, id);
                    if (resolved is null) return null;
                    identities.Add(new JArray(id, PathSandbox.RealPath(Path.GetFullPath(resolved.Root)), mapped[id].DeepClone()));
                }
            }
        }
        identities.Add(Identity(user, primary));
        string material = new JArray(projectId, projectRevision, primary, identities).ToString(Formatting.None);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static JArray Identity(User user, string id)
    {
        Workspace workspace = WorkspaceService.Resolve(user, id == "user:default" ? "" : id);
        string root = workspace is null ? null : PathSandbox.RealPath(Path.GetFullPath(workspace.Root));
        if (root is not null && OperatingSystem.IsWindows()) root = root.ToUpperInvariant();
        string generation = id.StartsWith(WorkspaceService.RootPrefix, StringComparison.Ordinal)
            ? (SettingsService.GetSettings()[WorkspaceService.RootsKey] as JObject)?[id[WorkspaceService.RootPrefix.Length..]]?["generation"]?.ToString() : null;
        return new JArray(id, root, generation);
    }

    /// <summary>Marks old code chats that need explicit approval of their current roots.</summary>
    public static JObject ForClient(User user, JObject thread)
    {
        if (thread?.Value<string>("mode") == "code" && string.IsNullOrEmpty(thread.Value<string>("scopeToken")))
        {
            thread["scopeUpgradeRequired"] = true;
            if (user?.HasPermission(LLMAssistantAPI.PermCodeMode) != true) return thread;
            if (UnboundProjectCandidate(thread) is string detachCandidate) thread["detachSourceCandidate"] = detachCandidate;
            using IDisposable lease = WorkspaceOperationCoordinator.TryBeginRootRead();
            if (lease is null) return thread;
            string candidate = Compute(user, thread);
            if (candidate is not null)
            {
                thread["scopeCandidate"] = candidate;
                JArray folders = [];
                string projectId = thread.Value<string>("projectId");
                if (!string.IsNullOrEmpty(projectId) && ProjectStore.Get(user, projectId).Project is JObject project)
                {
                    foreach (JObject member in ((JArray)project["members"]).OfType<JObject>())
                        folders.Add(Describe(user, member.Value<string>("workspaceId"), thread));
                }
                else folders.Add(Describe(user, thread.Value<string>("workspace") ?? "user:default", thread));
                thread["scopeCandidateFolders"] = folders;
            }
        }
        return thread;
    }

    private static JObject Describe(User user, string id, JObject thread)
    {
        Workspace workspace = thread.Value<string>("projectId") is not null
            ? ProjectWorktrees.ResolveMember(user, thread, id).Workspace : WorkspaceService.Resolve(user, id == "user:default" ? "" : id);
        return new JObject { ["workspaceId"] = id, ["path"] = workspace is null ? null : PathSandbox.RealPath(Path.GetFullPath(workspace.Root)) };
    }
}
