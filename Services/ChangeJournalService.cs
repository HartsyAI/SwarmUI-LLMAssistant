using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Remembers what the code tools changed in a chat's workspace, so the interface can show it as diffs and undo it.
/// <para>The first time a chat's tools change a file, its content from before is copied aside (or noted as "did not exist"). What the user sees as a change
/// is that saved baseline compared with the file as it is now, so several edits to one file are one change and a file put back as it was is no change at all.
/// Reverting puts the baseline back (or deletes a file the assistant created).</para>
/// <para>Only the file tools (<c>code_write</c>, <c>code_edit</c>) are journaled. A command run by <c>code_bash</c> can change anything, and is not tracked.</para>
/// <para>The journal of a chat lives beside its workspace data under <c>{output}/llm_assistant/changes/{threadId}/</c> and goes when the chat is deleted.</para></summary>
public static class ChangeJournalService
{
    /// <summary>Most files tracked per chat; a change to a file beyond that is still made, just not undoable.</summary>
    public const int MaxTrackedFiles = 300;

    /// <summary>The largest file whose previous content is kept (a larger one cannot be reverted), and the most kept per chat in all.</summary>
    public const long MaxBaselineBytes = 5L * 1024 * 1024, MaxTotalBytes = 100L * 1024 * 1024;

    /// <summary>The largest file a diff is drawn for.</summary>
    public const long MaxDiffBytes = 1L * 1024 * 1024;

    /// <summary>One lock for every journal: edits are infrequent and short, so a finer one would buy nothing.</summary>
    private static readonly object JournalLock = new();

    /// <summary>The name of the journal file inside a chat's folder.</summary>
    private const string JournalFile = "journal.json";

    /// <summary>Where a chat's journal is kept, or null when the id is not one that is safe as a folder name or the folder is reached through a link.</summary>
    public static string FolderFor(User user, string threadId)
    {
        if (user is null || string.IsNullOrEmpty(threadId) || !Regex.IsMatch(threadId, "^[A-Za-z0-9_-]{1,64}$"))
        {
            return null;
        }
        string folder = Path.GetFullPath(Path.Combine(user.OutputDirectory, FileWriteTool.SandboxSubdir, FileWriteTool.ReservedFolder, threadId));
        // Records are written and whole folders deleted here by name: a link standing in for any folder on the way would send that elsewhere.
        return PathSandbox.HasNoLinkBelow(user.OutputDirectory, folder) ? folder : null;
    }

    /// <summary>
    /// Picks a workspace's journal without moving or deleting a legacy journal. New workspaces have
    /// separate folders, so two roots containing the same relative filename cannot share a baseline.
    /// </summary>
    internal static string WorkspaceFolder(string threadFolder, Workspace workspace)
    {
        if (threadFolder is null || workspace is null || string.IsNullOrEmpty(workspace.Id) || workspace.Id.Length > 70) return null;
        lock (JournalLock)
        {
            string legacy = Path.Combine(threadFolder, JournalFile);
            if (new FileInfo(legacy).LinkTarget is not null) return null;
            if (File.Exists(legacy))
            {
                try
                {
                    JObject existing = JObject.Parse(File.ReadAllText(legacy));
                    if (existing["workspace"]?.Type != JTokenType.String) return null;
                    if (existing.Value<string>("workspace") == workspace.Id)
                    {
                        string otherJournal = Path.Combine(threadFolder, "workspaces", Convert.ToHexString(Encoding.UTF8.GetBytes(workspace.Id)), JournalFile);
                        return File.Exists(otherJournal) || new FileInfo(otherJournal).LinkTarget is not null ? null : threadFolder;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
                {
                    // Preserve damaged legacy data untouched; never replace it to start another workspace.
                    Logs.Warning($"[LLMAssistant] Could not identify legacy change journal: {ex.Message}");
                    return null;
                }
            }
            // Hex encoding is injective even on case-insensitive file systems, and avoids path separators.
            string key = Convert.ToHexString(Encoding.UTF8.GetBytes(workspace.Id));
            string folder = Path.Combine(threadFolder, "workspaces", key);
            return PathSandbox.HasNoLinkBelow(threadFolder, folder) ? folder : null;
        }
    }

    /// <summary>The recorder for a chat's workspace, or null when it cannot be recorded safely.</summary>
    public static ChangeRecorder RecorderFor(User user, string threadId, Workspace workspace)
    {
        string folder = WorkspaceFolder(FolderFor(user, threadId), workspace);
        return folder is null ? null : new ChangeRecorder(folder, workspace);
    }

    /// <summary>Removes a chat's journal and everything saved with it.</summary>
    public static void DeleteForThread(User user, string threadId)
    {
        string folder = FolderFor(user, threadId);
        if (folder is null)
        {
            return;
        }
        lock (JournalLock)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logs.Warning($"[LLMAssistant] Could not remove the change journal of chat {threadId}: {ex.Message}");
            }
        }
    }

    /// <summary>The key a path is kept under: the workspace-relative path, lowercased where the file system ignores case.</summary>
    internal static string KeyFor(string relative) => OperatingSystem.IsWindows() ? relative.ToLowerInvariant() : relative;

    /// <summary>The content hash of a file, as hex.</summary>
    internal static string HashFile(string fullPath)
    {
        using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Older allowlist entries have no generation until first edited; that legacy registration still has a distinct binding from a newly registered root.</summary>
    private static string RootIncarnation(Workspace workspace) => workspace.Id.StartsWith(WorkspaceService.RootPrefix, StringComparison.Ordinal)
        ? string.IsNullOrEmpty(workspace.Incarnation) ? "legacy" : workspace.Incarnation : null;

    /// <summary>Reads a journal for its own workspace. Damaged or foreign data is never deleted or replaced.</summary>
    private static JObject Load(string folder, Workspace workspace)
    {
        string path = Path.Combine(folder, JournalFile);
        // LinkTarget can exist even when its target does not. Do not create through a dangling link.
        if (new FileInfo(path).LinkTarget is not null)
        {
            Logs.Warning("[LLMAssistant] Change journal is a link; it was left untouched.");
            return null;
        }
        if (File.Exists(path))
        {
            try
            {
                if (new FileInfo(path).LinkTarget is not null)
                {
                    Logs.Warning("[LLMAssistant] Change journal is a link; it was left untouched.");
                    return null;
                }
                JObject journal = JObject.Parse(File.ReadAllText(path));
                // Every entry is read as an object that names its path; a journal of another shape is not one of ours.
                if (journal["workspace"]?.ToString() == workspace.Id && journal["files"] is JObject files && files.Properties().All(p => p.Value is JObject entry && entry["path"]?.Type == JTokenType.String))
                {
                    // Old journals have no root identity. Never infer it from the reusable workspace ID.
                    JToken rootToken = journal["workspaceRoot"];
                    if (rootToken is not null && rootToken.Type != JTokenType.String)
                    {
                        Logs.Warning("[LLMAssistant] Change journal has an invalid root identity; it was left untouched.");
                        return null;
                    }
                    string savedRoot = rootToken?.Value<string>();
                    string actualRoot = Path.TrimEndingDirectorySeparator(PathSandbox.RealPath(Path.GetFullPath(workspace.Root)));
                    if (savedRoot is not null && savedRoot.Equals(actualRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        string incarnation = RootIncarnation(workspace);
                        if (incarnation is null || journal["workspaceIncarnation"]?.Type == JTokenType.String && journal.Value<string>("workspaceIncarnation") == incarnation)
                            return journal;
                    }
                }
                Logs.Warning("[LLMAssistant] Change journal is malformed or belongs to another workspace; it was left untouched.");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                Logs.Warning($"[LLMAssistant] Change journal unreadable; it was left untouched: {ex.Message}");
                return null;
            }
        }
        return EmptyJournal(workspace);
    }

    private static JObject EmptyJournal(Workspace workspace)
    {
        JObject created = new() { ["workspace"] = workspace.Id, ["workspaceRoot"] = Path.TrimEndingDirectorySeparator(PathSandbox.RealPath(Path.GetFullPath(workspace.Root))), ["total"] = 0L, ["files"] = new JObject() };
        if (RootIncarnation(workspace) is string generation) created["workspaceIncarnation"] = generation;
        return created;
    }

    /// <summary>Explains why a journal cannot safely track or restore changes, or null when it can.</summary>
    public static string Availability(User user, string threadId, Workspace workspace)
        => Availability(WorkspaceFolder(FolderFor(user, threadId), workspace), workspace);

    internal static string Availability(string folder, Workspace workspace)
    {
        if (folder is null || workspace is null) return "The change journal cannot be safely accessed. Its data was left untouched.";
        lock (JournalLock)
        {
            return Load(folder, workspace) is null
                ? "The change journal is unreadable or its original workspace folder cannot be verified. Its saved data was left untouched; restore files manually after verifying the original folder."
                : null;
        }
    }

    /// <summary>Describes an old, unbound journal without modifying it. The token binds the exact bytes and current root to a later confirmation.</summary>
    public static JObject InspectLegacy(User user, string threadId, Workspace workspace, string scopeToken)
        => InspectLegacy(WorkspaceFolder(FolderFor(user, threadId), workspace), workspace, scopeToken);

    internal static JObject InspectLegacy(string folder, Workspace workspace, string scopeToken)
    {
        if (folder is null || workspace is null || string.IsNullOrEmpty(scopeToken)) return null;
        lock (JournalLock)
        {
            string path = Path.Combine(folder, JournalFile);
            try
            {
                FileInfo file = new(path);
                if (!file.Exists || file.LinkTarget is not null || file.Length > 2_000_000) return null;
                byte[] bytes = File.ReadAllBytes(path);
                using StreamReader reader = new(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string raw = reader.ReadToEnd();
                JObject journal = JObject.Parse(raw);
                if (journal["workspace"]?.Type != JTokenType.String || journal.Value<string>("workspace") != workspace.Id
                    || journal["workspaceIncarnation"] is { Type: not JTokenType.String } || journal["total"]?.Type != JTokenType.Integer
                    || !long.TryParse(journal["total"].ToString(), out long total) || total < 0
                    || journal["files"] is not JObject files || files.Count > 10_000) return null;
                JToken savedRoot = journal["workspaceRoot"];
                string actualRoot = Path.TrimEndingDirectorySeparator(PathSandbox.RealPath(Path.GetFullPath(workspace.Root)));
                if (savedRoot is not null && savedRoot.Type != JTokenType.String) return null;
                string incarnation = RootIncarnation(workspace);
                string priorIncarnation = journal.Value<string>("workspaceIncarnation");
                bool rootMatches = savedRoot is null || string.Equals(savedRoot.Value<string>(), actualRoot,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                bool startFresh = incarnation is not null && (!rootMatches || priorIncarnation is not null && priorIncarnation != incarnation);
                if (!startFresh && (priorIncarnation is not null || savedRoot is not null && incarnation is null)) return null;
                JArray paths = [];
                foreach (JProperty property in files.Properties())
                {
                    if (property.Value is not JObject entry || entry["path"]?.Type != JTokenType.String
                        || property.Name != KeyFor(entry.Value<string>("path")) || entry["existed"]?.Type != JTokenType.Boolean
                        || entry["baseline"]?.Type is not (JTokenType.String or JTokenType.Null)
                        || entry["baselineHash"]?.Type is not (JTokenType.String or JTokenType.Null)
                        || entry["lastHash"]?.Type is not (JTokenType.String or JTokenType.Null)
                        || entry["untracked"] is JToken untracked && untracked.Type != JTokenType.Boolean
                        || !startFresh && !TryRead(folder, workspace, entry, out _, out _)) return null;
                    paths.Add(entry.Value<string>("path"));
                }
                string root = actualRoot;
                string action = startFresh ? "startFresh" : "recover";
                string material = new JArray(scopeToken, workspace.Id, root, incarnation, action, Convert.ToBase64String(bytes)).ToString(Newtonsoft.Json.Formatting.None);
                string candidate = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
                return new JObject { ["workspaceId"] = workspace.Id, ["workspacePath"] = root, ["previousWorkspacePath"] = savedRoot?.Value<string>(), ["action"] = action, ["paths"] = paths, ["candidate"] = candidate };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or ArgumentException)
            {
                Logs.Warning($"[LLMAssistant] Could not inspect legacy change journal: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>Binds the explicitly confirmed legacy journal; retains an exact backup and never applies a saved baseline.</summary>
    public static string RecoverLegacy(User user, string threadId, Workspace workspace, string scopeToken, string candidate)
        => RecoverLegacy(WorkspaceFolder(FolderFor(user, threadId), workspace), workspace, scopeToken, candidate);

    internal static string RecoverLegacy(string folder, Workspace workspace, string scopeToken, string candidate)
    {
        lock (JournalLock)
        {
            JObject inspection = InspectLegacy(folder, workspace, scopeToken);
            if (inspection is null || string.IsNullOrEmpty(candidate) || inspection.Value<string>("candidate") != candidate)
                return "The journal or workspace changed. Review it again before confirming.";
            string path = Path.Combine(folder, JournalFile);
            string backup = Path.Combine(folder, $"journal.legacy-{Guid.NewGuid():N}.json");
            string temporary = Path.Combine(folder, $"journal.recovery-{Guid.NewGuid():N}.tmp");
            try
            {
                // Copy the original bytes first. The backup and every original baseline remain in place.
                File.Copy(path, backup, overwrite: false);
                byte[] original = File.ReadAllBytes(backup);
                string raw = File.ReadAllText(backup);
                JObject journal = JObject.Parse(raw);
                JObject current = InspectLegacy(folder, workspace, scopeToken);
                if (current?.Value<string>("candidate") != candidate || !File.ReadAllBytes(path).SequenceEqual(original))
                    return "The journal changed during verification. Its backup was kept; review it again.";
                if (inspection.Value<string>("action") == "startFresh") journal = EmptyJournal(workspace);
                else
                {
                    journal["workspaceRoot"] = inspection.Value<string>("workspacePath");
                    if (RootIncarnation(workspace) is string incarnation) journal["workspaceIncarnation"] = incarnation;
                }
                File.WriteAllText(temporary, journal.ToString(Newtonsoft.Json.Formatting.None));
                File.Move(temporary, path, overwrite: true);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                Logs.Warning($"[LLMAssistant] Could not recover legacy change journal: {ex.Message}");
                return "The journal could not be recovered. Existing data and any backup were left in place.";
            }
        }
    }

    /// <summary>Writes the journal back.</summary>
    private static void Save(string folder, JObject journal)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, JournalFile), journal.ToString(Newtonsoft.Json.Formatting.None));
    }

    /// <summary>Saves the state of a file before the tools first change it. Does nothing when the file is already tracked.</summary>
    internal static void RecordBefore(string folder, Workspace workspace, string fullPath)
    {
        lock (JournalLock)
        {
            JObject journal = Load(folder, workspace);
            if (journal is null) return;
            JObject files = (JObject)journal["files"];
            // Against the root's real place, as the path is real: a root reached through a link would otherwise give a path that climbs out.
            string relative = PathSandbox.Relative(PathSandbox.RealPath(workspace.Root), fullPath);
            string key = KeyFor(relative);
            if (files.ContainsKey(key))
            {
                return;
            }
            JObject entry = new() { ["path"] = relative, ["existed"] = File.Exists(fullPath), ["baseline"] = null, ["baselineHash"] = null, ["lastHash"] = null };
            if (files.Count >= MaxTrackedFiles)
            {
                entry["untracked"] = true;
            }
            else if (File.Exists(fullPath))
            {
                long size = new FileInfo(fullPath).Length;
                long total = journal["total"]?.Value<long>() ?? 0;
                if (size > MaxBaselineBytes || total + size > MaxTotalBytes)
                {
                    entry["untracked"] = true;
                }
                else
                {
                    string blob = $"{files.Count + 1}-{Guid.NewGuid():N}.bin";
                    Directory.CreateDirectory(folder);
                    File.Copy(fullPath, Path.Combine(folder, blob), overwrite: true);
                    entry["baseline"] = blob;
                    entry["baselineHash"] = HashFile(fullPath);
                    journal["total"] = total + size;
                }
            }
            files[key] = entry;
            Save(folder, journal);
        }
    }

    /// <summary>Notes what a file holds right after the tools wrote it, so a later change by someone else can be told apart.</summary>
    internal static void RecordAfter(string folder, Workspace workspace, string fullPath)
    {
        lock (JournalLock)
        {
            JObject journal = Load(folder, workspace);
            if (journal is null) return;
            if (((JObject)journal["files"])[KeyFor(PathSandbox.Relative(PathSandbox.RealPath(workspace.Root), fullPath))] is JObject entry && File.Exists(fullPath))
            {
                entry["lastHash"] = HashFile(fullPath);
                Save(folder, journal);
            }
        }
    }

    /// <summary>One file's change as it stands now.</summary>
    /// <param name="Path">The workspace-relative path.</param>
    /// <param name="Status"><c>created</c>, <c>modified</c> or <c>deleted</c>.</param>
    /// <param name="Added">Lines added, or null when no diff is drawn (binary or large).</param>
    /// <param name="Removed">Lines removed, or null.</param>
    /// <param name="Binary">Not text.</param>
    /// <param name="Large">Too large for a diff.</param>
    /// <param name="Revertable">The previous content was kept (or there was none to keep), so it can be put back.</param>
    /// <param name="Conflict">The file changed since the assistant last wrote it (by the user or by a command), so a revert would also undo that.</param>
    /// <param name="Diff">The unified diff, when asked for.</param>
    /// <param name="DiffTruncated">The diff was cut.</param>
    public sealed record FileChange(string Path, string Status, int? Added, int? Removed, bool Binary, bool Large, bool Revertable, bool Conflict, string Diff, bool DiffTruncated);

    /// <summary>The files the chat's tools changed that now differ from before, in path order. <paramref name="withDiff"/> adds each one's diff.</summary>
    public static List<FileChange> List(User user, string threadId, Workspace workspace, bool withDiff = false, string onlyPath = null)
        => WorkspaceFolder(FolderFor(user, threadId), workspace) is { } folder ? List(folder, workspace, withDiff, onlyPath) : [];

    /// <summary>The same, for the journal kept in <paramref name="folder"/>.</summary>
    internal static List<FileChange> List(string folder, Workspace workspace, bool withDiff = false, string onlyPath = null)
    {
        List<FileChange> changes = [];
        lock (JournalLock)
        {
            if (!File.Exists(Path.Combine(folder, JournalFile)))
            {
                return changes;
            }
            JObject journal = Load(folder, workspace);
            if (journal is null) return changes;
            foreach (JProperty property in ((JObject)journal["files"]).Properties().OrderBy(p => p.Value["path"]?.ToString(), StringComparer.Ordinal))
            {
                JObject entry = (JObject)property.Value;
                string relative = entry["path"]!.ToString();
                if (onlyPath is not null && KeyFor(relative) != KeyFor(onlyPath))
                {
                    continue;
                }
                FileChange change = Describe(folder, workspace, entry, withDiff);
                if (change is not null)
                {
                    changes.Add(change);
                }
            }
        }
        return changes;
    }

    /// <summary>The text of a journal value, or null when it is missing or JSON null (which <c>ToString</c> would turn into an empty string).</summary>
    private static string Text(JToken token) => token is null || token.Type == JTokenType.Null ? null : token.ToString();

    /// <summary>The name a saved earlier content is given by <see cref="RecordBefore"/>.</summary>
    private static readonly Regex BlobName = new("^[0-9]{1,4}-[0-9a-f]{32}\\.bin$", RegexOptions.Compiled);

    /// <summary>Whether an entry can be acted on, and the file it is about. The journal is a file in the user's output, so nothing in it is taken on trust: the path goes through the same check every
    /// tool path does and stays out of <c>.git</c>, and the earlier content is only a file of the journal's own naming beside it.</summary>
    private static bool TryRead(string folder, Workspace workspace, JObject entry, out string full, out string error)
    {
        if (!PathSandbox.TryResolve(workspace.Root, Text(entry["path"]), out full, out error))
        {
            return false;
        }
        string baseline = Text(entry["baseline"]);
        bool ownBaseline = baseline is null || (BlobName.IsMatch(baseline) && new FileInfo(Path.Combine(folder, baseline)).LinkTarget is null);
        if (!ownBaseline || PathSandbox.Relative(PathSandbox.RealPath(workspace.Root), full).Split('/').Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            error = "This change record cannot be used.";
            return false;
        }
        return true;
    }

    /// <summary>One journal entry compared with the file now, or null when the file is as it was before the tools touched it.</summary>
    private static FileChange Describe(string folder, Workspace workspace, JObject entry, bool withDiff)
    {
        string relative = entry["path"]!.ToString();
        bool existed = entry["existed"]?.Value<bool>() ?? false;
        bool untracked = entry["untracked"]?.Value<bool>() ?? false;
        if (!TryRead(folder, workspace, entry, out string full, out _))
        {
            return null;
        }
        bool exists = File.Exists(full);
        string baselineName = Text(entry["baseline"]);
        bool revertable = !untracked && (!existed || baselineName is not null);
        if (!existed && !exists)
        {
            return null;
        }
        string currentHash = exists ? HashFile(full) : null;
        if (existed && exists && !untracked && currentHash == Text(entry["baselineHash"]))
        {
            return null;
        }
        string status = !existed ? "created" : !exists ? "deleted" : "modified";
        string lastHash = Text(entry["lastHash"]);
        // Changed since the assistant's last write: a user's edit, or a command. (A file the assistant never wrote has no hash to compare.)
        bool conflict = lastHash is not null && currentHash != lastHash;
        string baselinePath = baselineName is null ? null : Path.Combine(folder, baselineName);
        long currentSize = exists ? new FileInfo(full).Length : 0;
        long baselineSize = baselinePath is not null && File.Exists(baselinePath) ? new FileInfo(baselinePath).Length : 0;
        bool binary = (exists && LooksBinary(full)) || (baselinePath is not null && File.Exists(baselinePath) && LooksBinary(baselinePath));
        bool large = currentSize > MaxDiffBytes || baselineSize > MaxDiffBytes;
        if (binary || large || (untracked && existed))
        {
            return new FileChange(relative, status, null, null, binary, large, revertable, conflict, null, false);
        }
        string before = baselinePath is not null && File.Exists(baselinePath) ? File.ReadAllText(baselinePath) : "";
        string after = exists ? File.ReadAllText(full) : "";
        TextDiff.Result diff = TextDiff.Compare(before, after);
        return new FileChange(relative, status, diff.Added, diff.Removed, false, false, revertable, conflict, withDiff ? diff.Text : null, diff.Truncated);
    }

    /// <summary>Whether the start of a file holds a NUL byte.</summary>
    private static bool LooksBinary(string path)
    {
        byte[] head = new byte[8192];
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int read = stream.Read(head, 0, head.Length);
        return Array.IndexOf(head, (byte)0, 0, read) >= 0;
    }

    /// <summary>What a revert did.</summary>
    /// <param name="Reverted">Paths put back.</param>
    /// <param name="Conflicts">Paths left alone because they changed since the assistant wrote them and <c>force</c> was not set.</param>
    /// <param name="Failed">Paths that could not be put back, with why.</param>
    public sealed record RevertResult(List<string> Reverted, List<string> Conflicts, List<(string Path, string Error)> Failed);

    /// <summary>Puts a file back as it was before the chat's tools changed it, or every changed file when <paramref name="onlyPath"/> is null.
    /// A file that changed since the assistant last wrote it is left alone unless <paramref name="force"/> is set.</summary>
    public static RevertResult Revert(User user, string threadId, Workspace workspace, string onlyPath, bool force, CancellationToken ct = default)
        => WorkspaceFolder(FolderFor(user, threadId), workspace) is { } folder ? Revert(folder, workspace, onlyPath, force, ct) : new RevertResult([], [], []);

    /// <summary>The same, for the journal kept in <paramref name="folder"/>.</summary>
    internal static RevertResult Revert(string folder, Workspace workspace, string onlyPath, bool force, CancellationToken ct = default)
    {
        RevertResult result = new([], [], []);
        using IDisposable mutations = FileMutationLocks.AcquireAll(ct);
        lock (JournalLock)
        {
            if (!File.Exists(Path.Combine(folder, JournalFile)))
            {
                return result;
            }
            JObject journal = Load(folder, workspace);
            if (journal is null)
            {
                result.Failed.Add((onlyPath ?? "", Availability(folder, workspace)));
                return result;
            }
            JObject files = (JObject)journal["files"];
            foreach (JProperty property in files.Properties().ToList())
            {
                JObject entry = (JObject)property.Value;
                string relative = entry["path"]!.ToString();
                if (onlyPath is not null && KeyFor(relative) != KeyFor(onlyPath))
                {
                    continue;
                }
                FileChange change = Describe(folder, workspace, entry, withDiff: false);
                if (change is null)
                {
                    continue;
                }
                if (!change.Revertable)
                {
                    result.Failed.Add((relative, "The earlier content of this file was too large to keep, so it cannot be put back."));
                    continue;
                }
                if (change.Conflict && !force)
                {
                    result.Conflicts.Add(relative);
                    continue;
                }
                try
                {
                    string baselineName = Text(entry["baseline"]);
                    long kept = baselineName is not null && File.Exists(Path.Combine(folder, baselineName)) ? new FileInfo(Path.Combine(folder, baselineName)).Length : 0;
                    PutBack(folder, workspace, entry);
                    journal["total"] = Math.Max(0, (journal["total"]?.Value<long>() ?? 0) - kept);
                    files.Remove(property.Name);
                    result.Reverted.Add(relative);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Failed.Add((relative, ex.Message));
                }
            }
            Save(folder, journal);
        }
        return result;
    }

    /// <summary>Restores one tracked file: the baseline's bytes back over it, or the file deleted when the assistant created it.</summary>
    private static void PutBack(string folder, Workspace workspace, JObject entry)
    {
        if (!TryRead(folder, workspace, entry, out string full, out string error))
        {
            throw new IOException(error);
        }
        string baselineName = Text(entry["baseline"]);
        if (baselineName is null)
        {
            if (File.Exists(full))
            {
                File.Delete(full);
            }
            return;
        }
        string temp = Path.Combine(Path.GetDirectoryName(full)!, $".llma-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.Copy(Path.Combine(folder, baselineName), temp, overwrite: true);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        File.Delete(Path.Combine(folder, baselineName));
    }
}

/// <summary>Records the file changes one tool call makes into a chat's journal. A journal that cannot be written never stops the change itself: it is logged and the
/// change is just not undoable.</summary>
public sealed class ChangeRecorder(string folder, Workspace workspace)
{
    /// <summary>Called right before the file at <paramref name="fullPath"/> is changed.</summary>
    public void Before(string fullPath)
    {
        Guard(() => ChangeJournalService.RecordBefore(folder, workspace, fullPath));
    }

    /// <summary>Called right after the file at <paramref name="fullPath"/> was changed.</summary>
    public void After(string fullPath)
    {
        Guard(() => ChangeJournalService.RecordAfter(folder, workspace, fullPath));
    }

    /// <summary>Runs a journal step, logging what goes wrong instead of letting it reach the tool.</summary>
    private static void Guard(Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            Logs.Warning($"[LLMAssistant] Could not record a file change: {ex.Message}");
        }
    }
}
