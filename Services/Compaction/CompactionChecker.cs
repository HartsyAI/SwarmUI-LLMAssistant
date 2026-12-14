using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Compaction;

/// <summary>Checks a new summary against what the chat still owes: every open task on the task list and every file the code tools changed must still be named in it.
/// Working memory carries those two lists whole, so a summary that drops one does not lose it for the model; the check makes the summarizer say it anyway, once
/// more, with the gaps listed (see <see cref="RetryInstruction"/>). Pure: it reads text only.</summary>
public static class CompactionChecker
{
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
