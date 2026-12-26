using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;
using System.Text;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>A schedule store cannot be read safely; do not replace it with an empty list.</summary>
public sealed class ScheduleStoreException(string message, Exception inner) : Exception(message, inner) { }

/// <summary>Where schedules are kept: one JSON list per user in the user's own generic data (the way chats are), and a short list of which users have any, in the shared user's
/// data, so the scheduler can find them after a restart without anyone logging in. Every change goes through <see cref="Mutate"/> or <see cref="Save"/> under one lock, so a
/// run recording itself and a user editing the schedule at the same time cannot lose each other's changes.</summary>
public static class ScheduleStore
{
    /// <summary>The generic data name both lists are kept under.</summary>
    public const string DataName = "llmassistant_schedules";

    /// <summary>SwarmUI silently discards writes with --no_persist, including run cursors and limits.</summary>
    internal const string NoPersistError = "Tasks and schedules are disabled while SwarmUI is running with --no_persist.";

    /// <summary>SwarmUI lowercases generic data keys. Preserve case-sensitive chat and assistant identities.</summary>
    internal static string StateKey(string scope, string id) => scope + "_" + Utilities.HashSHA256(Encoding.UTF8.GetBytes(id));

    /// <summary>The key of a user's list of schedules.</summary>
    private const string ListKey = "list";

    /// <summary>The key, in the shared user's data, of the list of users that have schedules.</summary>
    private const string UsersKey = "users";

    /// <summary>Serializes every change.</summary>
    private static readonly object WriteLock = new();

    /// <summary>Personal switches. Absent switches default to off, including unattended chat activation.</summary>
    public static JObject Options(User user) => ReadObject(user, "options");

    /// <summary>Reads one small per-user object. Corrupt data must not silently reset a pause switch or state.</summary>
    internal static JObject ReadObject(User user, string key)
    {
        string raw = user.GetGenericData(DataName, key);
        return string.IsNullOrEmpty(raw) ? [] : JObject.Parse(raw);
    }

    /// <summary>Serializes read-modify-write of shared variables and user switches.</summary>
    internal static void UpdateObject(User user, string key, Action<JObject> change)
    {
        if (Program.NoPersist)
        {
            throw new InvalidOperationException(NoPersistError);
        }
        lock (WriteLock)
        {
            JObject value = ReadObject(user, key);
            change(value);
            user.SaveGenericData(DataName, key, value.ToString(Formatting.None));
        }
    }

    /// <summary>Commit only if no run, edit or deletion changed the record since validation started.</summary>
    public static bool TryUpdate(User user, JObject schedule, JObject existing, bool preserveWorkspaceStamp = false)
    {
        lock (WriteLock)
        {
            string id = schedule.Value<string>("id");
            if (existing is null || !JToken.DeepEquals(existing, Get(user, id)))
            {
                return false;
            }
            EnsureIndexReadable();
            schedule["armedAt"] = DateTime.UtcNow.ToString("o");
            foreach (string field in new[] { "workspaceStamp", "idleLeaves", "deferUntil", "deferPath", "pendingAction", "completedAt" })
            {
                if (preserveWorkspaceStamp && field == "workspaceStamp") continue;
                schedule.Remove(field);
            }
            if (!JToken.DeepEquals(existing["task"], schedule["task"]) || !JToken.DeepEquals(existing["assistantId"], schedule["assistantId"])
                || !JToken.DeepEquals(existing[ScheduleWorkspaceScope.Token], schedule[ScheduleWorkspaceScope.Token])
                || !JToken.DeepEquals(existing[ScheduleWorkspaceScope.Worktrees], schedule[ScheduleWorkspaceScope.Worktrees]))
            {
                schedule.Remove("persistentId");
            }
            TaskRuntime.Cancel(user, id);
            return Save(user, schedule);
        }
    }

    /// <summary>Save an association-only edit without resetting the task's durable cursors or approved workspace.</summary>
    internal static bool TryUnlink(User user, JObject schedule, JObject expected)
    {
        lock (WriteLock)
        {
            if (expected is null || !JToken.DeepEquals(expected, Get(user, schedule.Value<string>("id")))) return false;
            return Save(user, schedule);
        }
    }

    /// <summary>A user's schedules, oldest first.</summary>
    public static JArray List(User user)
    {
        string raw = user?.GetGenericData(DataName, ListKey);
        return ParseArray(raw, "Your saved task list is invalid. No task changes were made; contact an administrator or restore the task data from a backup.");
    }

    /// <summary>Runs a synchronous decision against the task list while task writes are excluded.</summary>
    internal static T WithListLock<T>(User user, Func<JArray, T> operation)
    {
        lock (WriteLock)
        {
            return operation(List(user));
        }
    }

    /// <summary>Reads an absent list as empty, but never mistakes invalid saved data for an empty list.</summary>
    internal static JArray ParseArray(string raw, string error)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }
        try
        {
            return JArray.Parse(raw);
        }
        catch (JsonException ex)
        {
            throw new ScheduleStoreException(error, ex);
        }
    }

    /// <summary>One schedule, or null.</summary>
    public static JObject Get(User user, string id)
        => string.IsNullOrEmpty(id) ? null : List(user).OfType<JObject>().FirstOrDefault(s => s[ScheduleFields.Id]?.ToString() == id);

    /// <summary>Adds a schedule, or replaces the one with its id. False when it would be the user's 21st.</summary>
    public static bool Save(User user, JObject schedule)
    {
        lock (WriteLock)
        {
            JArray list = List(user);
            string id = schedule[ScheduleFields.Id].ToString();
            JObject existing = list.OfType<JObject>().FirstOrDefault(s => s[ScheduleFields.Id]?.ToString() == id);
            if (existing is null && list.Count >= ScheduleLimits.MaxPerUser)
            {
                return false;
            }
            if (existing is null)
            {
                list.Add(schedule);
            }
            else
            {
                existing.Replace(schedule);
            }
            Write(user, list);
            return true;
        }
    }

    /// <summary>Changes one schedule under the lock: <paramref name="change"/> edits it and says whether to save. Returns the schedule as it now is, or null when there is none.</summary>
    public static JObject Mutate(User user, string id, Func<JObject, bool> change)
    {
        lock (WriteLock)
        {
            JArray list = List(user);
            JObject schedule = list.OfType<JObject>().FirstOrDefault(s => s[ScheduleFields.Id]?.ToString() == id);
            if (schedule is null)
            {
                return null;
            }
            if (change(schedule))
            {
                Write(user, list);
            }
            return schedule;
        }
    }

    /// <summary>Removes a schedule. False when there was none.</summary>
    public static bool Delete(User user, string id, JObject expected = null)
    {
        lock (WriteLock)
        {
            JArray list = List(user);
            JToken schedule = list.FirstOrDefault(s => s[ScheduleFields.Id]?.ToString() == id);
            if (schedule is null || expected is not null && !JToken.DeepEquals(schedule, expected))
            {
                return false;
            }
            EnsureIndexReadable();
            TaskRuntime.Cancel(user, id);
            schedule.Remove();
            Write(user, list);
            return true;
        }
    }

    /// <summary>Saves a user's list and keeps the list of users in step with it.</summary>
    private static void Write(User user, JArray list)
    {
        if (Program.NoPersist)
        {
            throw new InvalidOperationException(NoPersistError);
        }
        // Do not write the user list if the shared scheduler index cannot safely be updated.
        EnsureIndexReadable();
        user.SaveGenericData(DataName, ListKey, list.ToString(Formatting.None));
        TaskEvents.Subscribe(user, list);
        SetHasSchedules(user.UserID, list.Count > 0);
    }

    /// <summary>Refuse mutations before cancelling a run or changing stored data when the shared index cannot be read.</summary>
    private static void EnsureIndexReadable()
    {
        if (Program.Sessions?.GenericSharedUser is not null)
        {
            _ = ReadUsers();
        }
    }

    /// <summary>The ids of the users that have schedules.</summary>
    public static List<string> UserIds()
    {
        lock (WriteLock)
        {
            return ReadUsers();
        }
    }

    /// <summary>Forgets a user that no longer exists (or has none), so the scheduler does not look for it again.</summary>
    public static void Forget(string userId)
    {
        lock (WriteLock)
        {
            SetHasSchedules(userId, false);
        }
    }

    /// <summary>The list of users, from the shared user's data. Call with the lock held.</summary>
    private static List<string> ReadUsers()
    {
        string raw = Program.Sessions?.GenericSharedUser?.GetGenericData(DataName, UsersKey);
        return [.. ParseArray(raw, "The task scheduler's user index is invalid. No task changes were made; contact an administrator or restore the index from a backup.").Select(t => t.ToString())];
    }

    /// <summary>Adds a user to the list of users with schedules, or removes it. Call with the lock held.</summary>
    private static void SetHasSchedules(string userId, bool has)
    {
        if (Program.Sessions?.GenericSharedUser is not User shared)
        {
            return;
        }
        List<string> users = ReadUsers();
        if (has == users.Contains(userId))
        {
            return;
        }
        if (has)
        {
            users.Add(userId);
        }
        else
        {
            users.Remove(userId);
        }
        shared.SaveGenericData(DataName, UsersKey, new JArray(users).ToString(Formatting.None));
    }
}
