using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Compaction;

/// <summary>Checks a new summary against what the chat still owes: every open task on the task list and every file the code tools changed must still be named in it.
/// Working memory carries those two lists whole, so a summary that drops one does not lose it for the model; the check makes the summarizer say it anyway, once
/// more, with the gaps listed (see <see cref="RetryInstruction"/>). Pure: it reads text only.</summary>
public static class CompactionChecker
{
    /// <summary>Short original statements can supply exact quantities and identifiers a model paraphrased away.
    /// Quote only covered user text, newest messages first. Never expand the estimated summary budget.</summary>
    internal static string WithExcerpts(string summary, IReadOnlyList<JObject> covered, int maxTokens, double ratio, string previous = null, IReadOnlyList<JObject> path = null)
    {
        const string heading = "\n\nEarlier user excerpts (details may have changed)";
        int remaining = Math.Min(384, (int)Math.Floor(maxTokens / ratio) - summary.Length) - heading.Length;
        List<string> quotes = [];
        HashSet<string> known = References.Matches(summary).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        for (int i = covered.Count - 1; i >= 0 && remaining > 8; i--)
        {
            JObject message = covered[i];
            if (message["role"]?.ToString() != "user" || message["content"]?.Type != JTokenType.String)
            {
                continue;
            }
            string text = message["content"].ToString();
            if (text.Length < 512 && !Ticket.IsMatch(text))
            {
                continue;
            }
            int start = 0;
            int insertion = 0;
            foreach (ValueMatch boundary in SentenceEnd.EnumerateMatches(text))
            {
                if (remaining < 11)
                {
                    break;
                }
                int end = boundary.Index + boundary.Length;
                ReadOnlySpan<char> sentence = text.AsSpan(start, end - start).Trim();
                start = end;
                if (sentence.Length is < 8 or > 160 || sentence.Length + 3 > remaining)
                {
                    continue;
                }
                string line = sentence.ToString();
                if (quotes.Contains(line) || !References.Matches(line).Any(m => !known.Contains(m.Value)))
                {
                    continue;
                }
                quotes.Insert(insertion++, line);
                remaining -= line.Length + 3;
            }
        }
        // Carry only prior quoted lines still present verbatim in an original user message on this branch.
        // Never resurrect omitted content from the entire covered history.
        int marker = previous?.LastIndexOf(heading.TrimStart(), StringComparison.Ordinal) ?? -1;
        if (marker >= 0 && path is not null && remaining >= 11)
        {
            string tail = previous[(marker + heading.TrimStart().Length)..];
            if (tail.Length <= 384)
            {
                foreach (string row in tail.Split('\n'))
                {
                    if (!row.StartsWith("> ", StringComparison.Ordinal) || row.Length is < 10 or > 162 || row.Length + 1 > remaining)
                    {
                        continue;
                    }
                    string line = row[2..];
                    if (!quotes.Contains(line) && References.Matches(line).Any(m => !known.Contains(m.Value))
                        && path.Any(m => m.Value<string>("role") == "user" && m["content"]?.Type == JTokenType.String
                            && m.Value<string>("content").Contains(line, StringComparison.Ordinal)))
                    {
                        quotes.Add(line);
                        remaining -= row.Length + 1;
                    }
                }
            }
        }
        if (quotes.Count == 0)
        {
            return summary;
        }
        string prefix = IsPlaceholder(summary) ? heading.TrimStart() : summary + heading;
        return prefix + "\n> " + string.Join("\n> ", quotes);
    }

    /// <summary>Small models sometimes return only the placeholder requested for empty sections.</summary>
    internal static bool IsPlaceholder(string summary) => summary.Trim().Equals("None", StringComparison.OrdinalIgnoreCase);

    /// <summary>Short turns often contain a case or project number that must survive a paraphrase.</summary>
    private static readonly Regex Ticket = new(@"\b[A-Z]{3,}-[0-9]{2,}\b", RegexOptions.CultureInvariant);

    /// <summary>Keep decimal points and dots inside a filename intact.</summary>
    private static readonly Regex SentenceEnd = new(@"[\r\n]|[.!?](?=\s)|\z", RegexOptions.CultureInvariant);

    /// <summary>Amounts, dates and distinctive uppercase identifiers, without promoting every single digit or pronoun.</summary>
    private static readonly Regex References = new(@"\b(?:\d{2,}(?:[.,]\d+)?|[A-Z]{3,}[A-Z0-9_-]*)\b", RegexOptions.CultureInvariant);

    /// <summary>The share of a task's longer words a summary must contain for the task to count as named, when the task is not quoted in full.</summary>
    public const double TaskWordShare = 0.6;

    /// <summary>The open tasks and touched files that <paramref name="summary"/> does not name, each as "task: ..." or "file: ...". Empty when it names them all.</summary>
    public static List<string> Gaps(string summary, IEnumerable<JObject> openTasks, IEnumerable<string> touchedFiles)
    {
        List<string> gaps = [];
        foreach (JObject task in openTasks ?? [])
        {
            string content = task["content"]?.ToString() ?? "";
            if (content.Trim().Length > 0 && !NamesTask(summary, content))
            {
                gaps.Add($"task: {content.Trim()}");
            }
        }
        foreach (string file in (touchedFiles ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!NamesFile(summary, file))
            {
                gaps.Add($"file: {file}");
            }
        }
        return gaps;
    }

    /// <summary>Whether <paramref name="summary"/> names the task: it quotes the task's text, or contains at least <see cref="TaskWordShare"/> of the task's longer words.</summary>
    public static bool NamesTask(string summary, string task)
    {
        string text = Squash(summary);
        string quoted = Squash(task);
        if (quoted.Length == 0 || text.Contains(quoted, StringComparison.Ordinal))
        {
            return true;
        }
        HashSet<string> words = [.. Words(summary)];
        List<string> wanted = [.. Words(task).Where(w => w.Length >= 4).Distinct()];
        return wanted.Count > 0 && wanted.Count(words.Contains) >= wanted.Count * TaskWordShare;
    }

    /// <summary>Whether <paramref name="summary"/> names the file, by its path as the chat has it or by its name alone.</summary>
    public static bool NamesFile(string summary, string path)
    {
        string text = Squash(summary).Replace('\\', '/');
        string full = Squash(path).Replace('\\', '/');
        if (full.Length == 0)
        {
            return true;
        }
        string name = full[(full.LastIndexOf('/') + 1)..];
        return text.Contains(full, StringComparison.Ordinal) || text.Contains(name, StringComparison.Ordinal);
    }

    /// <summary>The instruction that asks the summarizer once more, naming what it left out.</summary>
    public static string RetryInstruction(IEnumerable<string> gaps)
        => "The summary left out things that are still open or were changed. Name each of these, exactly as written, in its Open or Files section: "
           + string.Join("; ", gaps) + ".";

    private static string Squash(string text) => Regex.Replace((text ?? "").Trim(), @"\s+", " ").ToLowerInvariant();

    private static IEnumerable<string> Words(string text)
        => Regex.Matches((text ?? "").ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value);
}
