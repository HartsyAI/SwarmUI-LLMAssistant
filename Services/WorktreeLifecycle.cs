using System.IO;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Conservative checks used before attaching or removing a managed worktree.</summary>
internal static class WorktreeLifecycle
{
    internal sealed record References(Dictionary<string, int> Counts, HashSet<string> Current, string Error);

    /// <summary>Read every stored chat and schedule, including records absent from the sidebar index. Fail closed on damaged data.</summary>
    internal static References ReadReferences(User user, string currentId)
    {
        try
        {
            return ScheduleStore.WithListLock(user, schedules => ThreadStorageService.WithIndexLock(user, (index, indexError) =>
            {
                Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
                HashSet<string> current = new(StringComparer.OrdinalIgnoreCase);
                References Bad() => new(counts, current, "Saved chats or tasks could not be checked. No worktree was changed.");
                if (indexError is not null || index is null || schedules is null) return Bad();
                bool AddMap(JToken token, bool isCurrent)
                {
                    if (token is null || token.Type == JTokenType.Null) return true;
                    if (token is not JObject map) return false;
                    foreach (JProperty entry in map.Properties())
                    {
                        if (entry.Value is not JObject record || record["id"]?.Type != JTokenType.String
                            || !Guid.TryParseExact(record.Value<string>("id"), "N", out _)) return false;
                        string id = record.Value<string>("id");
                        counts[id] = counts.GetValueOrDefault(id) + 1;
                        if (isCurrent) current.Add(id);
                    }
                    return true;
                }
                foreach (JToken item in schedules)
                    if (item is not JObject schedule || !AddMap(schedule["workspaceWorktrees"], false)) return Bad();
                HashSet<string> saved = new(StringComparer.OrdinalIgnoreCase);
                lock (user.SessionHandlerSource.DBLock)
                {
                    if (!user.MayCreateSessions) return Bad();
                    foreach (string key in user.ListAllGenericData(ThreadStorageService.DataName))
                    {
                        if (key is null || key == ThreadStorageService.IndexKey || !key.StartsWith(ThreadStorageService.ThreadPrefix, StringComparison.Ordinal)) continue;
                        JObject thread;
                        try { thread = JObject.Parse(user.GetGenericData(ThreadStorageService.DataName, key)); }
                        catch (Exception ex) when (ex is JsonException or ArgumentException) { return Bad(); }
                        string id = thread.Value<string>("id");
                        if (string.IsNullOrWhiteSpace(id) || !string.Equals(key, ThreadStorageService.ThreadPrefix + id, StringComparison.OrdinalIgnoreCase)
                            || !saved.Add(id) || !AddMap(thread[ProjectWorktrees.Field], id == currentId)) return Bad();
                        if (thread["worktreePending"] is { Type: not JTokenType.Null })
                        {
                            if (thread["worktreePending"] is not JObject || !SessionManager.IsSession(thread)) return Bad();
                            if (SessionManager.StatusOf(thread) != SessionStatuses.Archived)
                                return new References(counts, current, "An unfinished worktree session must be archived before managing preserved worktrees.");
                        }
                    }
                    if (!user.MayCreateSessions) return Bad();
                }
                // Core's enumeration reports errors as an empty list; the current chat and every indexed row must be present.
                if (!saved.Contains(currentId) || index.OfType<JObject>().Any(row => !saved.Contains(row.Value<string>("id")))) return Bad();
                return new References(counts, current, null);
            }));
        }
        catch (Exception ex) when (ex is ScheduleStoreException or JsonException or IOException or ArgumentException or InvalidOperationException)
        {
            return new References(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), "Saved chats or tasks could not be checked. No worktree was changed.");
        }
    }

    internal static bool OverlapsSharedRoot(string path)
    {
        string tree = ProjectWorktrees.Canonical(path);
        foreach ((string _, string _, string root) in WorkspaceService.AllowedRoots())
        {
            string other = ProjectWorktrees.Canonical(root);
            if (Contains(tree, other) || Contains(other, tree)) return true;
        }
        return false;
    }

    /// <summary>Never remove files that overlap Swarm's configured user data, outputs, or model folders.</summary>
    internal static bool OverlapsProtected(User user, string path)
    {
        try
        {
            if (user is null || Program.ServerSettings?.Paths is null) return true;
            string tree = ProjectWorktrees.Canonical(path);
            List<string> protectedPaths = PathSandbox.BlockedPaths();
            protectedPaths.Add(user.OutputDirectory);
            protectedPaths.Add(WorkspaceService.UserWorkspacesRoot(user));
            protectedPaths.Add(Program.ServerSettings.Paths.OutputPath);
            List<string> modelRoots = Program.ServerSettings.Paths.ActualModelRoots.ToList();
            if (modelRoots.Count == 0) return true;
            protectedPaths.AddRange(modelRoots);
            foreach (string configured in new[] { Program.ServerSettings.Paths.SDModelFolder, Program.ServerSettings.Paths.SDLoraFolder,
                Program.ServerSettings.Paths.SDVAEFolder, Program.ServerSettings.Paths.SDEmbeddingFolder, Program.ServerSettings.Paths.SDControlNetsFolder,
                Program.ServerSettings.Paths.SDClipFolder, Program.ServerSettings.Paths.SDClipVisionFolder })
                foreach (string candidate in (configured ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Path.IsPathFullyQualified(candidate)) protectedPaths.Add(candidate);
                    else foreach (string root in modelRoots) protectedPaths.Add(Path.GetFullPath(Path.Combine(root, candidate)));
                }
            foreach (string candidate in (Program.ServerSettings.Paths.WildcardsFolder ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Path.IsPathFullyQualified(candidate)) protectedPaths.Add(candidate);
                else if (string.IsNullOrWhiteSpace(Program.DataDir)) return true;
                else protectedPaths.Add(Path.GetFullPath(Path.Combine(Program.DataDir, candidate)));
            }
            foreach (string value in protectedPaths)
            {
                if (string.IsNullOrWhiteSpace(value)) return true;
                string other = ProjectWorktrees.Canonical(value);
                if (Contains(tree, other) || Contains(other, tree)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static bool Contains(string root, string candidate)
    {
        string relative = Path.GetRelativePath(root, candidate);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static async Task<(bool? Dirty, bool Submodules)> Inspect(Workspace source, JObject entry, CancellationToken ct)
    {
        Workspace tree = new(source.Id, source.Label, entry.Value<string>("path"), source.UserOwned);
        if (!await SameRepository(source, entry, ct)) return (null, false);
        ProcessResult status = await WorkspaceGit.Run(tree, ["-c", "core.fsmonitor=false", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching", "--ignore-submodules=none"], ct);
        ProcessResult files = await WorkspaceGit.Run(tree, ["ls-files", "--stage", "-z"], ct);
        if (status.StartError is not null || status.ExitCode != 0 || status.TimedOut || status.Cancelled || status.Truncated
            || files.StartError is not null || files.ExitCode != 0 || files.TimedOut || files.Cancelled || files.Truncated) return (null, false);
        bool submodules = files.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(s => s.StartsWith("160000 ", StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(status.Stdout)) return (true, submodules);
        try
        {
            // Git does not report empty directories, which can still contain user-intended structure.
            Stack<string> pending = new();
            pending.Push(tree.Root);
            int visited = 0;
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                if (++visited > 25_000) return (null, submodules);
                string[] children = Directory.GetFileSystemEntries(directory);
                if (children.Length == 0) return (true, submodules);
                foreach (string child in children)
                {
                    FileAttributes attr = File.GetAttributes(child);
                    if ((attr & FileAttributes.Directory) != 0 && (attr & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                }
            }
            return (false, submodules);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, submodules);
        }
    }

    /// <summary>Do not accept a worktree whose git pointer was redirected to a different repository.</summary>
    internal static async Task<bool> SameRepository(Workspace source, JObject entry, CancellationToken ct)
    {
        string path = entry.Value<string>("path");
        if (string.IsNullOrEmpty(path) || new FileInfo(Path.Combine(path, ".git")).LinkTarget is not null) return false;
        Workspace tree = new(source.Id, source.Label, path, source.UserOwned);
        ProcessResult sourceCommon = await WorkspaceGit.Run(source, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct, 8000);
        ProcessResult treeCommon = await WorkspaceGit.Run(tree, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct, 8000);
        if (sourceCommon.StartError is not null || sourceCommon.ExitCode != 0 || sourceCommon.TimedOut || sourceCommon.Cancelled || sourceCommon.Truncated
            || treeCommon.StartError is not null || treeCommon.ExitCode != 0 || treeCommon.TimedOut || treeCommon.Cancelled || treeCommon.Truncated) return false;
        string left = sourceCommon.Stdout.Trim(), right = treeCommon.Stdout.Trim();
        return Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right) && ProjectWorktrees.Canonical(left) == ProjectWorktrees.Canonical(right);
    }

    internal static JObject Binding(Workspace source, JObject entry)
    {
        string path = entry.Value<string>("path"), id = entry.Value<string>("id");
        string gitFile = File.ReadAllText(Path.Combine(path, ".git"));
        return new JObject { ["id"] = id, ["branch"] = entry["branch"]?.DeepClone(), ["baseCommit"] = entry["head"]?.DeepClone(),
            ["source"] = ProjectWorktrees.Hash(ProjectWorktrees.Canonical(source.Root)), ["gitFileHash"] = ProjectWorktrees.Hash(gitFile) };
    }
}
