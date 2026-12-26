using System.Runtime.CompilerServices;
using System.IO;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Coordinates workspace changes with work already using the same chat's workspace.</summary>
public static class WorkspaceOperationCoordinator
{
    /// <summary>The operation can be retried after an in-progress workspace change completes.</summary>
    public const string ChangeInProgress = "A workspace change is in progress. Try again.";
    /// <summary>A workspace is reserved by another running chat or task.</summary>
    public const string PhysicalScopeBusy = "Another chat or task is using this workspace. Wait for it to finish and try again.";
    /// <summary>The same chat is already running another operation.</summary>
    public const string ThreadBusy = "This chat is already running an operation. Wait for it to finish or stop it first.";
    private sealed class UserState
    {
        public Dictionary<string, int> Active = new(StringComparer.Ordinal);
        public HashSet<string> Changing = new(StringComparer.Ordinal);
        public HashSet<string> Running = new(StringComparer.Ordinal);
        public Dictionary<string, int> Direct = new(StringComparer.Ordinal);
    }

    private sealed class Lease(User user, string threadId, bool changing) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                UserState state = States.GetValue(user, _ => new UserState());
                if (changing) { state.Changing.Remove(threadId); _writes--; }
                else if (state.Active.TryGetValue(threadId, out int count))
                {
                    if (count == 1) state.Active.Remove(threadId);
                    else state.Active[threadId] = count - 1;
                    _active--;
                }
            }
        }
    }

    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<User, UserState> States = new();
    private static int _active;
    private static int _writes;
    private static bool _changingRoots;

    private static string Canonical(string id) => string.IsNullOrEmpty(id) ? "user:default" : id;

    private sealed class ExecutionLease(User user, string threadId, bool direct) : IDisposable
    {
        private bool _released;
        internal IDisposable Physical;
        public void Dispose()
        {
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                UserState state = States.GetValue(user, _ => new UserState());
                if (!direct) state.Running.Remove(threadId);
                else if (state.Direct.TryGetValue(threadId, out int count))
                {
                    if (count == 1) state.Direct.Remove(threadId);
                    else state.Direct[threadId] = count - 1;
                }
                Physical?.Dispose();
            }
        }
    }

    /// <summary>Excludes simultaneous generations and manual tools in one chat. The caller must hold a workspace lease for its lifetime.
    /// Separate manual calls can coexist, preserving the existing concurrent tool API.</summary>
    public static IDisposable TryBeginExecution(User user, string threadId, bool direct = false)
        => TryBeginExecution(user, threadId, out _, direct);

    /// <summary>Also reports whether a reservation failed because the workspace is busy or unavailable.</summary>
    public static IDisposable TryBeginExecution(User user, string threadId, out string error, bool direct = false)
    {
        JObject thread = ThreadStorageService.GetThread(user, threadId);
        IDisposable physical = TryBeginPhysicalScope(user, thread, out error, threadId, thread?.Value<string>("taskRunId"));
        if (physical is null) return null;
        lock (Gate)
        {
            UserState state = States.GetValue(user, _ => new UserState());
            if (state.Running.Contains(threadId) || (!direct && state.Direct.ContainsKey(threadId))) { physical.Dispose(); error = ThreadBusy; return null; }
            if (direct) state.Direct[threadId] = state.Direct.GetValueOrDefault(threadId) + 1;
            else state.Running.Add(threadId);
            return new ExecutionLease(user, threadId, direct) { Physical = physical };
        }
    }

    private sealed record PhysicalOwner(string[] Roots, string UserId, string ThreadId, string TaskId);
    private static readonly List<PhysicalOwner> ActiveRoots = [];

    private sealed class PhysicalLease(PhysicalOwner owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (Gate)
            {
                if (!_released) { _released = true; ActiveRoots.Remove(owner); }
            }
        }
    }

    private static bool Overlaps(string a, string b)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return a.Equals(b, comparison) || a.StartsWith(Path.EndsInDirectorySeparator(b) ? b : b + Path.DirectorySeparatorChar, comparison)
            || b.StartsWith(Path.EndsInDirectorySeparator(a) ? a : a + Path.DirectorySeparatorChar, comparison);
    }

    private static string[] PhysicalRoots(User user, JObject thread)
    {
        if (thread is null) return null;
        // Chat-only conversations have no coding scope and must not block unrelated chats.
        if (thread.Value<string>("mode") != "code" && string.IsNullOrEmpty(thread.Value<string>("scopeToken"))) return [];
        List<string> roots = [];
        string projectId = thread.Value<string>("projectId");
        if (!string.IsNullOrEmpty(projectId))
        {
            (JObject project, string error) = ProjectStore.Get(user, projectId);
            if (error is not null || project?.Value<long?>("revision") != thread.Value<long?>("projectRevision") || project["members"] is not JArray members) return null;
            foreach (JObject member in members.OfType<JObject>())
            {
                (Workspace workspace, _) = ProjectWorktrees.ResolveMember(user, thread, member.Value<string>("workspaceId"));
                if (workspace is null) return null;
                roots.Add(Path.TrimEndingDirectorySeparator(ProjectWorktrees.Canonical(workspace.Root)));
            }
        }
        else
        {
            string id = thread.Value<string>("workspace");
            Workspace workspace = WorkspaceService.Resolve(user, id == "user:default" ? "" : id);
            if (workspace is null) return null;
            roots.Add(Path.TrimEndingDirectorySeparator(ProjectWorktrees.Canonical(workspace.Root)));
        }
        return roots.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    /// <summary>Reserves every physical project root atomically across users and overlapping paths. Call while workspace bindings are pinned.</summary>
    public static IDisposable TryBeginPhysicalScope(User user, JObject scope, out string error, string threadId = null, string taskId = null)
    {
        string[] roots;
        try { roots = PhysicalRoots(user, scope); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { roots = null; }
        if (roots is null) { error = "The workspace folders could not be verified. Reopen the project and try again."; return null; }
        return TryBeginPhysicalRoots(roots, out error, user?.UserID, threadId, taskId);
    }

    internal static IDisposable TryBeginPhysicalRoots(string[] roots, out string error, string userId = null, string threadId = null, string taskId = null)
    {
        lock (Gate)
        {
            if (ActiveRoots.Any(active => active.Roots.Any(a => roots.Any(b => Overlaps(a, b)))))
            {
                error = PhysicalScopeBusy;
                return null;
            }
            PhysicalOwner owner = new(roots, userId, threadId, taskId);
            ActiveRoots.Add(owner);
            error = null;
            return new PhysicalLease(owner);
        }
    }

    /// <summary>Describe an active overlapping operation without exposing another user's identity or paths.</summary>
    internal static JObject PhysicalBlocker(User user, JObject scope)
    {
        string[] roots;
        try { roots = PhysicalRoots(user, scope); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        if (roots is null) return null;
        return PhysicalBlockerForRoots(user?.UserID, roots);
    }

    internal static JObject PhysicalBlockerForRoots(string userId, string[] roots)
    {
        lock (Gate)
        {
            PhysicalOwner owner = ActiveRoots.FirstOrDefault(active => active.Roots.Any(a => roots.Any(b => Overlaps(a, b))));
            if (owner is null) return null;
            if (string.IsNullOrEmpty(userId) || owner.UserId != userId)
                return new JObject { ["kind"] = "other" };
            if (!string.IsNullOrEmpty(owner.TaskId)) return new JObject { ["kind"] = "task", ["taskId"] = owner.TaskId };
            if (!string.IsNullOrEmpty(owner.ThreadId)) return new JObject { ["kind"] = "chat", ["threadId"] = owner.ThreadId };
            return new JObject { ["kind"] = "other" };
        }
    }

    /// <summary>Checks whether two conversations can use overlapping physical roots. An unverifiable scope is treated as overlapping.</summary>
    public static bool ScopesOverlap(User user, JObject first, JObject second)
    {
        try
        {
            string[] a = PhysicalRoots(user, first), b = PhysicalRoots(user, second);
            return a is null || b is null || a.Any(left => b.Any(right => Overlaps(left, right)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    /// <summary>Starts work if the chat still has the workspace the caller displayed. Trusted internal callers may omit the expected workspace.</summary>
    public static IDisposable TryBegin(User user, string threadId, string expectedWorkspace, out string error, bool requireCodeExpectation = false, string expectedScope = null)
    {
        IDisposable lease = BeginCore(user, threadId, expectedWorkspace, out error, requireCodeExpectation);
        if (lease is null) return null;
        return CheckScope(lease, user, threadId, expectedScope, requireCodeExpectation, false, out error);
    }

    private static IDisposable BeginCore(User user, string threadId, string expectedWorkspace, out string error, bool requireCodeExpectation)
    {
        error = null;
        if (user is null || !user.MayCreateSessions || string.IsNullOrEmpty(threadId))
        {
            error = "This chat is no longer available.";
            return null;
        }
        lock (Gate)
        {
            UserState state = States.GetValue(user, _ => new UserState());
            if (_changingRoots || state.Changing.Contains(threadId))
            {
                error = ChangeInProgress;
                return null;
            }
            JObject thread = ThreadStorageService.GetThread(user, threadId);
            if (thread is null || !user.MayCreateSessions)
            {
                error = "This chat is no longer available.";
                return null;
            }
            if (requireCodeExpectation && thread.Value<string>("mode") == "code" && expectedWorkspace is null)
            {
                error = "This Code chat needs its workspace confirmed. Refresh or reopen the chat and try again.";
                return null;
            }
            if (expectedWorkspace is not null && Canonical(expectedWorkspace) != Canonical(thread.Value<string>("workspace")))
            {
                error = "This chat's workspace changed. Reopen the chat before continuing.";
                return null;
            }
            state.Active[threadId] = state.Active.GetValueOrDefault(threadId) + 1;
            _active++;
            return new Lease(user, threadId, false);
        }
    }

    /// <summary>Starts a workspace write only while no operation can be using its former workspace.</summary>
    public static IDisposable TryBeginChange(User user, string threadId, string expectedWorkspace, out string error, bool requireCodeExpectation = true, bool allowMissing = false, string expectedScope = null, bool allowStaleScope = false)
    {
        IDisposable lease = BeginChangeCore(user, threadId, expectedWorkspace, out error, requireCodeExpectation, allowMissing);
        if (lease is null) return null;
        return CheckScope(lease, user, threadId, expectedScope, requireCodeExpectation, allowStaleScope || allowMissing, out error);
    }

    /// <summary>Reserve an unbound project chat only for explicit detachment, matching its displayed saved metadata.</summary>
    public static IDisposable TryBeginUnboundProjectDetach(User user, string threadId, string expectedWorkspace, string expectedUnboundSource, out string error)
    {
        if (string.IsNullOrEmpty(expectedWorkspace) || string.IsNullOrEmpty(expectedUnboundSource))
        {
            error = "Reopen the chat and review its saved project before detaching.";
            return null;
        }
        IDisposable lease = BeginChangeCore(user, threadId, expectedWorkspace, out error, requireCodeExpectation: false, allowMissing: false);
        if (lease is null) return null;
        try
        {
            JObject thread = ThreadStorageService.GetThread(user, threadId);
            string candidate = WorkspaceScope.UnboundProjectCandidate(thread);
            if (!string.IsNullOrEmpty(candidate) && candidate == expectedUnboundSource) return lease;
            error = "This chat's saved project changed. Reopen it before detaching.";
            lease.Dispose();
            return null;
        }
        catch { lease.Dispose(); throw; }
    }

    private static IDisposable BeginChangeCore(User user, string threadId, string expectedWorkspace, out string error, bool requireCodeExpectation, bool allowMissing)
    {
        error = null;
        if (user is null || !user.MayCreateSessions || string.IsNullOrEmpty(threadId))
        {
            error = "This chat is no longer available.";
            return null;
        }
        lock (Gate)
        {
            UserState state = States.GetValue(user, _ => new UserState());
            if (_changingRoots || state.Changing.Contains(threadId) || state.Active.ContainsKey(threadId))
            {
                error = "Wait for this chat's current operation to finish before changing its workspace.";
                return null;
            }
            JObject thread = ThreadStorageService.GetThread(user, threadId);
            if ((!allowMissing && thread is null) || !user.MayCreateSessions)
            {
                error = "This chat is no longer available.";
                return null;
            }
            if (requireCodeExpectation && thread?.Value<string>("mode") == "code" && expectedWorkspace is null)
            {
                error = "This Code chat needs its workspace confirmed. Refresh or reopen the chat and try again.";
                return null;
            }
            if (expectedWorkspace is not null && Canonical(expectedWorkspace) != Canonical(thread?.Value<string>("workspace")))
            {
                error = "This chat's workspace changed. Reopen the chat before continuing.";
                return null;
            }
            state.Changing.Add(threadId);
            _writes++;
            return new Lease(user, threadId, true);
        }
    }

    private static IDisposable CheckScope(IDisposable lease, User user, string threadId, string expectedScope, bool required, bool allowStale, out string error)
    {
        error = null;
        if (lease is null) { error = "This chat or workspace is unavailable or busy."; return null; }
        try
        {
            JObject thread = ThreadStorageService.GetThread(user, threadId);
            if (thread?.Value<string>("mode") != "code")
            {
                // Ordinary Chat requests remain unchanged. A caller naming a confirmed Code scope must not use a later binding.
                string savedChatScope = thread?.Value<string>("scopeToken");
                if (allowStale && required && !string.IsNullOrEmpty(savedChatScope) && savedChatScope != expectedScope
                    || !string.IsNullOrEmpty(expectedScope) && (savedChatScope != expectedScope || !allowStale && !WorkspaceScope.IsChatCodeScopeCurrent(user, thread)))
                {
                    error = "This chat's workspace changed. Reopen and review the chat.";
                    lease.Dispose();
                    return null;
                }
                return lease;
            }
            string saved = thread.Value<string>("scopeToken");
            if (saved is null && !allowStale)
            {
                error = "Confirm this older Code chat's current workspace before continuing.";
                lease.Dispose();
                return null;
            }
            string live = allowStale ? null : WorkspaceScope.Compute(user, thread);
            if (required && (string.IsNullOrEmpty(expectedScope) || saved != expectedScope))
                error = "This chat's project or workspace changed. Reopen the chat before continuing.";
            else if (!allowStale && (live is null || saved != live))
                error = "This chat's project or workspace changed. Refresh its binding before continuing.";
            if (error is null) return lease;
            lease.Dispose();
            return null;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed class RootLease : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (Gate) { if (!_released) { _released = true; _changingRoots = false; } }
        }
    }

    private sealed class RootReadLease : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (Gate)
            {
                if (!_released) { _released = true; _active--; }
            }
        }
    }

    /// <summary>Reserves the shared root and project registry for trusted operations without a thread, such as binding a schedule.</summary>
    public static IDisposable TryBeginRootRead()
    {
        lock (Gate)
        {
            if (_changingRoots) return null;
            _active++;
            return new RootReadLease();
        }
    }

    /// <summary>Prevents shared workspace root reconfiguration while a chat operation is active.</summary>
    public static IDisposable TryBeginRootChange()
    {
        lock (Gate)
        {
            if (_changingRoots || _active > 0 || _writes > 0) return null;
            _changingRoots = true;
            return new RootLease();
        }
    }
}
