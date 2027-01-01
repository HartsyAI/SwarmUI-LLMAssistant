using System.Text.RegularExpressions;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>One ordinary chat turn's tool catalog. Only enabled built-ins participate. No searches leave the host.</summary>
internal sealed class ToolDiscovery
{
    internal const string Id = "find_tools";
    private readonly Dictionary<string, JObject> catalog;
    private readonly List<JObject> required;
    private readonly double ratio;
    private readonly int window;
    private readonly int reserve;
    private readonly List<JObject> pending = [];
    private List<JObject> current;
    internal int Budget { get; }

    /// <summary>Keep most of the working window available for conversation. Unknown windows use a conservative target.</summary>
    internal static int Target(int window, int resident, int reserve, long instructions)
    {
        if (window <= 0)
        {
            return 1024;
        }
        int effective = resident > 0 ? Math.Min(resident, window) : window;
        long free = Math.Max(0, effective - reserve - instructions);
        return (int)Math.Clamp(free / 6, 384, 2048);
    }

    private ToolDiscovery(List<JObject> all, int budget, double ratio, int window, int reserve)
    {
        this.ratio = ratio;
        this.window = window;
        this.reserve = reserve;
        Budget = budget;
        catalog = all.Where(t => t.Value<string>("id") is not (ToolConstants.Skill or ToolConstants.RecallHistory)
            && SmartToolSelection.IsBuiltIn(t, t.Value<string>("id")))
            .ToDictionary(t => t.Value<string>("id"), StringComparer.Ordinal);
        required = all.Where(t => !catalog.ContainsKey(t.Value<string>("id"))).ToList();
        required.Add(new JObject
        {
            ["id"] = Id,
            ["description"] = "Find a missing tool by name or keyword. Matching tools become callable next round. This only searches. Available names: "
                + string.Join(", ", catalog.Keys),
            ["parameters"] = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject { ["query"] = new JObject { ["type"] = "string" } },
                ["required"] = new JArray("query")
            }
        });
    }

    /// <summary>Plan from the enabled catalog and the cheaper keyword selection. Do not add a search call when everything fits.</summary>
    internal static ToolDiscovery Plan(List<JObject> all, List<JObject> preferred, string message, int budget, double ratio, int window, int reserve)
    {
        if (all.Count == 0 || all.Any(t => string.IsNullOrEmpty(t.Value<string>("id")) || string.Equals(t.Value<string>("id"), Id, StringComparison.OrdinalIgnoreCase))
            || all.Select(t => t.Value<string>("id")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count
            || (all.Count == preferred.Count && ContextWindowService.ToolDefinitionChars(preferred) * ratio <= budget))
        {
            return null;
        }
        ToolDiscovery plan = new(all, budget, ratio, window, reserve);
        if (plan.catalog.Count == 0)
        {
            return null;
        }
        HashSet<string> wanted = preferred.Select(t => t.Value<string>("id")).ToHashSet();
        List<JObject> ranked = plan.Rank(message is { Length: <= 8192 } ? message : "", false).Where(t => wanted.Contains(t.Value<string>("id"))).ToList();
        // On an ambiguous turn avoid assigning arbitrary tools just because they came first in the registry.
        if (preferred.Count < all.Count)
        {
            ranked.AddRange(plan.catalog.Values.Where(t => wanted.Contains(t.Value<string>("id"))));
        }
        plan.current = plan.Pack(ranked, budget);
        // A large first match can exceed the soft share. If nothing was deferred, omit the search schema.
        return plan.current.Count - 1 == all.Count ? null : plan;
    }

    internal List<JObject> Initial => [.. current];

    private static HashSet<string> Words(string text) => Regex.Matches(text, @"[\p{L}\p{N}]+").Select(m => m.Value.ToLowerInvariant())
        .Where(word => word.Length > 1 && word is not ("the" or "and" or "for" or "with" or "to" or "of" or "my" or "in" or "on" or "is" or "an" or "tool" or "tools"))
        .ToHashSet();

    private IEnumerable<JObject> Rank(string query, bool descriptions)
    {
        string text = (query ?? "").Trim();
        HashSet<string> terms = Words(text);
        int Score(JObject tool)
        {
            string id = tool.Value<string>("id");
            if (string.Equals(id, text, StringComparison.OrdinalIgnoreCase))
            {
                return 10000;
            }
            if (text.Contains(id, StringComparison.OrdinalIgnoreCase))
            {
                return 1000;
            }
            int score = Words(id + " " + tool.Value<string>("name")).Count(terms.Contains) * 10;
            if (descriptions)
            {
                string prose = tool.Value<string>("description") ?? "";
                score += Words(prose[..Math.Min(512, prose.Length)]).Count(terms.Contains);
            }
            return score;
        }
        return catalog.Values.Select(t => (Tool: t, Score: Score(t))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).Select(x => x.Tool);
    }

    private List<JObject> Pack(IEnumerable<JObject> candidates, int limit)
    {
        List<JObject> result = [.. required];
        foreach (JObject tool in candidates.Distinct())
        {
            // One relevant definition may exceed the soft share. Keep schemas whole and respect the reply reservation.
            double cost = ContextWindowService.ToolDefinitionChars([.. result, tool]) * ratio;
            if (cost <= limit || result.Count == required.Count && cost <= (window > 0 ? window - reserve : 2048))
            {
                result.Add(tool);
            }
        }
        return result;
    }

    /// <summary>Never execute a deferred tool in the same response as a search, even in a batch of calls.</summary>
    internal bool Offered(string name) => current.Any(t => t.Value<string>("id") == name);

    internal JObject Search(JObject arguments)
    {
        string query = arguments?["query"]?.Type == JTokenType.String ? arguments.Value<string>("query")?.Trim() : null;
        if (string.IsNullOrEmpty(query) || query.Length > 160)
        {
            return new JObject { ["success"] = false, ["error"] = "Supply a tool name or keywords in query (1 to 160 characters)." };
        }
        List<JObject> matches = Rank(query, true).Take(3).ToList();
        if (matches.FirstOrDefault()?.Value<string>("id") is string exact && string.Equals(query, exact, StringComparison.OrdinalIgnoreCase))
        {
            matches = [matches[0]];
        }
        if (matches.Count == 0)
        {
            return new JObject { ["success"] = true, ["matches"] = new JArray() };
        }
        if (pending.Count == 0 && matches.All(t => Offered(t.Value<string>("id"))))
        {
            return new JObject { ["success"] = true, ["matches"] = new JArray(matches.Select(t => t.Value<string>("id"))),
                ["message"] = "Already available. Call a matching tool directly instead of searching again." };
        }
        List<JObject> accepted = Pack(pending.Concat(matches), Budget);
        List<JObject> found = matches.Where(t => accepted.Contains(t)).ToList();
        if (found.Count == 0)
        {
            return new JObject { ["success"] = false, ["error"] = "The matching tool definitions exceed the tool budget. Ask the user to select the tool directly." };
        }
        pending.AddRange(found.Where(t => !pending.Contains(t)));
        return new JObject { ["success"] = true, ["matches"] = new JArray(found.Select(t => t.Value<string>("id"))) };
    }

    /// <summary>Rotate definitions between provider calls without changing the original request or future turns.</summary>
    internal void PrepareRound(ExtendedLLMInput next)
    {
        if (pending.Count > 0)
        {
            current = Pack(pending.Concat(current.Where(t => catalog.ContainsKey(t.Value<string>("id")))), Budget);
            pending.Clear();
            next.Tools = [.. current];
            if (window > 0 && Math.Ceiling(next.SentChars() * ratio) + reserve > window)
            {
                next.Tools = [.. required, current.First(t => !required.Contains(t))];
                if (Math.Ceiling(next.SentChars() * ratio) + reserve > window)
                {
                    throw new InvalidOperationException("The requested tool and reply no longer fit this model's context window. Shorten the chat or lower the reply limit.");
                }
                current = [.. next.Tools];
            }
        }
        next.Tools = [.. current];
    }
}
