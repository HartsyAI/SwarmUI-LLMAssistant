using System.Collections.Concurrent;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>One occurrence. The definition is a snapshot. Durable cursors, state, accounting and history are edited only under ScheduleStore's lock.</summary>
public sealed partial class TaskRuntime
{
    private static readonly ConcurrentDictionary<(string, string), TaskRuntime> Live = new();
    private static readonly ConcurrentDictionary<(string, string), DateTime> Typing = new();
    internal static readonly PendingRequestRegistry<bool> Approvals = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly User _user;
    private readonly JObject _schedule, _task, _policy, _signal, _facts;
    private readonly string _id, _assistant, _chatId, _mode;
    private readonly JArray _path;
    private string _threadId, _model, _leaf;
    private int _branch = -1;
    private string _result, _detail;
    private bool _started;
    private int _finished;
    private IDisposable _sourceLease;
    private readonly TaskBudget _budget;

    /// <summary>Own the linked source conversation until all runtime actions have finished.</summary>
    internal void AdoptSourceLease(IDisposable lease) => _sourceLease = lease;

    internal void ReleaseSourceLease() => Interlocked.Exchange(ref _sourceLease, null)?.Dispose();

    internal TaskRuntime(User user, JObject schedule, JObject signal, JObject settings)
    {
        _user = user;
        _schedule = schedule;
        _id = schedule.Value<string>("id");
        _task = (JObject)schedule["task"];
        _policy = _task["policy"] as JObject ?? [];
        _signal = signal;
        _assistant = AssistantFor(user, schedule, settings);
        _chatId = _task.Value<string>("threadId");
        _mode = _task.Value<string>("mode");
        _path = signal["path"]?.DeepClone() as JArray ?? [];
        _path.Add(_id);
        _facts = Facts(user, schedule, signal, _assistant);
        _budget = new TaskBudget(user, _id, _policy);
    }

    internal static string AssistantFor(User user, JObject schedule, JObject settings)
        => schedule.Value<string>("assistantId") is { Length: > 0 } id ? id : AssistantService.GetActiveAssistantId(settings, user);

    internal static bool IsLive(User user, string id) => Live.ContainsKey((user.UserID, id));

    /// <summary>Also observed by the background queue before the turn has a generation token.</summary>
    internal CancellationToken StopToken => _stop.Token;

    internal static void Cancel(User user, string id)
    {
        TryCancel(user, id);
    }

    /// <summary>Request cancellation of this user's current occurrence, including a queued session.</summary>
    internal static bool TryCancel(User user, string id)
    {
        if (Live.TryGetValue((user.UserID, id), out TaskRuntime run))
        {
            _ = run._stop.CancelAsync();
            return true;
        }
        return false;
    }

    internal static void NoteTyping(User user, string threadId) => Typing[(user.UserID, threadId)] = DateTime.UtcNow.AddSeconds(15);

    internal static void Sent(User user, string threadId) => Typing.TryRemove((user.UserID, threadId), out _);

    internal static bool IsTyping(User user, string threadId) => Typing.TryGetValue((user.UserID, threadId), out DateTime until) && until > DateTime.UtcNow;

    internal static void Reconcile(User user, JArray list)
    {
        foreach (JObject item in list.OfType<JObject>())
        {
            string id = item.Value<string>("id");
            if ((item["runningSince"] is not null || item["workspaceWait"] is not null) && !IsLive(user, id))
            {
                ScheduleStore.Mutate(user, id, s =>
                {
                    if (IsLive(user, id) || s["runningSince"] is null && s["workspaceWait"] is null)
                    {
                        return false;
                    }
                    if (s["runningSince"] is not null) History(s, "interrupted", "Server stopped during the previous run.");
                    s.Remove("runningSince");
                    s.Remove("workspaceWait");
                    s.Remove("workspaceWaitSince");
                    s.Remove("workspaceBlocker");
                    s.Remove("pendingAction");
                    if (s["notice"]?["status"]?.ToString() == "approval")
                    {
                        s.Remove("notice");
                    }
                    return true;
                });
            }
        }
        foreach (KeyValuePair<(string, string), DateTime> entry in Typing.Where(e => e.Value <= DateTime.UtcNow))
        {
            Typing.TryRemove(entry);
        }
    }

    /// <summary>Only named shared fields enter a task's context. Never attach an entire chat or assistant store to an unrelated timer.</summary>
    internal static JObject Referenced(JObject task, string scope, Func<JObject> read)
    {
        JObject values = [];
        JObject all = null;
        foreach (JObject branch in (task["branches"] as JArray ?? []).OfType<JObject>())
        {
            if (branch["when"] is not JObject when)
            {
                continue;
            }
            foreach (JObject condition in when.DescendantsAndSelf().OfType<JObject>())
            {
                string field = condition.Value<string>("field");
                if (field is null || !field.StartsWith(scope + ".", StringComparison.Ordinal))
                {
                    continue;
                }
                string key = field[(scope.Length + 1)..];
                all ??= read();
                if (all[key] is JToken value)
                {
                    values[key] = value;
                }
            }
        }
        return values;
    }

    private static JObject Facts(User user, JObject schedule, JObject signal, string assistant)
    {
        ScheduleTrigger.TryZone(schedule.Value<string>("timezone"), out NodaTime.DateTimeZone zone, out _);
        string chatId = schedule["task"]?.Value<string>("threadId");
        return new JObject
        {
            ["event"] = signal,
            ["state"] = schedule["state"] ?? new JObject(),
            ["chat"] = string.IsNullOrEmpty(chatId) ? new JObject() : Referenced((JObject)schedule["task"], "chat", () => ScheduleStore.ReadObject(user, ScheduleStore.StateKey("chat", chatId))),
            ["assistant"] = string.IsNullOrEmpty(assistant) ? new JObject() : Referenced((JObject)schedule["task"], "assistant", () => ScheduleStore.ReadObject(user, ScheduleStore.StateKey("assistant", assistant))),
            ["time"] = new JObject { ["hour"] = NodaTime.SystemClock.Instance.GetCurrentInstant().InZone(zone ?? NodaTime.DateTimeZone.Utc).Hour },
            ["run"] = new JObject { ["count"] = schedule.Value<int>("runCount"), ["failures"] = schedule.Value<int>("failures"), ["status"] = schedule["lastResult"] },
            ["ai"] = new JObject(),
        };
    }

    /// <summary>Check bounds and permission-sensitive bindings before making a child chat.</summary>
    internal string Check(DateTime now)
    {
        if (!_user.HasPermission(LLMAssistantAPI.PermChat) || _signal.Value<string>("kind") is "message" or "reply" or "session"
            && !_user.HasPermission(LLMAssistantAPI.PermThreads))
        {
            return "Chat permission is required.";
        }
        if (ScheduleTrigger.ReadDate(_policy["expiresAt"]) <= now || _schedule.Value<int>("runCount") >= (_policy.Value<int?>("maxRuns") ?? int.MaxValue))
        {
            Disable(true);
            return "Task expired or reached its run limit.";
        }
        if (_schedule.Value<string>("runDay") == Day(now) && _schedule.Value<int>("dailyRuns") >= (_policy.Value<int?>("maxRunsPerDay") ?? 1440))
        {
            return "The daily task run limit has been reached.";
        }
        if (ScheduleTrigger.ReadDate(_schedule["lastRunAt"])?.AddMinutes(_policy.Value<int>("cooldownMinutes")) > now)
        {
            return "The task is cooling down.";
        }
        if (_task.Value<string>("workspace") is { Length: > 0 } workspace &&
            (!_user.HasPermission(LLMAssistantAPI.PermCodeMode) || WorkspaceService.Resolve(_user, workspace) is null))
        {
            return "The task's workspace is no longer available.";
        }
        if (!string.IsNullOrEmpty(_chatId))
        {
            JObject chat = ThreadStorageService.GetThread(_user, _chatId);
            if (!_user.HasPermission(LLMAssistantAPI.PermThreads) || chat is null || SessionManager.IsSession(chat) || chat[ScheduleFields.HostMarker] is not null)
            {
                return "The selected conversation is unavailable.";
            }
            if (_mode == "linked")
            {
                if (_signal.Value<string>("kind") == "idle" && ThreadStorageService.GetActivePath(chat).LastOrDefault(m => m["kind"] is null)?.Value<string>("id") != _signal.Value<string>("leaf"))
                {
                    return "The conversation is no longer idle.";
                }
                if (GenerationCancellationRegistry.IsActive(_chatId) || IsTyping(_user, _chatId))
                {
                    return "The conversation is busy.";
                }
                _leaf = chat.Value<string>("activeLeafId") ?? "";
            }
        }
        return null;
    }

    private IEnumerable<JObject> Branches => (_task["branches"] as JArray ?? []).OfType<JObject>();

    private IEnumerable<JObject> Conditions => Branches.Select(b => b["when"]).OfType<JObject>().SelectMany(w => w.DescendantsAndSelf().OfType<JObject>());

    private bool NeedsWorkspace => Conditions.Any(o => o["field"]?.ToString() == "workspace.changed");

    internal bool NeedsModel => !Branches.Any() || Conditions.Any(o => o["ai"] is not null)
        || Branches.Any(b => b["actions"].Any(a => a["kind"]?.ToString() == "run"));

    internal bool CanRunWithoutSession()
    {
        if (!Branches.Any())
        {
            return false;
        }
        if (NeedsWorkspace)
        {
            return !NeedsModel && !Branches.Any(b => b["actions"].Any(a => a["kind"]?.ToString() == "tool"));
        }
        (_, JArray actions, _) = TaskRules.Select(_task, _facts, out string ai);
        return ai is null && !actions.OfType<JObject>().Any(a => a.Value<string>("kind") is "run" or "tool");
    }

    internal JObject PersistentChild(string hostId)
    {
        if (_mode != "persistent" || _schedule.Value<string>("persistentId") is not { Length: > 0 } id)
        {
            return null;
        }
        JObject child = SessionManager.OwnedChild(_user, hostId, id);
        return child?.Value<string>("taskRunId") == _id && child.Value<string>("assistantId") == _assistant
            && (child.Value<string>("workspace") ?? "") == (_task.Value<string>("workspace") ?? "")
            && CodeModeService.IsCodeThread(child) == !string.IsNullOrEmpty(_task.Value<string>("workspace"))
            && SessionManager.StatusOf(child) != SessionStatuses.Archived ? child : null;
    }

    internal void RestrictTools(List<string> tools)
    {
        if (_policy["maxTokens"] is not null || _policy["maxCostPerDay"] is not null)
        {
            tools.RemoveAll(t => TaskBudget.NestedModel(ToolRegistryService.GetTool(t, user: _user)?.Value<string>("handlerId")));
        }
        if (_mode == "linked" || _schedule.Value<string>("source") == ScheduleSources.Assistant && !_schedule.Value<bool>("managedByUser"))
        {
            JObject chat = ThreadStorageService.GetThread(_user, _chatId);
            HashSet<string> allowed = SessionManager.EffectiveToolIds(_user, chat);
            tools.RemoveAll(t => !allowed.Contains(t));
            _schedule["approvalMode"] = ApprovalPolicy.Stricter(_schedule.Value<string>("approvalMode"), chat?["approvalMode"]?.ToString() ?? ApprovalModes.Ask);
        }
    }

    internal ScheduleRunResult StartSession(Session session, string threadId, SessionLimits limits, List<string> tools, string model)
    {
        using IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(_user, threadId, null, out string leaseError, requireCodeExpectation: false, allowStaleScope: true);
        if (lease is null) return new(false, null, null, leaseError);
        _threadId = threadId;
        _model = model;
        ThreadStorageService.Mutate(_user, threadId, thread =>
        {
            thread["workspace"] = _task["workspace"];
            thread["mode"] = string.IsNullOrEmpty(_task.Value<string>("workspace")) ? ThreadModes.Chat : ThreadModes.Code;
            ScheduleWorkspaceScope.ApplyToThread(_schedule, thread);
            HashSet<string> current = SessionManager.EffectiveToolIds(_user, thread);
            thread[SessionFields.ToolIds] = new JArray(tools.Where(current.Contains));
            thread[SessionFields.Model] = model;
            thread["taskRunId"] = _id;
            thread["taskBudgeted"] = _policy["maxTokens"] is not null || _policy["maxCostPerDay"] is not null;
            thread["approvalMode"] = _schedule["approvalMode"];
            thread["taskInCharacter"] = _task.Value<bool>("inCharacter");
            if (_schedule.Value<bool>("fromDocuments") || _mode == "linked" && Documents.ChatDocuments.ReachedByDocuments(_user, ThreadStorageService.GetThread(_user, _chatId)))
            {
                thread[Documents.ChatDocuments.ThreadFlag] = true;
            }
            return true;
        });
        Begin();
        string status;
        try
        {
            status = BackgroundTurnService.Start(session, threadId, "", limits, this);
        }
        catch (Exception ex)
        {
            Finish("failed", ex.Message);
            throw;
        }
        if (status is null)
        {
            Finish("failed", "The session is busy.");
            return new(false, null, null, "The session is busy.");
        }
        return new(true, threadId, status, null);
    }

    internal ScheduleRunResult StartLocal()
    {
        IDisposable scopeLease = !string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(_user, _schedule))
            ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if (!string.IsNullOrEmpty(ScheduleWorkspaceScope.ForTask(_user, _schedule)) && scopeLease is null)
            return new(false, null, null, "Workspace settings are changing. Try again.");
        try { Begin(); }
        catch { scopeLease?.Dispose(); throw; }
        Utilities.RunCheckedTask(async () =>
        {
            IDisposable physicalLease = null;
            try
            {
                if (scopeLease is not null)
                {
                    JObject scope = ScheduleWorkspaceScope.Descriptor(_user, _schedule);
                    ScheduleWorkspaceScope.ApplyToThread(_schedule, scope);
                    using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, Program.GlobalProgramCancel);
                    JObject lastBlocker = null;
                    bool markedWorkspaceWait = false;
                    while (physicalLease is null)
                    {
                        wait.Token.ThrowIfCancellationRequested();
                        physicalLease = WorkspaceOperationCoordinator.TryBeginPhysicalScope(_user, scope, out string error, taskId: _id);
                        if (physicalLease is not null) break;
                        if (error != WorkspaceOperationCoordinator.PhysicalScopeBusy) throw new InvalidOperationException(error);
                        JObject blocker = WorkspaceOperationCoordinator.PhysicalBlocker(_user, scope) ?? new JObject { ["kind"] = "other" };
                        if (!markedWorkspaceWait || !JToken.DeepEquals(lastBlocker, blocker))
                        {
                            ScheduleStore.Mutate(_user, _id, s =>
                            {
                                s["workspaceWait"] = true;
                                s["workspaceWaitSince"] ??= DateTime.UtcNow.ToString("o");
                                s["workspaceBlocker"] = blocker.DeepClone();
                                return true;
                            });
                            markedWorkspaceWait = true;
                            lastBlocker = blocker;
                        }
                        await Task.Delay(500, wait.Token);
                    }
                    if (markedWorkspaceWait) ScheduleStore.Mutate(_user, _id, s => { s.Remove("workspaceWait"); s.Remove("workspaceWaitSince"); s.Remove("workspaceBlocker"); return true; });
                    if (ScheduleWorkspaceScope.Error(_user, _schedule) is string scopeError)
                    {
                        throw new InvalidOperationException(scopeError);
                    }
                }
                await ExecuteAsync(null, null, Program.GlobalProgramCancel);
                Finish("done", null);
            }
            catch (OperationCanceledException)
            {
                Finish("cancelled", "Task stopped.");
            }
            catch (Exception ex)
            {
                Finish("failed", ex.Message);
            }
            finally { physicalLease?.Dispose(); scopeLease?.Dispose(); }
        }, "LLMAssistant.TaskActions");
        return new(true, null, "running", null);
    }

    private static string Day(DateTime now) => now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private void Begin()
    {
        DateTime now = DateTime.UtcNow;
        ScheduleStore.Mutate(_user, _id, s =>
        {
            if (!JToken.DeepEquals(s["armedAt"], _schedule["armedAt"]) || !Live.TryAdd((_user.UserID, _id), this))
            {
                return false;
            }
            _started = true;
            s["dailyRuns"] = (s.Value<string>("runDay") == Day(now) ? s.Value<int>("dailyRuns") : 0) + 1;
            s["runDay"] = Day(now);
            s["runCount"] = s.Value<int>("runCount") + 1;
            s["runningSince"] = now.ToString("o");
            s["lastRunAt"] = now.ToString("o");
            s["lastThreadId"] = _threadId;
            if (_mode == "persistent" && _threadId is not null)
            {
                s["persistentId"] = _threadId;
            }
            s.Remove("lastSkipped");
            s.Remove("lastSkippedAt");
            History(s, "running", _signal.Value<string>("kind"), _threadId);
            return true;
        });
        if (!_started)
        {
            throw new InvalidOperationException("The task changed or is already running.");
        }
    }

    /// <summary>Bounded run ledger, independent of child chat pruning.</summary>
    internal static void History(JObject s, string status, string reason, string threadId = null, int branch = -1)
    {
        JArray history = s["history"] as JArray ?? [];
        JObject row = new()
        {
            ["status"] = status, ["at"] = DateTime.UtcNow.ToString("o"), ["reason"] = TaskEvents.Clip(reason, 1024), ["branch"] = branch, ["threadId"] = threadId,
        };
        history.Insert(0, row);
        while (history.Count > 50)
        {
            history.RemoveAt(history.Count - 1);
        }
        s["history"] = history;
        if (status is "notification" or "approval" or "linked")
        {
            s["notice"] = row;
        }
    }

    private void Disable(bool completed)
    {
        ScheduleStore.Mutate(_user, _id, s =>
        {
            if (_stop.IsCancellationRequested || !JToken.DeepEquals(_schedule["armedAt"], s["armedAt"]))
            {
                return false;
            }
            s["enabled"] = false;
            s.Remove("nextRunAt");
            s.Remove("deferUntil");
            if (completed)
            {
                s["completedAt"] = DateTime.UtcNow.ToString("o");
            }
            return true;
        });
    }

    internal void Finish(string status, string reason)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }
        try
        {
            status = status == "done" ? _result ?? status : status;
            ScheduleStore.Mutate(_user, _id, s =>
            {
                s.Remove("runningSince");
                s.Remove("pendingAction");
                s.Remove("workspaceWait");
                s.Remove("workspaceWaitSince");
                s.Remove("workspaceBlocker");
                if (s["notice"]?["status"]?.ToString() == "approval")
                {
                    s.Remove("notice");
                }
                if (!JToken.DeepEquals(_schedule["armedAt"], s["armedAt"]))
                {
                    status = "cancelled";
                    History(s, status, "Task edited or paused.", _threadId, _branch);
                    return true;
                }
                s["lastResult"] = status;
                int failures = status == "failed" ? s.Value<int>("failures") + 1 : 0;
                s["failures"] = failures;
                if (failures >= (_policy.Value<int?>("maxFailures") ?? 5) || s.Value<int>("runCount") >= (_policy.Value<int?>("maxRuns") ?? int.MaxValue))
                {
                    s["enabled"] = false;
                    s.Remove("nextRunAt");
                    reason = (reason ?? "") + (failures > 0 ? " Paused after failures." : " Run limit reached.");
                }
                History(s, status, reason ?? _detail ?? _signal.Value<string>("kind"), _threadId, _branch);
                return true;
            });
            if (status is "done" or "completed" or "failed")
            {
                TaskEvents.Publish(_user, "task", _id, status: status, path: _path);
            }
        }
        finally
        {
            Live.TryRemove(new KeyValuePair<(string, string), TaskRuntime>((_user.UserID, _id), this));
            ReleaseSourceLease();
        }
    }
}
