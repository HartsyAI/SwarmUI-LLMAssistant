using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>Checks the same bounded, declarative task definitions for user edits and assistant proposals.</summary>
public static partial class TaskRules
{
    private static bool Number(JToken token, out decimal number)
    {
        number = 0;
        return token?.Type is JTokenType.Integer or JTokenType.Float
            && decimal.TryParse(token.ToString(Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool Integer(JToken token, int min, int max) => token?.Type == JTokenType.Integer
        && int.TryParse(token.ToString(), out int n) && n >= min && n <= max;

    private static bool Text(JToken token, int max, bool optional = false)
        => token?.Type == JTokenType.String && token.ToString().Length <= max && (optional || !string.IsNullOrWhiteSpace(token.ToString()));

    private static bool Scalar(JToken token) => Text(token, 4096, optional: true) || token?.Type is JTokenType.Boolean or JTokenType.Date || Number(token, out _);

    private static bool HasChat(JObject task) => Text(task["threadId"], 256);

    private static string MinutesError(JObject obj) => Integer(obj["minutes"], 1, ScheduleLimits.MaxEveryMinutes)
        ? null : $"minutes must be between 1 and {ScheduleLimits.MaxEveryMinutes}.";

    /// <summary>Keys are one path component, never JSON paths or object prototype names.</summary>
    public static bool ValidKey(string key) => key is { Length: > 0 and <= 64 } && key is not ("__proto__" or "constructor" or "prototype")
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>Checks the task body. ScheduleRules.Build also checks actual tool access, fallback prompts and time triggers.</summary>
    public static string Validate(JObject task) => Validate(task, null, null);

    internal static string Validate(JObject task, string prompt, HashSet<string> allowed)
    {
        if (task is null || task.ToString(Formatting.None).Length > 65536)
        {
            return "A task definition is required and cannot exceed 65536 characters.";
        }
        // The task is stored inside a schedule inside a user list. Leave room for that envelope in the JSON reader's depth limit.
        if (task.Descendants().OfType<JContainer>().Any(v => v.Ancestors().Skip(48).Any()))
        {
            return "The task definition is nested too deeply to store.";
        }
        // A typo such as "conditions" instead of "branches" must not silently turn a conditional task into an unconditional one.
        foreach (JProperty field in task.Properties())
        {
            if (field.Name is not ("mode" or "threadId" or "workspace" or "inCharacter" or "triggers" or "policy" or "branches"))
            {
                return $"Unknown task setting '{field.Name}'.";
            }
        }
        string mode = task["mode"]?.ToString() ?? "independent";
        if (mode is not ("independent" or "persistent" or "linked" or "silent"))
        {
            return "Choose independent, persistent, linked or silent mode.";
        }
        if ((task["threadId"] is JToken thread && !Text(thread, 256, optional: true))
            || (task["workspace"] is JToken workspace && !Text(workspace, 512, optional: true))
            || (task["inCharacter"] is JToken character && character.Type != JTokenType.Boolean))
        {
            return "Invalid task thread, workspace or character setting.";
        }
        if (mode == "linked" && !HasChat(task))
        {
            return "A linked task needs a chat.";
        }
        if (task["triggers"] is JToken triggers)
        {
            if (triggers is not JArray { Count: <= 8 } || triggers.Any(t => t is not JObject))
            {
                return "Choose up to 8 triggers.";
            }
            foreach (JObject trigger in triggers.OfType<JObject>())
            {
                if (TriggerError(trigger, HasChat(task)) is string error)
                {
                    return error;
                }
                if (trigger["event"]?.ToString() == "workspace" && !Text(task["workspace"], 512))
                {
                    return "A workspace trigger needs a workspace.";
                }
            }
        }
        if (task["policy"] is JToken policy)
        {
            if (policy is not JObject limits)
            {
                return "The task policy must be an object.";
            }
            foreach (JProperty property in limits.Properties())
            {
                JToken value = property.Value;
                bool valid = property.Name switch
                {
                    "maxRunsPerDay" => Integer(value, 1, 10000),
                    "maxRuns" => Integer(value, 1, 1000000),
                    "maxTokens" => Integer(value, 1, 10000000),
                    "maxCostPerDay" => Number(value, out decimal cost) && cost is > 0 and <= 1000000,
                    "timeoutSeconds" => Integer(value, 1, 86400),
                    "cooldownMinutes" => Integer(value, 0, ScheduleLimits.MaxEveryMinutes),
                    "maxFailures" => Integer(value, 1, 1000),
                    "expiresAt" => ScheduleTrigger.ReadDate(value) is not null,
                    _ => false
                };
                if (!valid)
                {
                    return $"Invalid task policy setting '{property.Name}'.";
                }
            }
        }
        if (task["branches"] is null or JArray { Count: 0 })
        {
            return mode == "silent" || prompt == "" ? "A task needs a prompt or a branch with actions." : null;
        }
        if (task["branches"] is not JArray { Count: <= 12 } branches)
        {
            return "A task may have up to 12 branches.";
        }
        int nodes = 0;
        int judgments = 0;
        foreach (JToken item in branches)
        {
            if (item is not JObject branch || branch["actions"] is not JArray { Count: > 0 and <= 12 } actions)
            {
                return "Each branch needs 1 to 12 actions.";
            }
            if (branch.Properties().Any(p => p.Name is not ("when" or "actions")))
            {
                return "A branch takes only when and actions.";
            }
            if (branch["when"] is JToken condition)
            {
                if (CheckCondition(condition, 1, ref nodes, ref judgments) is string reason)
                {
                    return reason;
                }
            }
            else if (branch.Next is not null)
            {
                return "Only the final branch can omit its condition.";
            }
            foreach (JToken action in actions)
            {
                if (action is not JObject obj)
                {
                    return "Every action must be an object.";
                }
                if (ActionError(obj, task, prompt, allowed) is string error)
                {
                    return error;
                }
            }
        }
        return judgments > 0 && mode == "silent" ? "Silent tasks cannot ask an AI for a judgment." : null;
    }

    private static string ActionError(JObject action, JObject task, string prompt, HashSet<string> allowed)
    {
        string kind = action["kind"]?.ToString();
        if (action.Next is not null && kind is "run" or "pause" or "complete" or "skip" or "defer")
        {
            return $"The {kind} action must end its branch.";
        }
        if (task["mode"]?.ToString() == "silent" && kind is "run" or "tool")
        {
            return "Silent tasks cannot call models or tools.";
        }
        switch (kind)
        {
            case "run":
                if (action["prompt"] is JToken text && !Text(text, ScheduleLimits.MaxPromptChars, optional: true))
                {
                    return "Invalid run prompt.";
                }
                return prompt == "" && !Text(action["prompt"], ScheduleLimits.MaxPromptChars) ? "A run needs a prompt." : null;
            case "notify":
            case "approval":
                return Text(action["text"], 4096) ? null : $"The {kind} action needs text (up to 4096 characters).";
            case "set":
            case "increment":
                if (!ValidKey(action["key"]?.ToString()) || action["key"]?.Type != JTokenType.String)
                {
                    return "Use a variable name of 1 to 64 letters, numbers, underscores or dashes.";
                }
                if (action["scope"]?.ToString() is not (null or "task" or "chat" or "assistant"))
                {
                    return "Unknown variable scope.";
                }
                if (action["scope"]?.ToString() == "chat" && !HasChat(task))
                {
                    return "A chat variable needs a linked chat.";
                }
                if (kind == "increment")
                {
                    return action["value"] is null || Number(action["value"], out _) ? null : "An increment needs a numeric value.";
                }
                return Scalar(action["value"]) ? null : "A variable value must be text, a number or a boolean.";
            case "defer":
                return MinutesError(action);
            case "trigger":
                return Text(action["id"], 256) ? null : "A trigger action needs a task id.";
            case "tool":
                if (!Text(action["toolId"], 256) || action["args"] is not (null or JObject))
                {
                    return "A tool action needs a tool id and an optional arguments object.";
                }
                string tool = action["toolId"].ToString();
                return ScheduleRules.BarredFromTasks.Contains(tool) || (allowed is not null && !allowed.Contains(tool))
                    ? $"The tool '{tool}' is not available to this task." : null;
            case "pause":
            case "complete":
            case "skip":
                return null;
            default:
                return "Unknown task action.";
        }
    }
}
