using System.IO;
using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Fingerprint of the root identities and project membership displayed when a code chat was bound.</summary>
public static class WorkspaceScope
{
    /// <summary>Computes the live scope without exposing host paths. Call while a workspace lease or the settings lock protects root changes.</summary>
    public static string Compute(User user, JObject thread)
    {
        if (user is null || thread is null || thread.Value<string>("mode") != "code") return null;
        string primary = thread.Value<string>("workspace");
        if (string.IsNullOrEmpty(primary)) primary = "user:default";
        JArray identities = [];
        string projectId = thread.Value<string>("projectId");
        long? projectRevision = thread.Value<long?>("projectRevision");
        if (!string.IsNullOrEmpty(projectId))
        {
            (JObject project, string error) = ProjectStore.Get(user, projectId);
            if (error is not null || project.Value<long?>("revision") != projectRevision) return null;
            foreach (JObject member in ((JArray)project["members"]).OfType<JObject>())
            {
                string id = member.Value<string>("workspaceId");
                identities.Add(Identity(user, id));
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
        if (thread?.Value<string>("mode") == "code" && thread["scopeToken"] is null)
        {
            thread["scopeUpgradeRequired"] = true;
        }
        return thread;
    }
}
