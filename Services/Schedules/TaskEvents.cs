using System.Collections.Concurrent;
using System.IO;
using System.Threading.Channels;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>Small bounded mailboxes. Never run user code, read schedules or wait on a model from a message or image callback.</summary>
internal static class TaskEvents
{
    /// <summary>Only users with event subscriptions need a mailbox. Live events are ephemeral, timers and idle cursors survive a restart.</summary>
    private static readonly ConcurrentDictionary<string, Channel<JObject>> Mailboxes = new();

    /// <summary>In-flight Git checks by user and workspace. One status check services all its watchers.</summary>
    private static readonly ConcurrentDictionary<(string User, string Workspace, string Token, string Project, string Revision), byte> Checking = new();

    internal static IEnumerable<JObject> Triggers(JObject schedule) =>
        (schedule["task"]?["triggers"] as JArray ?? []).OfType<JObject>();

    internal static void Subscribe(User user, JArray list)
    {
        if (list.OfType<JObject>().Any(s => s.Value<bool>("enabled") && s["task"] is JObject)
            && user.HasPermission(LLMAssistantAPI.PermSchedules) && user.HasPermission(LLMAssistantAPI.PermChat)
            && !ScheduleStore.Options(user).Value<bool>("paused"))
        {
            Mailboxes.GetOrAdd(user.UserID, _ => Channel.CreateBounded<JObject>(128));
        }
        else
        {
            Mailboxes.TryRemove(user.UserID, out _);
        }
    }

    internal static string Clip(string text, int max = 2000) => text?.Length > max ? text[..max] : text ?? "";

    public static void AfterBatch(T2IEngine.PostBatchEventParams batch)
    {
        // Only user-facing batches should trigger tasks. Internal generations could trigger themselves.
        if (batch.UserInput?.SourceSession is Session session && session.User is User user && session != user.GenericSession)
        {
            Publish(user, "batch", count: batch.Images?.Length ?? 0);
        }
    }

    internal static void AfterMessage(User user, JObject thread, JObject message)
    {
        if (!Mailboxes.ContainsKey(user.UserID) || SessionManager.IsSession(thread) || thread[ScheduleFields.HostMarker] is not null
            || !Memory.MemoryService.IsWrittenByUser(message) || message.Value<string>("role") is not (Roles.User or Roles.Assistant))
        {
            return;
        }
        bool sent = message.Value<string>("role") == Roles.User;
        if (sent)
        {
            TaskRuntime.Sent(user, thread.Value<string>("id"));
        }
        Publish(user, sent ? "message" : "reply", thread.Value<string>("id"), message["content"]?.ToString(), messageId: message.Value<string>("id"));
    }

    internal static void AfterSession(User user, JObject thread)
    {
        if (Mailboxes.ContainsKey(user.UserID) && thread["taskRunId"] is null)
        {
            Publish(user, "session", thread.Value<string>("id"), status: SessionManager.StatusOf(thread));
        }
    }

    internal static bool Publish(User user, string kind, string source = "", string text = "", string status = "", int count = 0, JArray path = null, string target = null, string messageId = null)
    {
        if (!Mailboxes.TryGetValue(user.UserID, out Channel<JObject> queue) || !user.HasPermission(LLMAssistantAPI.PermSchedules)
            || !user.HasPermission(LLMAssistantAPI.PermChat) || kind is "message" or "reply" or "session" && !user.HasPermission(LLMAssistantAPI.PermThreads))
        {
            return false;
        }
        return queue.Writer.TryWrite(new JObject
        {
            ["kind"] = kind, ["sourceId"] = source, ["text"] = Clip(text), ["status"] = status, ["count"] = count,
            ["at"] = DateTime.UtcNow.ToString("o"), ["path"] = path ?? [], ["target"] = target, ["messageId"] = messageId,
        });
    }

    internal static bool Matches(JObject schedule, JObject signal)
    {
        string id = schedule.Value<string>("id");
        if (!schedule.Value<bool>("enabled") || schedule["task"] is not JObject task || signal.Value<string>("target") is string target && target != id
            || signal["path"] is JArray path && (path.Count >= 8 || path.Any(t => t.ToString() == id))
            || ScheduleTrigger.ReadDate(signal["at"]) < ScheduleTrigger.ReadDate(schedule["armedAt"] ?? schedule["createdAt"]))
        {
            return false;
        }
        string source = signal.Value<string>("sourceId");
        string kind = signal.Value<string>("kind");
        if (kind == "state" && schedule.Value<string>("source") == ScheduleSources.Assistant && id != source)
        {
            return false;
        }
        if (kind == "direct")
        {
            return signal.Value<string>("target") == id;
        }
        if (kind is "message" or "reply" && task.Value<string>("threadId") is { Length: > 0 } chat && chat != source)
        {
            return false;
        }
        return Triggers(schedule).Any(t => t.Value<string>("kind") == "event" && t.Value<string>("event") == kind
            && (string.IsNullOrEmpty(t.Value<string>("sourceId")) || t.Value<string>("sourceId") == source));
    }

    internal static async Task DispatchAsync(User user, JArray list, DateTime now)
    {
        if (Mailboxes.TryGetValue(user.UserID, out Channel<JObject> queue))
        {
            // Take only the original batch so a conversation that is busy can wait until the next tick.
            int take = Math.Min(queue.Reader.Count, 32);
            for (int i = 0; i < take && queue.Reader.TryRead(out JObject signal); i++)
            {
                foreach (JObject schedule in list.OfType<JObject>().Where(s => Matches(s, signal)))
                {
                    if (schedule["task"].Value<string>("mode") == "linked" && signal.Value<string>("messageId") is string messageId)
                    {
                        string chatId = signal.Value<string>("sourceId");
                        JObject chat = ThreadStorageService.GetThread(user, chatId);
                        string role = signal.Value<string>("kind") == "message" ? Roles.User : Roles.Assistant;
                        JObject latest = ThreadStorageService.GetActivePath(chat).LastOrDefault(m => m.Value<string>("role") == role);
                        if (latest?.Value<string>("id") != messageId)
                        {
                            continue;
                        }
                        if ((GenerationCancellationRegistry.IsActive(chatId) || TaskRuntime.IsTyping(user, chatId))
                            && ScheduleTrigger.ReadDate(signal["at"]) > now.AddMinutes(-2))
                        {
                            JObject retry = (JObject)signal.DeepClone();
                            retry["target"] = schedule["id"];
                            queue.Writer.TryWrite(retry);
                            continue;
                        }
                    }
                    await ScheduleService.StartOccurrence(user, schedule.Value<string>("id"), now, signal);
                }
            }
        }
        foreach (JObject s in list.OfType<JObject>().Where(s => s.Value<bool>("enabled") && s["task"] is JObject))
        {
            string id = s.Value<string>("id");
            if (ScheduleTrigger.ReadDate(s["deferUntil"]) is DateTime deferred && deferred <= now)
            {
                await ScheduleService.StartOccurrence(user, id, now, new JObject { ["kind"] = "deferred", ["due"] = s["deferUntil"], ["path"] = s["deferPath"] });
            }
            foreach (JObject trigger in Triggers(s).Where(t => t.Value<string>("kind") == "idle" && user.HasPermission(LLMAssistantAPI.PermThreads)))
            {
                string threadId = s["task"].Value<string>("threadId");
                JObject thread = ThreadStorageService.GetThread(user, threadId);
                JObject last = ThreadStorageService.GetActivePath(thread).LastOrDefault(m => m["kind"] is null);
                if (last is null || GenerationCancellationRegistry.IsActive(threadId) || TaskRuntime.IsTyping(user, threadId)
                    || ScheduleTrigger.ReadDate(last["timestamp"]) is not DateTime stamp || stamp.AddMinutes(trigger.Value<int>("minutes")) > now)
                {
                    continue;
                }
                string key = trigger["minutes"].ToString();
                string leaf = last.Value<string>("id");
                if (s["idleLeaves"]?[key]?.ToString() != leaf)
                {
                    await ScheduleService.StartOccurrence(user, id, now, new JObject { ["kind"] = "idle", ["sourceId"] = threadId, ["leaf"] = leaf, ["key"] = key });
                }
            }
        }
        foreach (IGrouping<(string Workspace, string Token, string Project, string Revision), JObject> group in list.OfType<JObject>().Where(s => s.Value<bool>("enabled")
            && Triggers(s).Any(t => t.Value<string>("kind") == "event" && t.Value<string>("event") == "workspace"))
            .GroupBy(s => (Workspace: ScheduleWorkspaceScope.Workspace(s), Token: s.Value<string>(ScheduleWorkspaceScope.Token),
                Project: s.Value<string>(ScheduleWorkspaceScope.Project), Revision: s[ScheduleWorkspaceScope.Revision]?.ToString())))
        {
            if (!string.IsNullOrEmpty(group.Key.Workspace) && !string.IsNullOrEmpty(group.Key.Token) && user.HasPermission(LLMAssistantAPI.PermCodeMode)
                && Checking.TryAdd((user.UserID, group.Key.Workspace, group.Key.Token, group.Key.Project, group.Key.Revision), 0))
            {
                _ = Utilities.RunCheckedTask(() => WatchAsync(user, group), "LLMAssistant.WorkspaceWatch");
            }
        }
    }

    /// <summary>Poll only selected Git workspaces. Compare status and modified paths' stamps so a second edit to a dirty file is visible too.</summary>
    internal static async Task<(string Stamp, int Count)> SnapshotAsync(Workspace workspace, CancellationToken ct)
    {
        (List<WorkspaceGit.Entry> entries, bool truncated, string error) = await WorkspaceGit.StatusAsync(workspace, ct);
        if (error is not null || truncated)
        {
            throw new InvalidOperationException(error ?? "Too many changes to compare reliably.");
        }
        ProcessResult head = await WorkspaceGit.Run(workspace, ["rev-parse", "--verify", "HEAD"], ct);
        System.Text.StringBuilder stamp = new(head.Stdout);
        foreach (WorkspaceGit.Entry entry in entries)
        {
            stamp.Append('|').Append(entry.Path).Append(':').Append(entry.Status);
            if (PathSandbox.TryResolve(workspace.Root, entry.Path, out string full, out _) && File.Exists(full))
            {
                stamp.Append(File.GetLastWriteTimeUtc(full).Ticks);
            }
        }
        return (Utilities.HashSHA256(System.Text.Encoding.UTF8.GetBytes(stamp.ToString())), entries.Count);
    }

    internal static async Task WatchAsync(User user, IGrouping<(string Workspace, string Token, string Project, string Revision), JObject> group)
    {
        try
        {
            List<JObject> changedSchedules = [];
            int count;
            using (IDisposable scopeLease = WorkspaceOperationCoordinator.TryBeginRootRead())
            {
                if (scopeLease is null || ScheduleWorkspaceScope.Error(user, group.First()) is not null) return;
                Workspace workspace = ScheduleWorkspaceScope.Resolve(user, group.First());
                if (workspace is null) return;
                (string stamp, int snapshotCount) = await SnapshotAsync(workspace, Program.GlobalProgramCancel);
                count = snapshotCount;
                foreach (JObject item in group)
                {
                    string id = item.Value<string>("id");
                    bool changed = false;
                    JObject saved = ScheduleStore.Mutate(user, id, s =>
                    {
                        if (!s.Value<bool>("enabled") || !JToken.DeepEquals(s["armedAt"], item["armedAt"])
                            || ScheduleWorkspaceScope.Workspace(s) != group.Key.Workspace || s.Value<string>(ScheduleWorkspaceScope.Token) != group.Key.Token
                            || s.Value<string>(ScheduleWorkspaceScope.Project) != group.Key.Project || s[ScheduleWorkspaceScope.Revision]?.ToString() != group.Key.Revision
                            || !JToken.DeepEquals(s[ScheduleWorkspaceScope.Worktrees], item[ScheduleWorkspaceScope.Worktrees])
                            || s.Value<string>("workspaceStamp") == stamp) return false;
                        changed = s["workspaceStamp"] is not null;
                        s["workspaceStamp"] = stamp;
                        return true;
                    });
                    if (changed && saved is not null) changedSchedules.Add(saved);
                }
            }
            foreach (JObject observed in changedSchedules)
            {
                await StartWatchedOccurrence(user, observed, group.Key.Workspace, count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Warning($"[LLMAssistant] Workspace task check failed: {ex.Message}");
        }
        finally
        {
            Checking.TryRemove((user.UserID, group.Key.Workspace, group.Key.Token, group.Key.Project, group.Key.Revision), out _);
        }
    }

    /// <summary>Do not deliver an event from one scope to a task edited or rebound after its snapshot.</summary>
    internal static Task<ScheduleRunResult> StartWatchedOccurrence(User user, JObject observed, string workspaceId, int count)
        => ScheduleService.StartOccurrence(user, observed.Value<string>("id"), DateTime.UtcNow, new JObject
        {
            ["kind"] = "workspace", ["sourceId"] = workspaceId, ["count"] = count, ["at"] = DateTime.UtcNow.ToString("o"),
        }, observed);
}
