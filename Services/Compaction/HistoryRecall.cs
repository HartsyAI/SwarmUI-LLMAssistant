using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Compaction;

/// <summary>Keyword search over the messages a summary covers, for the <c>recall_history</c> tool: the messages are still in the chat, but a model reads only the
/// summary, so this lets it look back. Keywords only: the words of the query are matched, without case, against each message's text. Pure.</summary>
public static class HistoryRecall
{
    /// <summary>The most matches one search returns, and the most it returns by default.</summary>
    public const int MaxHits = 10, DefaultHits = 5;

    /// <summary>The longest excerpt of a message a match returns, in characters.</summary>
    public const int ExcerptChars = 400;

    /// <summary>The longest query, in characters. A query is a few words.</summary>
    public const int MaxQueryChars = 200;

    /// <summary>One matching message: its id, who wrote it, the excerpt around the first match, and how many of the query's words it has.</summary>
    public sealed record Hit(string MessageId, string Role, string Excerpt, int Score);

    /// <summary>Words too common to find anything by: a match on one of them says nothing about the chat.</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "were", "what", "how", "when", "where", "which", "who", "you", "your", "about", "have", "has", "not", "but", "can", "did", "does",
    };

    /// <summary>The words of a query: letters and digits, lower-cased, two characters or more, without common words and repeats. Empty when there are none.</summary>
    public static List<string> Terms(string query)
        => [.. System.Text.RegularExpressions.Regex.Matches((query ?? "").ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).Where(w => w.Length >= 2 && !CommonWords.Contains(w)).Distinct()];

    /// <summary>The messages of <paramref name="covered"/> (in order, oldest first) that have at least one word of <paramref name="query"/>, best first: the most words
    /// matched, then the newest. At most <paramref name="limit"/>, which is kept between 1 and <see cref="MaxHits"/>.</summary>
    public static List<Hit> Search(IReadOnlyList<JObject> covered, string query, int limit = DefaultHits)
    {
        List<string> terms = Terms(query);
        if (terms.Count == 0 || covered is null)
        {
            return [];
        }
        int take = Math.Clamp(limit, 1, MaxHits);
        List<(int Index, Hit Hit)> matches = [];
        for (int i = 0; i < covered.Count; i++)
        {
            string text = covered[i]["content"]?.ToString() ?? "";
            string lower = text.ToLowerInvariant();
            int score = terms.Count(t => lower.Contains(t, StringComparison.Ordinal));
            if (score == 0)
            {
                continue;
            }
            int first = terms.Select(t => lower.IndexOf(t, StringComparison.Ordinal)).Where(p => p >= 0).Min();
            matches.Add((i, new Hit(covered[i]["id"]?.ToString() ?? "", covered[i]["role"]?.ToString() ?? "", Excerpt(text, first), score)));
        }
        return [.. matches.OrderByDescending(m => m.Hit.Score).ThenByDescending(m => m.Index).Take(take).Select(m => m.Hit)];
    }

    /// <summary>The text around <paramref name="at"/>, cut to <see cref="ExcerptChars"/> and marked where it was cut.</summary>
    internal static string Excerpt(string text, int at)
    {
        if (text.Length <= ExcerptChars)
        {
            return text.Trim();
        }
        int start = Math.Max(0, Math.Min(at - ExcerptChars / 3, text.Length - ExcerptChars));
        int length = Math.Min(ExcerptChars, text.Length - start);
        return (start > 0 ? "…" : "") + text.Substring(start, length).Trim() + (start + length < text.Length ? "…" : "");
    }
}
