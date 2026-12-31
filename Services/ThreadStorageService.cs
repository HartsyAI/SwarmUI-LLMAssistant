using Newtonsoft.Json;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Hartsy.Extensions.LLMAssistant.LLMs;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Persists chat threads per-user via SwarmUI's GenericData store.</summary>
public static class ThreadStorageService
{
    public const string DataName = "llmassistant";
    public const string IndexKey = "thread_index";
    public const string ThreadPrefix = "thread_";

    /// <summary>Serializes every read-modify-write mutation in this service. <see cref="GetThread"/> parses
    /// a fresh copy each call, so two overlapping mutations of the same user's data (compare lanes finishing
    /// at once, multiple browser tabs, a retried request) would lost-update or corrupt the shared thread
    /// index — eg <see cref="UpdateIndex"/> reading a stale snapshot and re-inserting a since-removed row,
    /// producing a duplicate sidebar entry for the same thread. Every mutator below takes this lock around
    /// its whole get→mutate→save sequence, not just the final write; it's reentrant (System.Threading.Monitor)
    /// so a mutator that itself calls <see cref="SaveThread"/> under the lock does not deadlock.</summary>
    private static readonly object ThreadWriteLock = new();

    /// <summary>Gets the thread index for a user.</summary>
    public static JArray GetThreadIndex(User user)
    {
        string raw = GenericDataCache.Get(user, DataName, IndexKey);
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }
        try
        {
            return JArray.Parse(raw);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Runs an extension-owned metadata operation with a current, readable index under the thread write lock. Unlike the ordinary
    /// sidebar reader, it reports a damaged index so a metadata edit cannot replace a saved layout with an empty one. Callers must take any
    /// other locks only inside <paramref name="operation"/>, after this lock, and must not hold them while entering this method.</summary>
    internal static T WithIndexLock<T>(User user, Func<JArray, string, T> operation)
    {
        lock (ThreadWriteLock)
        {
            // This metadata operation must read the current user record: GenericDataCache is keyed by user ID and can outlive a deleted/recreated user.
            // The thread write lock keeps this direct read in step with the normal write-through index updates.
            if (user is null) return operation([], "This user is no longer available.");
            string raw = null;
            bool available;
            lock (user.SessionHandlerSource.DBLock)
            {
                available = user.MayCreateSessions;
                if (available) raw = user.GetGenericData(DataName, IndexKey);
            }
            if (!available) return operation([], "This user is no longer available.");
            if (string.IsNullOrEmpty(raw))
            {
                return operation([], null);
            }
            JArray index;
            try
            {
                index = JArray.Parse(raw);
            }
            catch (JsonException)
            {
                return operation(null, "The chat index could not be read; chat organization was not changed.");
            }
            // An incomplete row could hide a real chat or misclassify its mode. Refuse to mutate its organization rather than prune it.
            if (index.Any(token => token is not JObject row || row["id"]?.Type != JTokenType.String || string.IsNullOrEmpty(row.Value<string>("id"))
                || row["mode"] is { Type: not (JTokenType.String or JTokenType.Null) }
                || row["mode"]?.Type == JTokenType.String && !string.IsNullOrEmpty(row.Value<string>("mode")) && !ThreadModes.IsValid(row.Value<string>("mode"))
                || row[Sessions.SessionFields.Parent] is { Type: not (JTokenType.String or JTokenType.Null) }))
            {
                return operation(null, "The chat index could not be read; chat organization was not changed.");
            }
            // An old index can contain duplicate rows. Equivalent classifications are harmless, but conflicting ones make it unsafe to decide which placements to retain.
            Dictionary<string, (string Mode, bool IsSession)> seen = new(StringComparer.Ordinal);
            foreach (JObject row in index.OfType<JObject>())
            {
                string id = row.Value<string>("id");
                (string Mode, bool IsSession) classification = (row.Value<string>("mode") == ThreadModes.Code ? ThreadModes.Code : ThreadModes.Chat,
                    !string.IsNullOrEmpty(row.Value<string>(Sessions.SessionFields.Parent)));
                if (seen.TryGetValue(id, out (string Mode, bool IsSession) previous) && previous != classification)
                {
                    return operation(null, "The chat index could not be read; chat organization was not changed.");
                }
                seen[id] = classification;
            }
            return operation(index, null);
        }
    }

    /// <summary>Gets a full thread by ID. The returned blob is guaranteed branch-shaped (every message
    /// carries <c>parentId</c> and the thread carries <c>activeLeafId</c>) via lazy migration.</summary>
    public static JObject GetThread(User user, string threadId)
    {
        if (user is null || string.IsNullOrEmpty(threadId)) return null;
        string raw;
        // GenericData is keyed by user ID. A request holding a deleted User object must not
        // read a different account recreated with the same ID while that request was in flight.
        lock (user.SessionHandlerSource.DBLock)
        {
            if (!user.MayCreateSessions) return null;
            raw = user.GetGenericData(DataName, ThreadPrefix + threadId);
        }
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }
        try
        {
            JObject thread = JObject.Parse(raw);
            EnsureTreeShape(thread);
            return thread;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Upgrades a thread blob in-memory to the branch (tree) shape: every message gets an
    /// <c>id</c> and a <c>parentId</c>, and the thread gets an <c>activeLeafId</c>. Legacy (pre-branching)
    /// threads are linear — each message's parent is the message before it and the active leaf is the last
    /// message. Idempotent: a thread that already carries branch metadata is left untouched. The upgrade is
    /// persisted on the next <see cref="SaveThread"/>; a read-only load just recomputes it (cheap).</summary>
    public static void EnsureTreeShape(JObject thread)
    {
        if (thread?["messages"] is not JArray messages || messages.Count == 0)
        {
            return;
        }
        string prevId = null;
        foreach (JToken tok in messages)
        {
            if (tok is not JObject m)
            {
                continue;
            }
            if (m["id"] is null || string.IsNullOrEmpty(m["id"].ToString()))
            {
                m["id"] = Guid.NewGuid().ToString("N");
            }
            if (!m.ContainsKey("parentId"))
            {
                m["parentId"] = prevId is null ? JValue.CreateNull() : new JValue(prevId);
            }
            prevId = m["id"].ToString();
        }
        if (thread["activeLeafId"] is null || string.IsNullOrEmpty(thread["activeLeafId"].ToString()))
        {
            thread["activeLeafId"] = prevId; // last message id
        }
    }

    /// <summary>Returns the linear "active path" of a thread — the chain from the root down to
    /// <c>activeLeafId</c>, oldest first. This is the conversation the user currently sees and the
    /// history handed to the LLM; off-path branches are excluded. Falls back to the last message when
    /// no valid active leaf is set. Cycle-safe.</summary>
    public static List<JObject> GetActivePath(JObject thread)
    {
        List<JObject> path = [];
        if (thread?["messages"] is not JArray messages || messages.Count == 0)
        {
            return path;
        }
        Dictionary<string, JObject> byId = new();
        foreach (JToken tok in messages)
        {
            if (tok is JObject m && m["id"]?.ToString() is string id && !string.IsNullOrEmpty(id))
            {
                byId[id] = m;
            }
        }
        string leaf = thread["activeLeafId"]?.ToString();
        if (string.IsNullOrEmpty(leaf) || !byId.ContainsKey(leaf))
        {
            leaf = (messages[^1] as JObject)?["id"]?.ToString();
        }
        HashSet<string> visited = [];
        string cur = leaf;
        while (!string.IsNullOrEmpty(cur) && byId.TryGetValue(cur, out JObject node) && visited.Add(cur))
        {
            path.Add(node);
            cur = node["parentId"] is null || node["parentId"].Type == JTokenType.Null ? null : node["parentId"].ToString();
        }
        path.Reverse();
        return path;
    }

    /// <summary>Resolves a message's parentId as a string (null for a root message).</summary>
    private static string ParentIdOf(JObject message)
    {
        JToken pid = message?["parentId"];
        return pid is null || pid.Type == JTokenType.Null ? null : pid.ToString();
    }

    /// <summary>Saves a thread and updates the index. <paramref name="touch"/> false is for a change that is not activity in the chat (a pin): <c>updatedAt</c> and the
    /// chat's place in the index stay as they were, so the chat is not moved up the list, and the search index does not read it again.</summary>
    public static void SaveThread(User user, JObject thread, bool touch = true)
    {
        lock (ThreadWriteLock)
        {
            string threadId = thread["id"]?.ToString();
            if (string.IsNullOrEmpty(threadId))
            {
                threadId = GenerateThreadId();
                thread["id"] = threadId;
            }
            if (touch || thread["updatedAt"] is null)
            {
                thread["updatedAt"] = DateTime.UtcNow.ToString("o");
            }
            if (thread["createdAt"] is null)
            {
                thread["createdAt"] = DateTime.UtcNow.ToString("o");
            }
            JArray messages = thread["messages"] as JArray ?? [];
            EnsureTreeShape(thread);
            // messageCount reflects the active branch (what the user sees), not every node across all branches.
            thread["messageCount"] = GetActivePath(thread).Count;
            // Auto-title: if the title is missing or is a placeholder, derive one from the first user message.
            string currentTitle = thread["title"]?.ToString();
            if (IsPlaceholderTitle(currentTitle))
            {
                string derived = DeriveTitleFromMessages(messages);
                if (!string.IsNullOrEmpty(derived))
                {
                    thread["title"] = derived;
                }
            }
            // Save thread data
            user.SaveGenericData(DataName, ThreadPrefix + threadId, thread.ToString(Formatting.None));
            // Update index
            UpdateIndex(user, thread, touch);
        }
    }

    /// <summary>Whether this thread should get an LLM-generated title: it's right after the first
    /// exchange (exactly one user turn + one reply on the active path) and nothing has claimed the
    /// title yet — neither a prior auto-generation attempt nor a manual rename (both set
    /// <c>titleAutoGenerated</c> via <see cref="MarkTitleClaimed"/> so this never fires twice or
    /// clobbers a name the user picked).</summary>
    public static bool NeedsGeneratedTitle(JObject thread)
    {
        return thread is not null
            && thread["titleAutoGenerated"]?.Value<bool>() != true
            && GetActivePath(thread).Count == 2;
    }

    /// <summary>Marks a thread's title as claimed — set right before an auto-title generation attempt
    /// (success or failure) and on manual rename, so <see cref="NeedsGeneratedTitle"/> never fires again
    /// for this thread. Does not itself change the title or save; caller sets title (if any) first.</summary>
    public static void MarkTitleClaimed(JObject thread)
    {
        if (thread is not null)
        {
            thread["titleAutoGenerated"] = true;
        }
    }

    /// <summary>Returns true if the given title is null, empty, or a known placeholder.</summary>
    private static bool IsPlaceholderTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }
        if (title == "New Thread" || title == "New Chat" || title == "Untitled")
        {
            return true;
        }
        if (title.StartsWith("Chat with ", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    /// <summary>Collapses internal whitespace/newlines to single spaces and caps length for use as a
    /// title. 150 chars is generous on purpose \u2014 this is a fallback shown until a real LLM-generated
    /// title lands (or the user renames it), and the sidebar's CSS ellipsis handles the actual visual
    /// truncation as the sidebar is resized, so this cap shouldn't be the thing limiting what's visible.</summary>
    private static string NormalizeTitleText(string text, int maxLen = 150)
    {
        string flat = string.Join(' ', text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length > maxLen ? flat[..maxLen] + "\u2026" : flat;
    }

    /// <summary>Derives a short title from the first user message in a thread, or null if none.</summary>
    private static string DeriveTitleFromMessages(JArray messages)
    {
        if (messages is null)
        {
            return null;
        }
        foreach (JToken msg in messages)
        {
            string role = msg["role"]?.ToString();
            if (role != Roles.User)
            {
                continue;
            }
            string content = msg["content"]?.ToString();
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }
            return NormalizeTitleText(content.Trim());
        }
        return null;
    }

    /// <summary>Creates a new empty thread for the given assistant and saves it. Used by the
    /// chat endpoint when the user sends a first message without an existing thread.
    /// Returns the freshly-created thread blob (caller can read the assigned <c>id</c>).</summary>
    public static JObject CreateThread(User user, string assistantId, string title = null, string mode = null, string workspace = null, string projectId = null, long? projectRevision = null, string scopeToken = null, bool? toolsEnabled = null)
        => CreateInitializedThread(user, assistantId, title, mode, workspace, thread =>
        {
            if (!string.IsNullOrEmpty(projectId) && projectRevision is > 0)
            {
                thread["projectId"] = projectId;
                thread["projectRevision"] = projectRevision.Value;
            }
            if (scopeToken is not null) thread["scopeToken"] = scopeToken;
            if (toolsEnabled is bool enabled)
            {
                thread["toolsEnabled"] = enabled;
            }
        });

    /// <summary>Initializes a new thread completely before its first save makes it visible to other requests.</summary>
    internal static JObject CreateInitializedThread(User user, string assistantId, string title, string mode, string workspace, Action<JObject> initialize)
    {
        string threadId = GenerateThreadId();
        string now = DateTime.UtcNow.ToString("o");
        JObject thread = new()
        {
            ["id"] = threadId,
            ["title"] = title ?? "New Thread",
            ["assistantId"] = assistantId ?? "",
            ["mode"] = ThreadModes.IsValid(mode) ? mode : ThreadModes.Chat,
            ["createdAt"] = now,
            ["updatedAt"] = now,
            ["messages"] = new JArray(),
            ["messageCount"] = 0
        };
        // The workspace must be part of the first saved version, not a later update. Otherwise
        // another client or a resumed session could see this new code chat in the default folder.
        if (!string.IsNullOrEmpty(workspace))
        {
            thread["workspace"] = workspace;
        }
        initialize?.Invoke(thread);
        SaveThread(user, thread);
        return thread;
    }

    /// <summary>The longest message id kept.</summary>
    public const int MaxMessageIdChars = 64;

    /// <summary>Whether a caller's message id can be kept: letters, digits, dashes and underscores only, as the page puts ids into selectors.</summary>
    public static bool IsValidMessageId(string id) => id is { Length: > 0 and <= MaxMessageIdChars } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Gives a message about to join <paramref name="messages"/> an id of its own: one that is missing, cannot be kept or is taken is replaced. Done under the write lock, so of two
    /// requests with one id only the first keeps it; a message that was its own parent would cut the history off the branch showing.</summary>
    internal static void ClaimMessageId(JArray messages, JObject message)
    {
        string id = message["id"]?.ToString();
        if (!IsValidMessageId(id) || messages.OfType<JObject>().Any(m => m["id"]?.ToString() == id))
        {
            message["id"] = Guid.NewGuid().ToString("N");
        }
    }

    /// <summary>Appends a single message to a thread and persists. The message is expected to
    /// have at minimum <c>role</c> and <c>content</c>; <c>id</c> and <c>timestamp</c> are filled
    /// in if missing, and an id the chat cannot take is replaced (see <see cref="ClaimMessageId"/>). Returns the updated thread, or null if not found.</summary>
    public static JObject AppendMessage(User user, string threadId, JObject message, string expectedLeaf = null)
    {
        if (message is null)
        {
            return null;
        }
        // Atomic get→add→save so an overlapping mutation of the same thread (another tab, a retried
        // request) can't lost-update it or race the shared index (see ThreadWriteLock).
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || expectedLeaf is not null && ((thread.Value<string>("activeLeafId") ?? "") != expectedLeaf || GenerationCancellationRegistry.IsActive(threadId)))
            {
                return null;
            }
            JArray messages = thread["messages"] as JArray ?? [];
            ClaimMessageId(messages, message);
            if (message["timestamp"] is null)
            {
                message["timestamp"] = DateTime.UtcNow.ToString("o");
            }
            // Branch model: a new message hangs off the current active leaf and becomes the new leaf. For a
            // linear thread the active leaf is the last message, so this is identical to a plain append.
            if (!message.ContainsKey("parentId"))
            {
                string leaf = thread["activeLeafId"]?.ToString();
                message["parentId"] = string.IsNullOrEmpty(leaf) ? JValue.CreateNull() : new JValue(leaf);
            }
            messages.Add(message);
            thread["messages"] = messages;
            thread["activeLeafId"] = message["id"];
            if (ChatDocuments.HasDocuments(message))
            {
                thread[ChatDocuments.ThreadFlag] = true;
            }
            SaveThread(user, thread);
            Schedules.TaskEvents.AfterMessage(user, thread, message);
            return thread;
        }
    }

    /// <summary>Appends <paramref name="message"/> as a child of an EXPLICIT parent (not the current
    /// active leaf), optionally making it the new active leaf. Backs side-by-side compare, where the N
    /// model replies must all hang off the same user message regardless of which finishes first — using
    /// the active leaf as the parent would (racily) chain lane 2 onto lane 1's reply.</summary>
    public static JObject AppendChild(User user, string threadId, string parentId, JObject message, bool setActive)
    {
        if (message is null)
        {
            return null;
        }
        // Atomic get→add→save so concurrent compare-lane appends don't lost-update each other.
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            JArray messages = thread["messages"] as JArray ?? [];
            ClaimMessageId(messages, message);
            if (message["timestamp"] is null)
            {
                message["timestamp"] = DateTime.UtcNow.ToString("o");
            }
            message["parentId"] = string.IsNullOrEmpty(parentId) ? JValue.CreateNull() : new JValue(parentId);
            messages.Add(message);
            thread["messages"] = messages;
            if (setActive)
            {
                thread["activeLeafId"] = message["id"];
            }
            SaveThread(user, thread);
            if (setActive)
            {
                Schedules.TaskEvents.AfterMessage(user, thread, message);
            }
            return thread;
        }
    }

    /// <summary>Points the thread's active path at <paramref name="messageId"/> — i.e. the rendered
    /// conversation becomes root→that message, and the next appended message branches from it. Backs the
    /// Fork action and the branch-switcher pager. Returns the updated thread, or null if not found.</summary>
    public static JObject SetActiveLeaf(User user, string threadId, string messageId)
    {
        if (string.IsNullOrEmpty(messageId))
        {
            return null;
        }
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["messages"] is not JArray messages)
            {
                return null;
            }
            if (!messages.OfType<JObject>().Any(m => m["id"]?.ToString() == messageId))
            {
                return null;
            }
            thread["activeLeafId"] = messageId;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Changes a thread under the write lock: <paramref name="change"/> edits the loaded thread and returns whether to save it. Returns the thread as
    /// it now is (saved or not), or null if it was not found. The one place a feature that adds fields to a thread (sessions) goes through, so none of
    /// them does its own get-edit-save.</summary>
    public static JObject Mutate(User user, string threadId, Func<JObject, bool> change, bool touch = true)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            if (change(thread))
            {
                SaveThread(user, thread, touch);
            }
            return thread;
        }
    }

    /// <summary>Pins or unpins a chat (<c>pinned</c> on the thread and its index row). Not activity in the chat: it keeps its date and place in the index. Returns the thread,
    /// or null if not found. A session cannot be pinned (it is listed under the chat that started it): that is <paramref name="refused"/> set, and the thread is returned unchanged.</summary>
    public static JObject SetPinned(User user, string threadId, bool pinned, out bool refused)
    {
        bool isSession = false;
        JObject thread = Mutate(user, threadId, t =>
        {
            if (t[Sessions.SessionFields.Parent] is { Type: not JTokenType.Null } parent && !string.IsNullOrEmpty(parent.ToString()))
            {
                isSession = true;
                return false;
            }
            if (pinned)
            {
                t["pinned"] = true;
            }
            else
            {
                t.Remove("pinned");
            }
            return true;
        }, touch: false);
        refused = isSession;
        return thread;
    }

    /// <summary>Saves a chat made by an import as a new chat of this user: it gets a new id and the current time as <c>createdAt</c>, whatever the blob carried, and its title is claimed
    /// so the automatic title never replaces it. Returns the saved chat.</summary>
    public static JObject SaveImported(User user, JObject blob)
    {
        JObject thread = (JObject)blob.DeepClone();
        thread["id"] = GenerateThreadId();
        thread["createdAt"] = DateTime.UtcNow.ToString("o");
        thread.Remove("updatedAt");
        MarkTitleClaimed(thread);
        SaveThread(user, thread);
        return thread;
    }

    /// <summary>Saves whether the chat is an ordinary chat or a coding session (<see cref="ThreadModes"/>). Returns the updated thread, or null if not found or the mode is unknown.</summary>
    internal static JObject SetModeUnderIndexLock(User user, string threadId, string mode)
    {
        if (!ThreadModes.IsValid(mode))
        {
            return null;
        }
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["taskRunId"] is not null)
            {
                return null;
            }
            if (thread.Value<string>("mode") != mode) thread.Remove("scopeToken");
            thread["mode"] = mode;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Saves which workspace the chat's code tools work in (a <see cref="Workspace"/> id; null or empty clears it back to the user's default).
    /// Returns the updated thread, or null if not found.</summary>
    public static JObject SetWorkspace(User user, string threadId, string workspaceId, string scopeToken = null)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["taskRunId"] is not null)
            {
                return null;
            }
            if (thread["projectId"] is { Type: not JTokenType.Null } && (thread.Value<string>("workspace") ?? "") != (workspaceId ?? ""))
            {
                return null;
            }
            if ((thread["workspace"]?.ToString() ?? "user:default") != (string.IsNullOrEmpty(workspaceId) ? "user:default" : workspaceId))
            {
                InvalidateChecks(thread);
            }
            if (string.IsNullOrEmpty(workspaceId))
            {
                thread.Remove("workspace");
            }
            else
            {
                thread["workspace"] = workspaceId;
            }
            if (scopeToken is not null) thread["scopeToken"] = scopeToken;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Atomically refreshes an existing project chat after its requested project revision and member were validated.</summary>
    internal static JObject RefreshProject(User user, string threadId, string projectId, long projectRevision, string expectedWorkspace, string workspaceId, string scopeToken = null)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["taskRunId"] is not null || thread.Value<string>("projectId") != projectId
                || (thread.Value<string>("workspace") ?? "") != (expectedWorkspace ?? "")) return null;
            if (thread.Value<string>("workspace") != workspaceId || thread.Value<long?>("projectRevision") != projectRevision) InvalidateChecks(thread);
            thread["workspace"] = workspaceId;
            thread["projectRevision"] = projectRevision;
            if (scopeToken is not null) thread["scopeToken"] = scopeToken;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Detach a chat from its project without changing its messages or workspace files.</summary>
    internal static JObject DetachProject(User user, string threadId, string expectedProject, string expectedScope, string workspaceId, string scopeToken)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["taskRunId"] is not null || thread.Value<string>("projectId") != expectedProject
                || thread.Value<string>("scopeToken") != expectedScope) return null;
            thread.Remove("projectId");
            thread.Remove("projectRevision");
            thread.Remove(ProjectWorktrees.Field);
            thread["workspace"] = workspaceId;
            thread["scopeToken"] = scopeToken;
            InvalidateChecks(thread);
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Persist the invalidation across reloads, including checks on other branches of this chat.</summary>
    public static void InvalidateChecks(User user, string threadId)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is not null && InvalidateChecks(thread))
            {
                SaveThread(user, thread);
            }
        }
    }

    /// <summary>Mark existing checks only. A later check describes the new files.</summary>
    internal static bool InvalidateChecks(JObject thread)
    {
        bool changed = false;
        foreach (JObject message in (thread["messages"] as JArray)?.OfType<JObject>() ?? [])
        {
            foreach (JObject call in (message["toolCalls"] as JArray)?.OfType<JObject>() ?? [])
            {
                if (call["name"]?.ToString() == "code_check" && call["checkStale"] is not JValue { Value: true })
                {
                    call["checkStale"] = true;
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>Replaces the chat's task list (<c>[{content, status}]</c>), which the model keeps up to date as it works through a job. Returns the
    /// updated thread, or null if not found.</summary>
    public static JObject SetTodos(User user, string threadId, JArray todos)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            thread["todos"] = todos;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Saves how the thread approves tool calls (<c>auto</c>, <c>ask</c> or <c>plan</c>). Returns the updated thread, or null if not found.</summary>
    public static JObject SetApprovalMode(User user, string threadId, string mode)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            thread["approvalMode"] = mode;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>The most compaction summaries a thread keeps; the oldest go first. A summary only ever applies to the branch it was made on, so
    /// a long conversation that was compacted many times keeps the recent ones, which are the ones its live branches can still use.</summary>
    public const int MaxCompactionRecords = 12;

    /// <summary>Saves a compaction summary (see <c>CompactionRecord.ToJson</c>) on the thread. Returns the updated thread, or null if not found.</summary>
    public static JObject AddCompaction(User user, string threadId, JObject record)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            JArray list = thread["compactions"] as JArray ?? [];
            list.Add(record);
            while (list.Count > MaxCompactionRecords)
            {
                list.RemoveAt(0);
            }
            thread["compactions"] = list;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Moves the chat's prune watermark (see <c>CompactionPlanner.Pruned</c>) to <paramref name="throughId"/>, the newest message whose old tool results are
    /// stubbed, and records <paramref name="tipId"/>, the newest message the chat had then. Returns the updated thread, or null if the chat is gone.</summary>
    public static JObject SetPruneMark(User user, string threadId, string throughId, string tipId)
    {
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            thread["pruneThrough"] = throughId;
            thread["pruneTip"] = tipId;
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Adds <paramref name="newMessage"/> as a sibling of <paramref name="refMessageId"/> (same
    /// parent) and makes it the active leaf — creating a new branch alongside the existing one. Backs the
    /// "edit a message into a new branch" flow. Returns the updated thread, or null if the ref isn't found.</summary>
    public static JObject AddBranch(User user, string threadId, string refMessageId, JObject newMessage)
    {
        if (newMessage is null || string.IsNullOrEmpty(refMessageId))
        {
            return null;
        }
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["messages"] is not JArray messages)
            {
                return null;
            }
            JObject refNode = messages.OfType<JObject>().FirstOrDefault(m => m["id"]?.ToString() == refMessageId);
            if (refNode is null)
            {
                return null;
            }
            ClaimMessageId(messages, newMessage);
            if (newMessage["timestamp"] is null)
            {
                newMessage["timestamp"] = DateTime.UtcNow.ToString("o");
            }
            newMessage["parentId"] = refNode["parentId"]?.DeepClone() ?? JValue.CreateNull();
            messages.Add(newMessage);
            thread["messages"] = messages;
            thread["activeLeafId"] = newMessage["id"];
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Removes a message and its entire subtree (all descendant branches) by id and persists.
    /// In the branch model a message can have children; deleting it must drop them too or they'd orphan.
    /// If the active leaf was inside the removed subtree, it falls back to the deleted message's parent.
    /// Returns the updated thread, or null if the thread or message wasn't found.</summary>
    public static JObject DeleteMessage(User user, string threadId, string messageId)
    {
        if (string.IsNullOrEmpty(messageId))
        {
            return null;
        }
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null || thread["messages"] is not JArray messages)
            {
                return null;
            }
            JObject target = messages.OfType<JObject>().FirstOrDefault(m => m["id"]?.ToString() == messageId);
            if (target is null)
            {
                return null;
            }
            // Collect the target plus every transitive descendant.
            HashSet<string> toRemove = [messageId];
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (JObject m in messages.OfType<JObject>())
                {
                    string id = m["id"]?.ToString();
                    string pid = ParentIdOf(m);
                    if (id is not null && pid is not null && toRemove.Contains(pid) && !toRemove.Contains(id))
                    {
                        toRemove.Add(id);
                        grew = true;
                    }
                }
            }
            string parentOfDeleted = ParentIdOf(target);
            JArray survivors = [];
            foreach (JObject m in messages.OfType<JObject>())
            {
                if (!toRemove.Contains(m["id"]?.ToString()))
                {
                    survivors.Add(m);
                }
            }
            thread["messages"] = survivors;
            string leaf = thread["activeLeafId"]?.ToString();
            if (string.IsNullOrEmpty(leaf) || toRemove.Contains(leaf))
            {
                thread["activeLeafId"] = parentOfDeleted is null ? JValue.CreateNull() : new JValue(parentOfDeleted);
            }
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Replaces the <c>content</c> field of a single message and persists. Other fields
    /// (role, toolCalls, timestamp) are left intact. Returns the updated thread, or null if not found.</summary>
    public static JObject EditMessage(User user, string threadId, string messageId, string newContent)
    {
        if (string.IsNullOrEmpty(messageId))
        {
            return null;
        }
        lock (ThreadWriteLock)
        {
            JObject thread = GetThread(user, threadId);
            if (thread is null)
            {
                return null;
            }
            if (thread["messages"] is not JArray messages)
            {
                return null;
            }
            JObject target = messages.OfType<JObject>().FirstOrDefault(m => m["id"]?.ToString() == messageId);
            if (target is null)
            {
                return null;
            }
            target["content"] = newContent ?? "";
            target["editedAt"] = DateTime.UtcNow.ToString("o");
            SaveThread(user, thread);
            return thread;
        }
    }

    /// <summary>Deletes a thread and removes it from the index. Succeeds if either the thread blob or
    /// its index entry existed — an index row can outlive its blob (eg an orphaned entry from an old
    /// bug, or a manually-edited data file), and the user's intent ("get this out of my chat list") is
    /// satisfied either way. Reporting 404 here just traps them with a phantom entry they can never clear.</summary>
    public static bool DeleteThread(User user, string threadId)
    {
        if (user is null || string.IsNullOrEmpty(threadId)) return false;
        // Read before it goes: its attached documents are removed with it.
        JObject deleted;
        bool existed;
        lock (ThreadWriteLock)
        {
            bool blobDeleted;
            // Core DeleteGenericData does not check account lifetime. Keep the check and delete
            // under its own store lock so an old request cannot delete a recreated account's chat.
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return false;
                deleted = GetThread(user, threadId);
                blobDeleted = user.DeleteGenericData(DataName, ThreadPrefix + threadId);
            }
            bool indexHadEntry = RemoveFromIndex(user, threadId);
            // What the chat's file tools changed (the saved earlier versions) goes with it.
            lock (user.SessionHandlerSource.DBLock)
            {
                if (user.MayCreateSessions) ChangeJournalService.DeleteForThread(user, threadId);
            }
            existed = blobDeleted || indexHadEntry;
        }
        // Outside the lock: this reads the user's other chats, to keep a document one of them still refers to.
        if (deleted is not null)
        {
            ChatDocuments.DeleteForThread(user, deleted);
        }
        return existed;
    }

    /// <summary>Generates a unique thread ID.</summary>
    public static string GenerateThreadId()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static void UpdateIndex(User user, JObject thread, bool touch = true)
    {
        JArray index = GetThreadIndex(user);
        string threadId = thread["id"].ToString();
        // Remove existing entry if present (a change that is not activity puts the row back where it was).
        JToken existing = index.FirstOrDefault(t => t["id"]?.ToString() == threadId);
        int position = 0;
        if (existing is not null)
        {
            position = touch ? 0 : index.IndexOf(existing);
            index.Remove(existing);
        }
        // Build summary from the active branch — the conversation the user actually sees.
        List<JObject> active = GetActivePath(thread);
        string title = thread["title"]?.ToString();
        if (string.IsNullOrEmpty(title) && active.Count > 0)
        {
            string firstMsg = active[0]?["content"]?.ToString();
            title = string.IsNullOrWhiteSpace(firstMsg) ? "New Thread" : NormalizeTitleText(firstMsg.Trim());
        }
        // Build searchable preview from active-branch message content
        string preview = "";
        if (active.Count > 0)
        {
            preview = string.Join(" ", active.Select(m => m["content"]?.ToString() ?? ""));
            if (preview.Length > 200)
            {
                preview = preview[..200];
            }
        }
        // True if any point in the tree (any branch, not just the active one) has more than one child —
        // ie an edit or regenerate created a sibling somewhere. Lets the sidebar show a branch indicator
        // without fetching the full thread for every row.
        bool hasBranches = thread["messages"] is JArray allMessages
            && allMessages.OfType<JObject>()
                .GroupBy(m => m["parentId"] is null || m["parentId"].Type == JTokenType.Null ? null : m["parentId"].ToString())
                .Any(g => g.Count() > 1);
        JObject summary = new()
        {
            ["id"] = threadId,
            ["title"] = title ?? "New Thread",
            ["preview"] = preview,
            ["createdAt"] = thread["createdAt"],
            ["updatedAt"] = thread["updatedAt"],
            ["messageCount"] = thread["messageCount"],
            ["assistantId"] = thread["assistantId"],
            ["hasBranches"] = hasBranches,
            // So the sidebar can filter code sessions from ordinary chats without loading each thread.
            ["mode"] = thread["mode"] ?? ThreadModes.Chat,
        };
        if (thread["workspace"] is not null)
        {
            summary["workspace"] = thread["workspace"];
        }
        if (thread["projectId"] is { Type: not JTokenType.Null })
        {
            summary["projectId"] = thread["projectId"];
            summary["projectRevision"] = thread["projectRevision"];
        }
        if (ChatLibrary.ThreadOrdering.IsPinned(thread))
        {
            summary["pinned"] = true;
        }
        // A chat the assistant started: where it hangs in the list and how it is doing, so the sidebar needs no thread loads.
        foreach (string field in new[] { Sessions.SessionFields.Parent, Sessions.SessionFields.Status, Sessions.SessionFields.Depth, Schedules.ScheduleFields.HostMarker, "workspaceWait", "workspaceWaitSince", "workspaceBlocker" })
        {
            if (thread[field] is { Type: not JTokenType.Null } value)
            {
                summary[field] = value;
            }
        }
        // Insert at beginning (most recent first)
        index.Insert(Math.Min(position, index.Count), summary);
        GenericDataCache.Save(user, DataName, IndexKey, index.ToString(Formatting.None));
    }

    /// <summary>Removes a thread's entry from the index, if present. Returns whether anything was removed.</summary>
    private static bool RemoveFromIndex(User user, string threadId)
    {
        JArray index = GetThreadIndex(user);
        // A stale index can carry more than one row for the same id (see ThreadWriteLock) — strip all of them.
        List<JToken> matches = index.Where(t => t["id"]?.ToString() == threadId).ToList();
        if (matches.Count == 0)
        {
            return false;
        }
        foreach (JToken m in matches)
        {
            index.Remove(m);
        }
        GenericDataCache.Save(user, DataName, IndexKey, index.ToString(Formatting.None));
        return true;
    }
}
