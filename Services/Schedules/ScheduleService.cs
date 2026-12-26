using System.Collections.Concurrent;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>What happened when a schedule was asked to run: it started a run (with the chat of that run and the status it is in), or it did not, and why.</summary>
public sealed record ScheduleRunResult(bool Started, string ThreadId, string Status, string Reason);

/// <summary>Runs schedules on time. A background loop (started from <c>OnInit</c>, like the file sweeper) looks every few seconds at the users that have schedules and starts
/// a run for each one that is due. A run is a <b>session</b> (see <see cref="SessionManager"/>) under a chat of the schedule's own, so everything a session has comes with it:
/// the per-user limit and queue, approvals that wait for the user, a report, the status dots in the chat list, and a Stop button. The schedule's chat lists its runs; only the
/// last few are kept.
/// <list type="bullet">
/// <item><b>Moving on first.</b> The next time is saved before the run starts, so a run that takes the server down is not started again; and after downtime a schedule runs
/// once for the time it missed (if within <see cref="ScheduleLimits.CatchUpWindow"/>), never once for each.</item>
/// <item><b>No overlap.</b> A time that comes while the previous run is still working is skipped, and the schedule says so.</item>
/// <item><b>Unattended.</b> A run can use only the tools saved on the schedule, never the schedule tools, with the approval mode saved on it; a call that needs the user waits
/// (without holding one of the user's places) and is refused after the usual wait.</item>
/// </list></summary>
public static class ScheduleService
{
    /// <summary>Set once the loop has been started.</summary>
    private static int _started;

    /// <summary>Set while a pass is running, so a slow one is not overlapped by the next.</summary>
    private static int _ticking;

    /// <summary>One start per user and schedule, including simultaneous manual, timer and event requests.</summary>
    private static readonly ConcurrentDictionary<(string, string), byte> Starting = new();

    /// <summary>Exclude starts while changing a task's chat association. A queued or running occurrence must finish first.</summary>
    internal static T WithoutOccurrence<T>(User user, string id, Func<T> action, T busy)
    {
        if (!Starting.TryAdd((user.UserID, id), 0)) return busy;
        try
        {
            JObject current = ScheduleStore.Get(user, id);
            string last = current?[ScheduleFields.LastThreadId]?.ToString();
            if (TaskRuntime.IsLive(user, id) || !string.IsNullOrEmpty(last)
                && (BackgroundTurnService.IsLive(user.UserID, last) || GenerationCancellationRegistry.IsActive(last))) return busy;
            return action();
        }
        finally { Starting.TryRemove((user.UserID, id), out _); }
    }

    /// <summary>Exclude task starts throughout an asynchronous scope change.</summary>
    internal static async Task<T> WithoutOccurrenceAsync<T>(User user, string id, Func<Task<T>> action, T busy)
    {
        if (!Starting.TryAdd((user.UserID, id), 0)) return busy;
        try
        {
            JObject current = ScheduleStore.Get(user, id);
            string last = current?[ScheduleFields.LastThreadId]?.ToString();
            if (TaskRuntime.IsLive(user, id) || !string.IsNullOrEmpty(last)
                && (BackgroundTurnService.IsLive(user.UserID, last) || GenerationCancellationRegistry.IsActive(last))) return busy;
            return await action();
        }
        finally { Starting.TryRemove((user.UserID, id), out _); }
    }

    /// <summary>Whether the loop has been started.</summary>
    public static bool IsRunning => Volatile.Read(ref _started) != 0;

    /// <summary>Starts the loop once. Safe to call from the extension's <c>OnInit</c>.</summary>
    public static void Start()
    {
        if (Program.NoPersist || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }
        Utilities.RunCheckedTask(async () =>
        {
            while (!Program.GlobalProgramCancel.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(ScheduleLimits.TickSeconds), Program.GlobalProgramCancel);
                    await TickAsync(DateTime.UtcNow);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Logs.Error($"[LLMAssistant] The scheduler's pass failed: {ex.Message}");
                }
            }
        }, "LLMAssistant.Scheduler");
    }

    /// <summary>One pass over the users that have schedules. A failure for one user does not stop the others, and a pass that finds the last one still running does nothing.</summary>
    public static async Task TickAsync(DateTime nowUtc)
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0)
        {
            return;
        }
        try
        {
            foreach (string userId in ScheduleStore.UserIds())
            {
                try
                {
                    // makeNew is false: a user that was deleted must not be created again by looking for it.
                    User user = Program.Sessions.GetUser(userId, makeNew: false);
                    if (user is null)
                    {
                        ScheduleStore.Forget(userId);
                        continue;
                    }
                    await TickUserAsync(user, nowUtc);
                }
                catch (Exception ex)
                {
                    Logs.Error($"[LLMAssistant] The scheduler failed for user {userId}: {ex.Message}");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>Starts a run for each of a user's schedules that is due at <paramref name="nowUtc"/>. Returns how many it started.</summary>
    public static async Task<int> TickUserAsync(User user, DateTime nowUtc)
    {
        int started = 0;
        JArray list = ScheduleStore.List(user);
        TaskEvents.Subscribe(user, list);
        TaskRuntime.Reconcile(user, list);
        if (ScheduleStore.Options(user).Value<bool>("paused") || !user.HasPermission(LLMAssistantAPI.PermSchedules))
        {
            return 0;
        }
        foreach (JObject schedule in list.OfType<JObject>())
        {
            ScheduleDecision decision = ScheduleRules.Decide(schedule, nowUtc);
            if (decision == ScheduleDecision.NotDue)
            {
                continue;
            }
            string id = schedule[ScheduleFields.Id].ToString();
            if ((await StartOccurrence(user, id, nowUtc, new JObject { ["kind"] = "time" })).Started)
            {
                started++;
            }
        }
        await TaskEvents.DispatchAsync(user, list, nowUtc);
        return started;
    }

    /// <summary>Starts a run of a schedule now, whatever the time (the Run now button). It does not change when the schedule runs next.</summary>
    public static Task<ScheduleRunResult> RunNowAsync(User user, string scheduleId, JObject expected = null) =>
        StartOccurrence(user, scheduleId, DateTime.UtcNow, new JObject { ["kind"] = "manual" }, expected);

    internal static async Task<ScheduleRunResult> StartOccurrence(User user, string scheduleId, DateTime nowUtc, JObject signal, JObject expected = null)
    {
        if (Program.NoPersist)
        {
            return new(false, null, null, ScheduleStore.NoPersistError);
        }
        if (!user.MayCreateSessions || Program.Sessions.GetUser(user.UserID, makeNew: false) != user)
        {
            return new(false, null, null, "The task owner is no longer available.");
        }
        if (!Starting.TryAdd((user.UserID, scheduleId), 0))
        {
            return new(false, null, null, "The previous run is still working.");
        }
        try
        {
            if (ScheduleStore.Options(user).Value<bool>("paused"))
            {
                return new(false, null, null, "All tasks are paused.");
            }
            // A user selected isolation. No manual, timer or event path may run the saved
            // draft in its original shared folder while its worktree is still pending.
            JObject currentTask = ScheduleStore.Get(user, scheduleId);
            if (currentTask?[ScheduleWorkspaceScope.PendingWorktree] is { Type: not JTokenType.Null })
            {
                return new(false, null, null, ScheduleWorkspaceScope.PendingWorktreeError);
            }
            if (currentTask?[ScheduleWorkspaceScope.ReviewRequired] is { Type: not JTokenType.Null })
            {
                return new(false, null, null, ScheduleWorkspaceScope.ReviewRequiredError);
            }
            string kind = signal.Value<string>("kind");
            bool claimed = false;
            ScheduleDecision decision = ScheduleDecision.Run;
            JObject schedule = ScheduleStore.Mutate(user, scheduleId, s =>
            {
                if (expected is not null && !JToken.DeepEquals(s, expected) || kind != "manual" && !s.Value<bool>("enabled"))
                {
                    return false;
                }
                if (kind == "time")
                {
                    decision = ScheduleRules.Decide(s, nowUtc);
                    if (decision == ScheduleDecision.NotDue)
                    {
                        return false;
                    }
                    ScheduleRules.Advance(s, nowUtc);
                }
                else if (kind == "deferred")
                {
                    if (!JToken.DeepEquals(s["deferUntil"], signal["due"]) || s["deferUntil"] is null)
                    {
                        return false;
                    }
                    s.Remove("deferUntil");
                    s.Remove("deferPath");
                }
                else if (kind == "idle")
                {
                    string key = signal.Value<string>("key");
                    if (s["task"]?["threadId"]?.ToString() != signal.Value<string>("sourceId")
                        || !TaskEvents.Triggers(s).Any(t => t.Value<string>("kind") == "idle" && t["minutes"]?.ToString() == key))
                    {
                        return false;
                    }
                    s["idleLeaves"] ??= new JObject();
                    if (s["idleLeaves"][key]?.ToString() == signal.Value<string>("leaf"))
                    {
                        return false;
                    }
                    s["idleLeaves"][key] = signal["leaf"];
                }
                else if (kind == "workspace" && s["task"]?["workspace"]?.ToString() != signal.Value<string>("sourceId")
                    || kind != "manual" && !TaskEvents.Matches(s, signal))
                {
                    return false;
                }
                claimed = true;
                return kind is "time" or "idle" or "deferred";
            });
            if (!claimed)
            {
                return new(false, null, null, "No matching enabled task.");
            }
            if (decision == ScheduleDecision.Missed)
            {
                return Skipped(user, scheduleId, "It was due while the server was down or busy, longer ago than a missed run is made up.", nowUtc);
            }
            return await RunAsync(user, scheduleId, nowUtc, schedule, signal);
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Task {scheduleId} could not start: {ex.Message}");
            return Skipped(user, scheduleId, ex.Message, nowUtc);
        }
        finally
        {
            Starting.TryRemove((user.UserID, scheduleId), out _);
        }
    }

    /// <summary>Starts a run: makes the schedule's chat if it has none, makes room among its runs, and starts a session there with the schedule's prompt. Says why when it does not.</summary>
    private static async Task<ScheduleRunResult> RunAsync(User user, string scheduleId, DateTime nowUtc, JObject schedule, JObject signal)
    {
        if (schedule is null)
        {
            return new ScheduleRunResult(false, null, null, "There is no such schedule.");
        }
        // Before anything can skip the run: the chat that made the schedule may be deleted before one starts.
        MarkIfCreatorHasDocuments(user, schedule);
        if (!user.HasPermission(LLMAssistantAPI.PermSchedules))
        {
            return Skipped(user, scheduleId, "The user no longer has permission to run schedules.", nowUtc);
        }
        using IDisposable scopeLease = !string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, schedule))
            ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if (!string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(user, schedule)))
        {
            if (scopeLease is null) return Skipped(user, scheduleId, "Workspace settings are changing. Try again.", nowUtc);
            if (ScheduleWorkspaceScope.Error(user, schedule) is string scopeError) return Skipped(user, scheduleId, scopeError, nowUtc);
        }
        IDisposable sourceLease = null;
        if (schedule["task"]?.Value<string>("mode") == "linked")
        {
            sourceLease = ReserveLinkedSource(user, schedule, out string sourceError);
            if (sourceLease is null) return Skipped(user, scheduleId, sourceError ?? "The linked conversation is unavailable.", nowUtc);
        }
        return await RunClaimed(user, scheduleId, nowUtc, schedule, signal, sourceLease);
    }

    /// <summary>Reserve the source before reading its history, then reject a claim invalidated while the lease was acquired.</summary>
    internal static IDisposable ReserveLinkedSource(User user, JObject schedule, out string error)
    {
        string sourceId = schedule["task"]?.Value<string>("threadId");
        IDisposable lease = WorkspaceOperationCoordinator.TryBegin(user, sourceId, null, out error);
        if (lease is null) return null;
        try
        {
            if (JToken.DeepEquals(ScheduleStore.Get(user, schedule.Value<string>("id")), schedule)) return lease;
            error = "The task changed before it started. Try again.";
            lease.Dispose();
            return null;
        }
        catch { lease.Dispose(); throw; }
    }

    private static async Task<ScheduleRunResult> RunClaimed(User user, string scheduleId, DateTime nowUtc, JObject schedule, JObject signal, IDisposable sourceLease)
    {
        TaskRuntime invocation = null;
        try
        {
            // What the server forgot at a restart is marked first, so a run that died with it does not look like one that is still working.
            string userId = user.UserID;
            SessionManager.Reconcile(user, id => BackgroundTurnService.IsLive(userId, id) || GenerationCancellationRegistry.IsActive(id));
            string last = schedule[ScheduleFields.LastThreadId]?.ToString();
            if (TaskRuntime.IsLive(user, scheduleId) || !string.IsNullOrEmpty(last) && (BackgroundTurnService.IsLive(userId, last) || GenerationCancellationRegistry.IsActive(last)))
            {
                return Skipped(user, scheduleId, "The previous run is still working.", nowUtc);
            }
            JObject settings = SettingsService.GetMergedSettings(user);
            if (schedule["task"] is JObject)
            {
                invocation = new TaskRuntime(user, schedule, signal, settings);
                invocation.AdoptSourceLease(sourceLease);
                sourceLease = null;
                if (invocation.Check(nowUtc) is string reason)
                {
                    return Skipped(user, scheduleId, reason, nowUtc);
                }
                if (invocation.CanRunWithoutSession())
                {
                    ScheduleRunResult local = invocation.StartLocal();
                    if (local.Started) invocation = null;
                    return local;
                }
            }
            string model = schedule[ScheduleFields.Model]?.ToString();
            if (string.IsNullOrWhiteSpace(model))
            {
                model = settings["preferredModel"]?.ToString();
            }
            Session session = user.GetGenericSession();
            model = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
            if (invocation?.NeedsModel != false && (string.IsNullOrWhiteSpace(model) || await LLMModelLookup.GetAvailableModelAsync(model, session, Program.GlobalProgramCancel) is null))
            {
                return Skipped(user, scheduleId, string.IsNullOrWhiteSpace(model) ? "No model is set for this schedule." : $"The model '{model}' is not available.", nowUtc);
            }
            SessionLimits limits = SessionLimits.From(settings);
            (JObject host, string hostError) = EnsureHost(user, schedule, settings);
            if (host is null) return Skipped(user, scheduleId, hostError, nowUtc);
            string hostId = host["id"].ToString();
            int keep = Math.Min(ScheduleLimits.KeepRuns, limits.MaxChildrenPerParent);
            JObject run = invocation?.PersistentChild(hostId);
            if (run is null && !MakeRoom(user, hostId, keep))
            {
                return Skipped(user, scheduleId, "Too many of its runs are still working.", nowUtc);
            }
            // The saved list is a ceiling, and the host chat's assistant is another: a run gets what is in both.
            List<string> tools = [.. schedule[ScheduleFields.ToolIds] is JArray saved ? saved.Select(t => t.ToString()) : []];
            tools.RemoveAll(t => ScheduleRules.BarredFromTasks.Contains(t) || ScheduleRules.BarredFromTasks.Contains(ToolRegistryService.GetTool(t, settings, user)?.Value<string>("handlerId")));
            if (invocation is not null)
            {
                invocation.RestrictTools(tools);
            }
            if (run is null)
            {
                (JObject child, string error) = SessionManager.CreateChild(user, host, model, new SessionManager.SpawnRequest(ScheduleRules.RunTitle(schedule[ScheduleFields.Title].ToString(), nowUtc), null, model,
                    schedule[ScheduleFields.ApprovalMode]?.ToString(), tools), limits, settings);
                if (child is null)
                {
                    return Skipped(user, scheduleId, error, nowUtc);
                }
                run = child;
            }
            string runId = run["id"].ToString();
            if (invocation is not null)
            {
                ScheduleRunResult started = invocation.StartSession(session, runId, limits, tools, model);
                if (started.Started) invocation = null;
                return started;
            }
            string status = BackgroundTurnService.Start(session, runId, schedule[ScheduleFields.Prompt].ToString(), limits);
            if (status is null) return Skipped(user, scheduleId, "The session is no longer available or is already working.", nowUtc);
            ScheduleStore.Mutate(user, scheduleId, s =>
            {
                s[ScheduleFields.LastRunAt] = nowUtc.ToString("o");
                s[ScheduleFields.LastThreadId] = runId;
                s[ScheduleFields.RunCount] = (s[ScheduleFields.RunCount]?.Value<int>() ?? 0) + 1;
                s.Remove(ScheduleFields.LastSkipped);
                s.Remove(ScheduleFields.LastSkippedAt);
                return true;
            });
            return new ScheduleRunResult(true, runId, status, null);
        }
        finally
        {
            sourceLease?.Dispose();
            invocation?.ReleaseSourceLease();
        }
    }

    /// <summary>Marks a schedule the assistant made that has no <see cref="ScheduleFields.FromDocuments"/> yet, when the chat that made it has a document within reach now: one saved before the
    /// mark was kept, or whose chat took in a document since. Saved, so it holds after that chat is gone.</summary>
    private static void MarkIfCreatorHasDocuments(User user, JObject schedule)
    {
        string createdBy = schedule[ScheduleFields.CreatedBy]?.ToString();
        if (schedule[ScheduleFields.Source]?.ToString() != ScheduleSources.Assistant || schedule[ScheduleFields.FromDocuments] is not null || string.IsNullOrWhiteSpace(createdBy)
            || ThreadStorageService.GetThread(user, createdBy) is not JObject creator || !Documents.ChatDocuments.ReachedByDocuments(user, creator))
        {
            return;
        }
        schedule[ScheduleFields.FromDocuments] = true;
        ScheduleStore.Mutate(user, schedule[ScheduleFields.Id].ToString(), s =>
        {
            s[ScheduleFields.FromDocuments] = true;
            return true;
        });
    }

    /// <summary>The chat a schedule's runs are listed under, made the first time it is needed (and again if the user deleted it). Its approval mode follows the schedule's, and a new one takes the prompt rewrite switch of
    /// the chat that made the schedule, which its runs then inherit.</summary>
    internal static (JObject Host, string Error) EnsureHost(User user, JObject schedule, JObject settings)
    {
        string scheduleId = schedule[ScheduleFields.Id].ToString();
        JObject host = ThreadStorageService.GetThread(user, schedule[ScheduleFields.HostThreadId]?.ToString());
        string mode = ApprovalPolicy.Normalize(schedule[ScheduleFields.ApprovalMode]?.ToString());
        JObject creator = null;
        if (host is null)
        {
            string createdBy = schedule[ScheduleFields.CreatedBy]?.ToString();
            creator = string.IsNullOrWhiteSpace(createdBy) ? null : ThreadStorageService.GetThread(user, createdBy);
            string assistant = schedule[ScheduleFields.AssistantId]?.ToString();
            if (string.IsNullOrWhiteSpace(assistant))
            {
                assistant = AssistantService.GetActiveAssistantId(settings, user);
            }
            host = ThreadStorageService.CreateInitializedThread(user, assistant, $"Schedule: {schedule[ScheduleFields.Title]}", null, null,
                thread => InitializeHost(user, schedule, settings, mode, creator, thread));
            string hostId = host["id"].ToString();
            ScheduleStore.Mutate(user, scheduleId, s =>
            {
                s[ScheduleFields.HostThreadId] = hostId;
                return true;
            });
            return (host, null);
        }
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(user, host.Value<string>("id"), null, out string leaseError, requireCodeExpectation: false, allowStaleScope: true);
        if (lease is null) return (null, leaseError);
        JObject updated = ThreadStorageService.Mutate(user, host["id"].ToString(), thread =>
        {
            InitializeHost(user, schedule, settings, mode, null, thread);
            return true;
        });
        return updated is null ? (null, "The task's chat is unavailable.") : (updated, null);
    }

    private static void InitializeHost(User user, JObject schedule, JObject settings, string mode, JObject creator, JObject thread)
    {
        thread[ScheduleFields.HostMarker] = schedule[ScheduleFields.Id];
        thread["approvalMode"] = mode;
        ScheduleWorkspaceScope.ApplyToThread(schedule, thread);
        if (schedule["task"] is JObject task)
        {
            thread["assistantId"] = TaskRuntime.AssistantFor(user, schedule, settings);
            thread["mode"] = string.IsNullOrEmpty(task.Value<string>("workspace")) ? ThreadModes.Chat : ThreadModes.Code;
            thread["workspace"] = task["workspace"];
        }
        else if (schedule[ScheduleWorkspaceScope.LegacyWorkspace]?.Type == JTokenType.String)
        {
            // Legacy schedules remain Chat-mode sessions, but their explicitly captured Code scope
            // must name the same project member as the worktree binding.
            thread["workspace"] = schedule[ScheduleWorkspaceScope.LegacyWorkspace].DeepClone();
        }
        PromptRewrite.RewritePolicy.CopyChatSwitch(creator, thread);
        if (schedule[ScheduleFields.FromDocuments] is JValue { Type: JTokenType.Boolean } fromDocuments && fromDocuments.Value<bool>())
            thread[Documents.ChatDocuments.ThreadFlag] = true;
        ThreadStorageService.MarkTitleClaimed(thread);
    }

    /// <summary>Deletes the oldest finished runs so that fewer than <paramref name="keep"/> remain, ready for another. False when that many are still working.</summary>
    internal static bool MakeRoom(User user, string hostId, int keep)
    {
        List<JObject> runs = [.. ThreadStorageService.GetThreadIndex(user).OfType<JObject>()
            .Where(t => t[SessionFields.Parent]?.ToString() == hostId)
            .OrderBy(t => t["createdAt"]?.ToString(), StringComparer.Ordinal)];
        List<JObject> finished = [.. runs.Where(t => !SessionStatuses.IsActive(t[SessionFields.Status]?.ToString()))];
        if (runs.Count - finished.Count >= keep)
        {
            return false;
        }
        int remaining = runs.Count;
        foreach (JObject finishedRun in finished)
        {
            if (remaining < keep) break;
            string id = finishedRun["id"].ToString();
            (SessionLifecycle.Deletion reservation, _) = SessionLifecycle.BeginDeletion(user, id);
            if (reservation is null) continue;
            using (reservation)
            {
                // Do not remove a run that restarted, gained children, or is in use by an interactive operation.
                JObject current = ThreadStorageService.GetThread(user, id);
                if (reservation.Descendants.Count != 0 || BackgroundTurnService.IsLive(user.UserID, id)
                    || (current is not null && SessionStatuses.IsActive(current[SessionFields.Status]?.ToString()))) continue;
                using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(user, id, null, out _,
                    requireCodeExpectation: false, allowMissing: true);
                if (lease is null) continue;
                current = ThreadStorageService.GetThread(user, id);
                if (current is not null && (current[SessionFields.Parent]?.ToString() != hostId
                    || SessionStatuses.IsActive(current[SessionFields.Status]?.ToString()))) continue;
                ToolApprovals.Pending.CancelScope(user.UserID, id);
                ToolApprovals.Grants.Clear(user.UserID, id);
                if (ThreadStorageService.DeleteThread(user, id)) remaining--;
            }
        }
        return remaining < keep;
    }

    /// <summary>Records that a due time did not start a run, and why.</summary>
    private static ScheduleRunResult Skipped(User user, string scheduleId, string reason, DateTime nowUtc)
    {
        RecordSkip(user, scheduleId, reason, nowUtc);
        return new ScheduleRunResult(false, null, null, reason);
    }

    /// <summary>Saves why the schedule did not run, so its list can say so.</summary>
    private static void RecordSkip(User user, string scheduleId, string reason, DateTime nowUtc)
        => ScheduleStore.Mutate(user, scheduleId, s =>
        {
            s[ScheduleFields.LastSkipped] = reason;
            s[ScheduleFields.LastSkippedAt] = nowUtc.ToString("o");
            TaskRuntime.History(s, "skipped", reason);
            return true;
        });
}
