using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Coordinates workspace changes with work already using the same chat's workspace.</summary>
public static class WorkspaceOperationCoordinator
{
    /// <summary>The operation can be retried after an in-progress workspace change completes.</summary>
    public const string ChangeInProgress = "A workspace change is in progress. Try again.";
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
            }
        }
    }

    /// <summary>Excludes simultaneous generations and manual tools in one chat. The caller must hold a workspace lease for its lifetime.
    /// Separate manual calls can coexist, preserving the existing concurrent tool API.</summary>
    public static IDisposable TryBeginExecution(User user, string threadId, bool direct = false)
    {
        lock (Gate)
        {
            UserState state = States.GetValue(user, _ => new UserState());
            if (state.Running.Contains(threadId) || (!direct && state.Direct.ContainsKey(threadId))) return null;
            if (direct) state.Direct[threadId] = state.Direct.GetValueOrDefault(threadId) + 1;
            else state.Running.Add(threadId);
            return new ExecutionLease(user, threadId, direct);
        }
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
