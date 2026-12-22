using System.IO.Enumeration;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Schedules;

/// <summary>First matching branch wins. Missing facts and type mismatches are errors, never permission to take the fallback branch.</summary>
public static partial class TaskRules
{
    private static string CheckCondition(JToken token, int depth, ref int nodes, ref int judgments)
    {
        if (token is not JObject condition || depth > 6 || ++nodes > 64)
        {
            return "Use at most 64 conditions nested up to 6 levels deep.";
        }
        if (condition["all"] is not null || condition["any"] is not null)
        {
            if (condition.Count != 1 || (condition["all"] ?? condition["any"]) is not JArray { Count: > 0 } group)
            {
                return "Use one non-empty all or any group.";
            }
            foreach (JToken child in group)
            {
                if (CheckCondition(child, depth + 1, ref nodes, ref judgments) is string error)
                {
                    return error;
                }
            }
            return null;
        }
        if (condition["not"] is JToken negated)
        {
            return condition.Count == 1 ? CheckCondition(negated, depth + 1, ref nodes, ref judgments) : "Use not with one condition.";
        }
        if (condition["ai"] is JToken ai)
        {
            return condition.Count == 1 && Text(ai, 2048) && ++judgments <= 4 ? null : "Use up to 4 AI questions of at most 2048 characters each.";
        }
        if (!Text(condition["field"], 256) || condition["field"].ToString().Split('.').Any(part => !ValidKey(part)))
        {
            return "A condition needs a field name, for example event.kind or state.count.";
        }
        JToken value = condition["value"];
        bool valid = condition["op"]?.ToString() switch
        {
            "exists" => true,
            "eq" or "ne" => Scalar(value),
            "gt" or "gte" or "lt" or "lte" => Number(value, out _),
            "contains" or "matches" => Text(value, 1024),
            _ => false
        };
        return valid ? null : "Invalid condition operator or comparison value.";
    }

    /// <summary>Evaluates a validated task with nested facts. An absent branch list means the schedule's default prompt.</summary>
    public static (int Branch, JArray Actions, string Error) Select(JObject task, JObject facts) => Select(task, facts, out _);

    /// <summary>When the first required AI answer is missing, returns an error and also supplies the exact question.
    /// A caller can answer it once, populate facts.ai[question] with a boolean and resume by calling Select again.</summary>
    public static (int Branch, JArray Actions, string Error) Select(JObject task, JObject facts, out string aiPrompt)
    {
        aiPrompt = null;
        if (task?["branches"] is null or JArray { Count: 0 })
        {
            return (0, [new JObject { ["kind"] = "run" }], null);
        }
        if (task["branches"] is not JArray branches)
        {
            return (-1, [], "Invalid branch list.");
        }
        for (int index = 0; index < branches.Count; index++)
        {
            if (branches[index] is not JObject branch || branch["actions"] is not JArray actions)
            {
                return (-1, [], "Invalid branch.");
            }
            if (branch["when"] is JToken condition)
            {
                (bool match, string error) = Evaluate(condition, facts, out aiPrompt);
                if (error is not null)
                {
                    return (-1, [], error);
                }
                if (!match)
                {
                    continue;
                }
            }
            return (index, actions, null);
        }
        return (-1, [], null);
    }

    private static (bool Match, string Error) Evaluate(JToken token, JObject facts, out string aiPrompt)
    {
        aiPrompt = null;
        if (token is not JObject condition)
        {
            return (false, "Invalid condition.");
        }
        if ((condition["all"] ?? condition["any"]) is JArray group)
        {
            bool all = condition["all"] is not null;
            foreach (JToken child in group)
            {
                (bool match, string error) = Evaluate(child, facts, out aiPrompt);
                if (error is not null || match != all)
                {
                    return (match, error);
                }
            }
            return (all, null);
        }
        if (condition["not"] is JToken negated)
        {
            (bool match, string error) = Evaluate(negated, facts, out aiPrompt);
            return (!match, error);
        }
        if (condition["ai"] is JToken question)
        {
            JToken answer = (facts?["ai"] as JObject)?[question.ToString()];
            if (answer?.Type == JTokenType.Boolean)
            {
                return (answer.Value<bool>(), null);
            }
            if (answer is null)
            {
                aiPrompt = question.ToString();
            }
            return (false, "This condition needs a boolean AI answer.");
        }
        string field = condition["field"]?.ToString() ?? "";
        JToken actual = facts;
        foreach (string name in field.Split('.'))
        {
            actual = (actual as JObject)?[name];
        }
        string op = condition["op"]?.ToString();
        if (op == "exists")
        {
            return (actual is not null && actual.Type != JTokenType.Null, null);
        }
        if (actual is null || actual.Type == JTokenType.Null)
        {
            return (false, $"Missing fact '{field}'.");
        }
        JToken value = condition["value"];
        if (Number(actual, out decimal left) && Number(value, out decimal right))
        {
            return op switch
            {
                "eq" => (left == right, null),
                "ne" => (left != right, null),
                "lt" => (left < right, null),
                "lte" => (left <= right, null),
                "gt" => (left > right, null),
                "gte" => (left >= right, null),
                _ => (false, $"Invalid comparison for '{field}'.")
            };
        }
        if (op is "eq" or "ne" && actual.Type == value?.Type && actual.Type is JTokenType.Boolean or JTokenType.String or JTokenType.Date)
        {
            return (JToken.DeepEquals(actual, value) == (op == "eq"), null);
        }
        if (actual.Type == JTokenType.String && value?.Type == JTokenType.String)
        {
            if (op == "contains")
            {
                return (actual.ToString().Contains(value.ToString(), StringComparison.OrdinalIgnoreCase), null);
            }
            if (op == "matches")
            {
                return (FileSystemName.MatchesSimpleExpression(value.ToString(), actual.ToString(), ignoreCase: true), null);
            }
        }
        return (false, $"Incompatible comparison for '{field}'.");
    }
}
