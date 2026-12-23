using System.Text;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Context;

/// <summary>A chat's working memory: the state a long piece of work must not lose when the start of its conversation is summarized. It is stored on the chat
/// (<c>workingMemory</c>, next to <c>compactions</c>), re-sent in the system prompt on every reply, verbatim, and never summarized. Its own fields are the goal,
/// the constraints, the decisions, the unresolved errors, the preferences, the last commands and the pinned messages. The open tasks and the touched files are
/// not copied here: they are read from the chat's task list and change journal when the prompt is built (see <see cref="WorkingMemoryService"/>).
/// This class is pure: it shapes, merges, renders and parses, and touches no disk.</summary>
public static class WorkingMemory
{
    /// <summary>The key the memory is stored under on a chat.</summary>
    public const string Key = "workingMemory";

    /// <summary>Caps on what is kept. A field is cut to its cap when it is saved, so the memory stays a bounded part of every request.</summary>
    public const int MaxGoalChars = 1000, MaxItems = 20, MaxItemChars = 300, MaxCommands = 5, MaxPinned = 10, MaxPinnedChars = 1000;

    /// <summary>The most characters the rendered memory may take in a request. A section that would pass it is left out, and the prompt says so.</summary>
    public const int MaxRenderChars = 6000;

    /// <summary>The line that starts the working-memory update in a summarizer's reply: a JSON object after it.</summary>
    public const string UpdateMarker = "WORKING_MEMORY:";

    /// <summary>The list fields that a summarizer's update may add to.</summary>
    public static readonly string[] ListKeys = ["constraints", "decisions", "errors", "preferences"];

    /// <summary>An empty memory, with every field present.</summary>
    public static JObject Empty() => new()
    {
        ["goal"] = "",
        ["constraints"] = new JArray(),
        ["decisions"] = new JArray(),
        ["errors"] = new JArray(),
        ["preferences"] = new JArray(),
        ["commands"] = new JArray(),
        ["pinned"] = new JArray(),
    };

    /// <summary>A copy of <paramref name="raw"/> in the stored form: every field present, every text trimmed and cut to its cap, each list without repeats and
    /// kept to its newest <see cref="MaxItems"/>, and the commands and pins kept to their newest. Anything else in <paramref name="raw"/> is dropped.</summary>
    public static JObject Normalize(JToken raw)
    {
        JObject source = raw as JObject ?? new JObject();
        JObject result = Empty();
        result["goal"] = Clip(source["goal"]?.ToString(), MaxGoalChars);
        foreach (string key in ListKeys)
        {
            result[key] = new JArray(Items(source[key], MaxItems, MaxItemChars));
        }
        result["commands"] = new JArray(Commands(source["commands"]));
        result["pinned"] = new JArray(Pins(source["pinned"]));
        return result;
    }

    /// <summary>The memory after <paramref name="update"/> (a summarizer's reply, or an empty object) is applied to <paramref name="current"/>: a goal the update
    /// gives replaces the goal, and the update's constraints, decisions, errors and preferences are added to the lists, without repeats. The commands and the pinned
    /// messages are not the update's to change. The result is normalized.</summary>
    public static JObject Merge(JObject current, JObject update)
    {
        JObject merged = Normalize(current);
        string goal = Clip(update?["goal"]?.ToString(), MaxGoalChars);
        if (goal.Length > 0)
        {
            merged["goal"] = goal;
        }
        foreach (string key in ListKeys)
        {
            List<string> items = [.. Arr(merged[key]).Select(t => t.ToString()), .. Items(update?[key], MaxItems, MaxItemChars)];
            merged[key] = new JArray(Dedupe(items).TakeLast(MaxItems));
        }
        return merged;
    }

    /// <summary>Fold generated notes only, never the owner's memory. A correction can retire an exact decision shown to the
    /// summarizer. The model judges whether the story changed. The exact match only limits which notes it can retire.
    /// Keep the corrections alongside the new decisions so replaying a chunked summary has the same effect.</summary>
    internal static JObject MergeGenerated(JObject current, JObject update, IReadOnlyCollection<string> shown)
    {
        JObject earlier = Normalize(current);
        string[] retired = Arr(update?["supersededDecisions"]).Where(t => t.Type == JTokenType.String)
            .Select(t => t.ToString()).Where(shown.Contains).Distinct().ToArray();
        if (retired.Length > 0)
        {
            earlier["decisions"] = new JArray(Arr(earlier["decisions"]).Where(item => !retired.Contains(item.ToString())));
        }
        JObject merged = Merge(earlier, update);
        string[] corrections = Arr(current?["supersededDecisions"]).Select(t => t.ToString()).Union(retired).TakeLast(MaxItems).ToArray();
        if (corrections.Length > 0)
        {
            merged["supersededDecisions"] = new JArray(corrections);
        }
        return merged;
    }

    /// <summary>The memory as the model is told it, with the open tasks and the touched files given by the caller. Empty when nothing is set (the prompt then has no
    /// section at all). Sections past <see cref="MaxRenderChars"/> are left out, and the text says so.</summary>
    public static string Render(JObject memory, IEnumerable<JObject> openTasks, IEnumerable<string> files)
    {
        JObject m = Normalize(memory);
        List<string> sections = [];
        if (!string.IsNullOrEmpty(m["goal"]?.ToString()))
        {
            sections.Add($"Goal: {m["goal"]}");
        }
        AddList(sections, "Constraints", Strings(m["constraints"]));
        AddList(sections, "Open tasks (from the task list)", (openTasks ?? Enumerable.Empty<JObject>()).Select(t => $"[{t["status"]?.ToString() ?? "pending"}] {t["content"]}"));
        AddList(sections, "Files touched", files ?? Enumerable.Empty<string>());
        AddList(sections, "Last commands", Strings(m["commands"], c => $"`{c["command"]}` -> {(c["success"]?.Value<bool>() == true ? "ok" : "failed")}{(c["exitCode"] is { Type: not JTokenType.Null } code ? $" (exit {code})" : "")}"));
        AddList(sections, "Decisions", Strings(m["decisions"]));
        AddList(sections, "Unresolved errors", Strings(m["errors"]));
        AddList(sections, "Preferences", Strings(m["preferences"]));
        AddList(sections, "Pinned messages", Arr(m["pinned"]).OfType<JObject>().Select(p => $"[{p["role"]}] {p["text"]}"));
        if (sections.Count == 0)
        {
            return "";
        }
        StringBuilder sb = new("# Working memory\n\nThe notes below are kept for this chat as they are written. They are not part of the summary, and nothing here is shortened by it.\n");
        bool cut = false;
        foreach (string section in sections)
        {
            if (sb.Length + section.Length + 2 > MaxRenderChars)
            {
                cut = true;
                break;
            }
            sb.Append('\n').Append(section).Append('\n');
        }
        if (cut)
        {
            sb.Append("\n[Some working memory is not shown, because it is too long. Shorten it in the chat's working memory.]\n");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Splits a summarizer's reply into the summary and the working-memory update: the update is the JSON object after the last
    /// <see cref="UpdateMarker"/>. The summary is the text before it. <paramref name="update"/> is null when there is no marker or the JSON does not read as an object.</summary>
    public static string SplitUpdate(string output, out JObject update)
    {
        update = null;
        output ??= "";
        int at = output.LastIndexOf(UpdateMarker, StringComparison.Ordinal);
        if (at < 0)
        {
            return output.Trim();
        }
        string json = output[(at + UpdateMarker.Length)..].Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            int firstBreak = json.IndexOf('\n');
            json = firstBreak < 0 ? "" : json[(firstBreak + 1)..];
            json = json.TrimEnd().EndsWith("```", StringComparison.Ordinal) ? json.TrimEnd()[..^3] : json;
            json = json.Trim();
        }
        try
        {
            update = JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            update = null;
        }
        return output[..at].Trim();
    }

    /// <summary>A pinned message as stored: the id, who wrote it and its text as it was when pinned, cut to <see cref="MaxPinnedChars"/>.</summary>
    public static JObject PinFor(string messageId, string role, string text) => new()
    {
        ["messageId"] = messageId,
        ["role"] = role,
        ["text"] = Clip(text, MaxPinnedChars),
    };

    /// <summary>A command's result as stored: the command as run (cut to 300 characters), its exit code (null when it had none) and whether it succeeded.</summary>
    public static JObject CommandFor(string command, int? exitCode, bool success) => new()
    {
        ["command"] = Clip(command, 300),
        ["exitCode"] = exitCode is null ? JValue.CreateNull() : new JValue(exitCode.Value),
        ["success"] = success,
    };

    /// <summary>Adds the commands of <paramref name="memory"/> to the list kept, newest last, and keeps the newest <see cref="MaxCommands"/>.</summary>
    public static JObject WithCommand(JObject memory, JObject command)
    {
        JObject m = Normalize(memory);
        List<JToken> list = [.. Arr(m["commands"]), command];
        m["commands"] = new JArray(list.TakeLast(MaxCommands));
        return m;
    }

    /// <summary>The memory with a message pinned (added, or refreshed when already pinned) or unpinned. Only the newest <see cref="MaxPinned"/> stay pinned.</summary>
    public static JObject WithPin(JObject memory, string messageId, string role, string text, bool pinned)
    {
        JObject m = Normalize(memory);
        List<JToken> list = Arr(m["pinned"]).Where(p => p["messageId"]?.ToString() != messageId).ToList();
        if (pinned)
        {
            list.Add(PinFor(messageId, role, text));
        }
        m["pinned"] = new JArray(list.TakeLast(MaxPinned));
        return m;
    }

    /// <summary>The text cut to <paramref name="max"/> characters, marked when something was dropped. Null and blank give "".</summary>
    internal static string Clip(string text, int max)
    {
        string trimmed = (text ?? "").Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + " …[cut]";
    }

    /// <summary>The elements of a JSON array, or none when the token is not an array.</summary>
    private static IEnumerable<JToken> Arr(JToken token) => token is JArray array ? array : Enumerable.Empty<JToken>();

    private static List<string> Items(JToken token, int max, int maxChars)
    {
        List<string> items = [];
        if (token is JArray array)
        {
            foreach (JToken item in array)
            {
                string text = Clip(item?.ToString(), maxChars);
                if (text.Length > 0)
                {
                    items.Add(text);
                }
            }
        }
        return [.. Dedupe(items).TakeLast(max)];
    }

    private static List<string> Dedupe(IEnumerable<string> items)
    {
        // Keeps the newest copy of each text, so an item said again moves to the end of its list.
        List<string> reversed = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string item in items.Reverse())
        {
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item))
            {
                reversed.Add(item);
            }
        }
        reversed.Reverse();
        return reversed;
    }

    private static List<JObject> Commands(JToken token)
    {
        List<JObject> list = [];
        foreach (JObject entry in Arr(token).OfType<JObject>())
        {
            string command = Clip(entry["command"]?.ToString(), 300);
            if (command.Length > 0)
            {
                // The memory is also written by the SetWorkingMemory route, so its fields are read defensively: a value of the wrong type is dropped, not thrown on.
                long rawExit = entry["exitCode"]?.Type == JTokenType.Integer ? entry["exitCode"].Value<long>() : long.MinValue;
                int? exitCode = rawExit is >= int.MinValue and <= int.MaxValue ? (int)rawExit : null;
                bool success = entry["success"]?.Type == JTokenType.Boolean && entry["success"].Value<bool>();
                list.Add(CommandFor(command, exitCode, success));
            }
        }
        return list.TakeLast(MaxCommands).ToList();
    }

    private static List<JObject> Pins(JToken token)
    {
        List<JObject> list = [];
        foreach (JObject entry in Arr(token).OfType<JObject>())
        {
            string text = Clip(entry["text"]?.ToString(), MaxPinnedChars);
            if (text.Length > 0)
            {
                list.Add(PinFor(entry["messageId"]?.ToString() ?? "", entry["role"]?.ToString() ?? "", text));
            }
        }
        return list.TakeLast(MaxPinned).ToList();
    }

    private static IEnumerable<string> Strings(JToken token, Func<JObject, string> render = null)
    {
        IEnumerable<JToken> array = Arr(token);
        return render is null
            ? array.Select(t => t.ToString()).Where(s => s.Length > 0)
            : array.OfType<JObject>().Select(render);
    }

    private static void AddList(List<string> sections, string heading, IEnumerable<string> items)
    {
        List<string> lines = items.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => $"- {i}").ToList();
        if (lines.Count > 0)
        {
            sections.Add($"{heading}:\n{string.Join('\n', lines)}");
        }
    }
}
