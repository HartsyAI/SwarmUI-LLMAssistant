using Newtonsoft.Json.Linq;
using NodaTime;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>Time, event, inactivity and manual triggers. A schedule without a task uses its single original timer.</summary>
public static partial class TaskRules
{
    /// <summary>The effective trigger list. The original trigger is also the shorthand for a task with one timer.</summary>
    private static IEnumerable<JObject> Triggers(JObject schedule)
    {
        if (schedule?[ScheduleFields.Task] is JObject task && task["triggers"] is JArray { Count: > 0 } list)
        {
            return list.OfType<JObject>();
        }
        return schedule?[ScheduleFields.Trigger] is JObject trigger ? [trigger] : [];
    }

    private static bool IsTimer(JObject trigger) => trigger["kind"]?.ToString()?.Trim().ToLowerInvariant() is ScheduleTrigger.Every or ScheduleTrigger.Cron or ScheduleTrigger.At;

    /// <summary>Only the chosen trigger's fields are valid. A stray event field must not turn another kind into a subscription.</summary>
    private static string TriggerError(JObject trigger, JObject task)
    {
        string kind = trigger["kind"]?.ToString();
        foreach (JProperty field in trigger.Properties())
        {
            if (field.Name == "kind")
            {
                continue;
            }
            bool allowed = kind?.Trim().ToLowerInvariant() switch
            {
                ScheduleTrigger.Every => field.Name is "everyMinutes" or "anchor",
                ScheduleTrigger.At => field.Name == "at",
                ScheduleTrigger.Cron => field.Name == "cron",
                "event" => field.Name is "event" or "sourceId",
                "idle" => field.Name == "minutes",
                _ => false
            };
            if (!allowed)
            {
                return $"Unexpected trigger field '{field.Name}' for '{kind}'.";
            }
        }
        if (IsTimer(trigger))
        {
            return null;
        }
        switch (kind)
        {
            case "manual":
                return null;
            case "idle":
                return !HasChat(task) ? "An idle trigger needs a linked chat." : MinutesError(trigger);
            case "event":
                if (trigger["event"]?.ToString() is not ("message" or "reply" or "batch" or "session" or "task" or "state" or "external" or "workspace"))
                {
                    return "Unknown task event.";
                }
                if (trigger["sourceId"] is not null && !Text(trigger["sourceId"], 256, optional: true))
                {
                    return "Invalid event source id.";
                }
                if (trigger["event"].ToString() is "message" or "reply" && HasChat(task)
                    && trigger.Value<string>("sourceId") is { Length: > 0 } source && source != task.Value<string>("threadId"))
                {
                    return "Message and reply triggers must use the selected chat.";
                }
                return null;
            default:
                return "Unknown trigger. Choose a timer, event, idle or manual trigger.";
        }
    }

    /// <summary>Validates and normalizes the full list in a new definition. The first trigger is mirrored for legacy readers.</summary>
    internal static string SetTriggers(JObject schedule, JObject existing, DateTime nowUtc, bool enabled)
    {
        string zoneId = schedule[ScheduleFields.TimeZone]?.ToString();
        if (!ScheduleTrigger.TryZone(zoneId, out DateTimeZone zone, out string error))
        {
            return error;
        }
        JArray result = [];
        List<ScheduleTrigger> timers = [];
        JObject task = schedule[ScheduleFields.Task] as JObject;
        foreach (JObject input in Triggers(schedule))
        {
            // The top-level trigger shorthand has to pass the same checks as task.triggers.
            if (task is not null && TriggerError(input, task) is string invalid)
            {
                return invalid;
            }
            if (!IsTimer(input))
            {
                if (task is null)
                {
                    return "A schedule needs an every, cron or at trigger.";
                }
                result.Add(input);
                continue;
            }
            JObject json = (JObject)input.DeepClone();
            // Preserve a repeating timer's cadence when an editor sends only its interval, including after reordering triggers.
            if (json["anchor"] is null && json["kind"]?.ToString() == ScheduleTrigger.Every)
            {
                JObject previous = Triggers(existing).FirstOrDefault(t => t["kind"]?.ToString() == ScheduleTrigger.Every &&
                    (task is null || JToken.DeepEquals(t["everyMinutes"], json["everyMinutes"])));
                if (previous?["anchor"] is JToken anchor)
                {
                    json["anchor"] = anchor;
                }
            }
            if (!ScheduleTrigger.TryFromJson(json, zone.Id, nowUtc, out ScheduleTrigger timer, out error))
            {
                return error;
            }
            timers.Add(timer);
            JObject saved = timer.ToJson();
            // ScheduleStore reads ISO timestamps as date tokens. Match those types when comparing a toggle to a stored definition,
            // or it would look like an edit and discard the persistent conversation and the assistant's management rights.
            if (task is not null && timer.Kind == ScheduleTrigger.Every)
            {
                saved["anchor"] = timer.AnchorUtc;
            }
            if (task is not null && timer.Kind == ScheduleTrigger.At)
            {
                saved["at"] = timer.AtUtc;
            }
            result.Add(saved);
        }
        if (result.Count == 0)
        {
            return "A schedule needs a trigger.";
        }
        DateTime? next = enabled ? Next(timers, nowUtc) : null;
        if (enabled && next is null && timers.Count == result.Count)
        {
            return timers.All(t => t.Kind == ScheduleTrigger.At) ? "That time has already passed." : "That schedule never runs.";
        }
        if (task is not null)
        {
            task["triggers"] = result;
        }
        schedule[ScheduleFields.Trigger] = result[0];
        schedule[ScheduleFields.TimeZone] = zone.Id;
        SetNext(schedule, next, enabled);
        return null;
    }

    /// <summary>Re-enables a saved schedule from now. A past one-shot cannot be switched on.</summary>
    public static string Enable(JObject schedule, DateTime nowUtc)
        => schedule?[ScheduleWorkspaceScope.PendingWorktree] is { Type: not JTokenType.Null }
            ? ScheduleWorkspaceScope.PendingWorktreeError
            : schedule?[ScheduleWorkspaceScope.ReviewRequired] is { Type: not JTokenType.Null }
                ? ScheduleWorkspaceScope.ReviewRequiredError : SetTriggers(schedule, schedule, nowUtc, true);

    private static void SetNext(JObject schedule, DateTime? next, bool enabled)
    {
        schedule[ScheduleFields.Enabled] = enabled;
        if (next is null)
        {
            schedule.Remove(ScheduleFields.NextRunAt);
        }
        else
        {
            schedule[ScheduleFields.NextRunAt] = next.Value.ToString("o");
        }
    }

    /// <summary>Parses validated stored timers once per preview or advance, never once per occurrence.</summary>
    private static List<ScheduleTrigger> Timers(JObject schedule, DateTime nowUtc)
    {
        List<ScheduleTrigger> timers = [];
        foreach (JObject input in Triggers(schedule).Where(IsTimer))
        {
            if (ScheduleTrigger.TryFromJson(input, schedule[ScheduleFields.TimeZone]?.ToString(), nowUtc, out ScheduleTrigger timer, out _))
            {
                timers.Add(timer);
            }
        }
        return timers;
    }

    private static DateTime? Next(List<ScheduleTrigger> timers, DateTime afterUtc)
        => timers.Select(t => t.NextAfter(afterUtc)).Min();

    /// <summary>Coalesce simultaneous triggers and apply the existing minimum spacing across timers, counting from the due instant, not scheduler jitter.</summary>
    private static DateTime AfterOccurrence(DateTime due, DateTime nowUtc)
    {
        long earliest = Math.Min(DateTime.MaxValue.Ticks, due.Ticks + TimeSpan.TicksPerMinute * ScheduleLimits.MinIntervalMinutes - 1);
        return new DateTime(Math.Max(earliest, nowUtc.Ticks), DateTimeKind.Utc);
    }

    internal static void Advance(JObject schedule, DateTime nowUtc)
    {
        List<ScheduleTrigger> timers = Timers(schedule, nowUtc);
        DateTime after = timers.Count > 1 && ScheduleTrigger.ReadDate(schedule[ScheduleFields.NextRunAt]) is DateTime due
            ? AfterOccurrence(due, nowUtc) : nowUtc;
        DateTime? next = Next(timers, after);
        SetNext(schedule, next, next is not null || Triggers(schedule).Any(t => !IsTimer(t)));
    }

    /// <summary>The next distinct times, excluding events. An event-only task has no fixed times.</summary>
    public static (List<DateTime> Times, string Error) Preview(JObject schedule, DateTime nowUtc, int count)
    {
        if (schedule is null)
        {
            return ([], "A task needs a trigger.");
        }
        JObject copy = (JObject)schedule.DeepClone();
        if (copy[ScheduleFields.Task] is JObject task && Validate(task) is string invalid)
        {
            return ([], invalid);
        }
        if (SetTriggers(copy, null, nowUtc, false) is string error)
        {
            return ([], error);
        }
        List<DateTime> times = [];
        List<ScheduleTrigger> timers = Timers(copy, nowUtc);
        DateTime after = nowUtc;
        while (times.Count < Math.Min(count, 10) && Next(timers, after) is DateTime next)
        {
            times.Add(next);
            if (next.Year == 9999)
            {
                break;
            }
            after = timers.Count > 1 ? AfterOccurrence(next, nowUtc) : next;
        }
        return (times, null);
    }

    /// <summary>Human-readable summary for the task list and assistant tools.</summary>
    public static string Describe(JObject schedule, DateTime nowUtc)
    {
        List<string> words = [];
        foreach (JObject input in Triggers(schedule))
        {
            words.Add(input["kind"]?.ToString() switch
            {
                "event" => $"on {input["event"]}",
                "idle" => $"after {input["minutes"]} idle minutes",
                "manual" => "manual",
                _ => ScheduleTrigger.TryFromJson(input, schedule[ScheduleFields.TimeZone]?.ToString(), nowUtc, out ScheduleTrigger timer, out _) ? timer.Describe() : "invalid trigger",
            });
        }
        return string.Join(" or ", words);
    }
}
