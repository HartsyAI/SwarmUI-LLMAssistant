using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.Compaction;

/// <summary>A saved summary of the start of a conversation. It is a side record on the thread, not a node in the message tree, so
/// branching, editing and deleting are unaffected: a summary applies only while the messages it covers are still exactly the start of
/// the active path (<see cref="CoverHash"/>), and quietly stops applying when they are not.</summary>
/// <param name="Id">Identifies the record.</param>
/// <param name="UpToMessageId">The last message the summary covers.</param>
/// <param name="CoverHash">A fingerprint of every message from the start of the conversation through <paramref name="UpToMessageId"/>.</param>
/// <param name="Summary">The summary text.</param>
/// <param name="MessageCount">How many messages the summary stands in for.</param>
/// <param name="TokensBefore">The conversation's size when it was summarized, or 0 when unknown.</param>
/// <param name="Model">The model that wrote it.</param>
/// <param name="CreatedAt">When it was made (ISO 8601).</param>
/// <param name="TipMessageId">The newest message the chat had when the summary was made. A reply at or before it reported its size from before the
/// summary, so that figure no longer describes what is sent.</param>
public sealed record CompactionRecord(string Id, string UpToMessageId, string CoverHash, string Summary, int MessageCount, long TokensBefore, string Model, string CreatedAt,
    string TipMessageId = "", JObject WorkingMemoryUpdate = null)
{
    /// <summary>The JSON a thread stores in its <c>compactions</c> list.</summary>
    public JObject ToJson()
    {
        JObject json = new()
        {
            ["id"] = Id,
            ["upToMessageId"] = UpToMessageId,
            ["coverHash"] = CoverHash,
            ["summary"] = Summary,
            ["messageCount"] = MessageCount,
            ["tokensBefore"] = TokensBefore,
            ["model"] = Model,
            ["createdAt"] = CreatedAt,
            ["tipMessageId"] = TipMessageId,
        };
        if (WorkingMemoryUpdate is not null)
        {
            json["workingMemoryUpdate"] = WorkingMemoryUpdate.DeepClone() as JObject;
        }
        return json;
    }

    /// <summary>Reads <see cref="ToJson"/>'s form, or null when the entry is not a usable record.</summary>
    public static CompactionRecord FromJson(JToken json)
    {
        if (json is not JObject obj || string.IsNullOrEmpty(obj.Value<string>("upToMessageId")) || string.IsNullOrWhiteSpace(obj.Value<string>("summary")))
        {
            return null;
        }
        return new CompactionRecord(obj.Value<string>("id") ?? "", obj.Value<string>("upToMessageId"), obj.Value<string>("coverHash") ?? "",
            obj.Value<string>("summary"), obj.Value<int?>("messageCount") ?? 0, obj.Value<long?>("tokensBefore") ?? 0, obj.Value<string>("model") ?? "",
            obj.Value<string>("createdAt") ?? "", obj.Value<string>("tipMessageId") ?? "", obj["workingMemoryUpdate"] as JObject);
    }
}

/// <summary>What one compaction would do: summarize <see cref="ToSummarize"/> (after <see cref="Previous"/>'s summary, if any) and cover the
/// path through <see cref="AnchorIndex"/>.</summary>
/// <param name="AnchorIndex">Index in the active path of the last message the new summary covers.</param>
/// <param name="Previous">The summary that applies now, whose text the new one builds on, or null.</param>
/// <param name="ToSummarize">The messages after the previous summary, through the anchor.</param>
public sealed record CompactionPlan(int AnchorIndex, CompactionRecord Previous, List<JObject> ToSummarize);

/// <summary>The decisions of compaction as pure functions of a thread's active path: which saved summary applies, what to summarize next,
/// how big the conversation is, and what the model should be sent instead of the covered messages. Nothing here talks to a model or a
/// disk, so every rule is a unit test.</summary>
public static class CompactionPlanner
{
    /// <summary>How many of the newest messages a compaction leaves as they are, so the model keeps the live thread of the conversation.</summary>
    public const int KeepRecentMessages = 4;

    /// <summary>The shortest a tool result can be, in characters, and still be worth stubbing when the chat is pruned (a shorter one is kept whole).</summary>
    public const int PruneMinChars = 400;

    /// <summary>The share of the window at which a conversation is compacted on its own.</summary>
    public const double DefaultThreshold = 0.8;

    /// <summary>The label a summary message opens with; the model reads it as a note about the earlier conversation.</summary>
    public const string SummaryHeading = "[Summary of the earlier conversation, which was shortened to save space]";


    /// <summary>The share of the window that triggers compaction (<c>parameters.compactThreshold</c>), or <see cref="DefaultThreshold"/> when unset or out of range.</summary>
    public static double Threshold(JObject settings)
        => (settings?["parameters"] as JObject)?.Value<double?>("compactThreshold") is > 0 and <= 1 and double value ? value : DefaultThreshold;

    /// <summary>A fingerprint of <paramref name="messages"/> (their ids and texts, in order). Two paths share one only when their covered
    /// messages are the same and unedited.</summary>
    public static string Fingerprint(IEnumerable<JObject> messages)
    {
        StringBuilder sb = new();
        foreach (JObject message in messages)
        {
            sb.Append(message["id"]?.ToString()).Append('\n').Append(message["role"]?.ToString()).Append('\n').Append(message["content"]?.ToString()).Append('\u0001');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..24];
    }

    /// <summary>Every record stored on <paramref name="thread"/>, oldest first.</summary>
    public static List<CompactionRecord> Records(JObject thread)
        => thread?["compactions"] is JArray list ? [.. list.Select(CompactionRecord.FromJson).Where(r => r is not null)] : [];

    /// <summary>The summary that applies to <paramref name="path"/>: the newest record whose last covered message is on the path and whose
    /// covered messages still match. An older record can apply when a newer one does not (a branch made before the newer one). Null for none.</summary>
    public static CompactionRecord FindActive(JObject thread, List<JObject> path)
    {
        List<CompactionRecord> records = Records(thread);
        for (int i = records.Count - 1; i >= 0; i--)
        {
            int index = IndexOf(path, records[i].UpToMessageId);
            if (index >= 0 && Fingerprint(path.Take(index + 1)) == records[i].CoverHash)
            {
                return records[i];
            }
        }
        return null;
    }

    /// <summary>The position of the message with <paramref name="messageId"/> in <paramref name="path"/>, or -1.</summary>
    public static int IndexOf(List<JObject> path, string messageId)
        => string.IsNullOrEmpty(messageId) ? -1 : path.FindIndex(m => m["id"]?.ToString() == messageId);

    /// <summary>What to compact next, or null when there is nothing worth compacting: the path is too short to leave
    /// <paramref name="keepRecent"/> messages alone, or the summary that applies already covers all that could be. The cut falls just before
    /// a user message where one is near, so the kept messages open on a question rather than in the middle of an answer.</summary>
    public static CompactionPlan Plan(List<JObject> path, CompactionRecord active, int keepRecent = KeepRecentMessages)
    {
        int previousIndex = active is null ? -1 : IndexOf(path, active.UpToMessageId);
        int anchor = path.Count - 1 - Math.Max(1, keepRecent);
        while (anchor > previousIndex && anchor + 1 < path.Count && path[anchor + 1]["role"]?.ToString() != "user")
        {
            anchor--;
        }
        if (anchor <= previousIndex || anchor < 0)
        {
            // No user turn to cut before inside the room there is: fall back to the plain cut.
            anchor = path.Count - 1 - Math.Max(1, keepRecent);
        }
        if (anchor <= previousIndex || anchor < 0)
        {
            return null;
        }
        return new CompactionPlan(anchor, previousIndex >= 0 ? active : null, path.Skip(previousIndex + 1).Take(anchor - previousIndex).ToList());
    }

    /// <summary>The conversation <paramref name="path"/> with the messages <paramref name="active"/> covers replaced by the summary, flagged
    /// <c>compaction</c>. When the next message is the user's, the summary opens that message, because some chat templates (several local models')
    /// refuse two user messages in a row; otherwise it is a user message of its own, which the reply that follows keeps alternating. The path is
    /// returned unchanged when no summary applies.</summary>
    public static List<JObject> Apply(List<JObject> path, CompactionRecord active)
    {
        int index = active is null ? -1 : IndexOf(path, active.UpToMessageId);
        if (index < 0)
        {
            return path;
        }
        List<JObject> kept = [.. path.Skip(index + 1)];
        if (kept.Count > 0 && kept[0]["role"]?.ToString() == "user")
        {
            JObject merged = (JObject)kept[0].DeepClone();
            merged["content"] = SummaryText(active.Summary) + "\n\n" + (kept[0]["content"]?.ToString() ?? "");
            merged["compaction"] = true;
            kept[0] = merged;
            return kept;
        }
        List<JObject> applied = [new JObject { ["id"] = active.Id, ["role"] = "user", ["content"] = SummaryText(active.Summary), ["compaction"] = true }];
        applied.AddRange(kept);
        return applied;
    }

    /// <summary>The text the model reads in place of the covered messages.</summary>
    public static string SummaryText(string summary) => $"{SummaryHeading}\n\n{summary}";

    /// <summary>How many tokens the conversation holds now, and whether that is a count the model reported (<c>true</c>) or an estimate.
    /// The newest reply after the summary that carries <c>meta.usage</c> is the best figure: what it was sent plus what it wrote, with the
    /// messages after it estimated. Without one, everything that would be sent is estimated, <paramref name="systemPromptTokens"/> (what goes ahead of the conversation: the instructions and the tools' definitions) included. Attached documents' text is counted too, up to
    /// <paramref name="documentBudget"/> quarter-tokens (the most a request carries, however many files there are); those on summarized messages are still sent, so they still count.</summary>
    public static (long Tokens, bool Reported) EstimateContext(List<JObject> path, CompactionRecord active, int systemPromptTokens = 0, int documentBudget = int.MaxValue,
        double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar, int pruneIndex = -1, int pruneTipIndex = -1, bool useReported = true,
        int toolReplayChars = ToolConstants.MaxReplayedResultTextChars)
    {
        int anchor = active is null ? -1 : IndexOf(path, active.UpToMessageId);
        // A reply from before the summary was made, or before the stubs were, reported a size that included what has since been replaced.
        int staleThrough = Math.Max(Math.Max(anchor, active is null ? -1 : IndexOf(path, active.TipMessageId)), pruneTipIndex);
        for (int i = path.Count - 1; useReported && i > staleThrough; i--)
        {
            long reported = path[i]["meta"]?["usage"]?.Value<long?>("contextTokens") ?? 0;
            if (reported > 0)
            {
                // A later edit to the reported prefix changes its size. Older reports may also be stale, so recount the path.
                if (path.Take(i + 1).Any(m => m["editedAt"] is JToken edit &&
                    (!DateTimeOffset.TryParse(edit.ToString(), out DateTimeOffset edited) ||
                     !DateTimeOffset.TryParse(path[i]["timestamp"]?.ToString(), out DateTimeOffset measured) || edited >= measured)))
                {
                    break;
                }
                // The reported size already holds the documents sent up to that reply: only what later ones add to the (bounded) total is new.
                return (reported + Pruned(path, pruneIndex).Skip(i + 1).Sum(m => (long)EstimateReplayedMessage(m, toolReplayChars, tokensPerChar)) + EstimateDocuments(path, documentBudget) - EstimateDocuments(path.Take(i + 1), documentBudget), true);
            }
        }
        long total = systemPromptTokens + (active is null ? 0 : Tokens(SummaryText(active.Summary), tokensPerChar));
        List<JObject> sent = Pruned(path, pruneIndex);
        return (total + sent.Skip(anchor + 1).Sum(m => (long)EstimateReplayedMessage(m, toolReplayChars, tokensPerChar)) + EstimateDocuments(path, documentBudget), false);
    }

    /// <summary>The path position of the chat's prune watermark (<c>pruneThrough</c>): every message at or before it has its old tool results stubbed in
    /// what a request carries. -1 when there is none, or when the message it names is not on this path (another branch).</summary>
    public static int PruneIndex(JObject thread, List<JObject> path) => IndexOf(path, thread?["pruneThrough"]?.ToString());

    /// <summary>The path position of the newest message the chat had when its watermark was moved (<c>pruneTip</c>). A reply at or before it reported its
    /// size from before the stubs, so that figure no longer describes what is sent. -1 when unknown.</summary>
    public static int PruneTipIndex(JObject thread, List<JObject> path) => IndexOf(path, thread?["pruneTip"]?.ToString());

    /// <summary>The path with the tool results of the messages through <paramref name="pruneIndex"/> replaced by one-line stubs, which name the tool and how
    /// much it returned, so the model knows to run it again if it needs the text. Only results long enough to be worth a stub are replaced
    /// (<see cref="PruneMinChars"/>). The messages are copies: the saved chat is not changed. A negative <paramref name="pruneIndex"/> returns the path as it is.</summary>
    public static List<JObject> Pruned(List<JObject> path, int pruneIndex)
    {
        if (pruneIndex < 0)
        {
            return path;
        }
        List<JObject> result = [];
        for (int i = 0; i < path.Count; i++)
        {
            JObject message = path[i];
            if (i > pruneIndex || !IsStubbed(message))
            {
                result.Add(message);
                continue;
            }
            JObject copy = (JObject)message.DeepClone();
            foreach (JObject call in (copy["toolCalls"] as JArray).OfType<JObject>())
            {
                if (call["result"] is not { Type: not JTokenType.Null } || ExtendedLLMInput.ReplayedResultChars(call) <= PruneMinChars)
                {
                    continue;
                }
                // The stub states the result's real size, which is more than the replay carries: the exact text the model was shown when it was saved
                // (<c>resultText</c>), else the serialized result. It is read before the copy drops <c>resultText</c>.
                int shown = call[Services.ToolTurnRunner.ToolResultTextKey] is JValue { Type: JTokenType.String } exact ? exact.ToString().Length : RawResultChars(call);
                call.Remove(Services.ToolTurnRunner.ToolResultTextKey);
                call["result"] = $"[Result of {call["name"]} removed to save room ({shown:N0} characters). Run the tool again if you need it.]";
            }
            result.Add(copy);
        }
        return result;
    }

    /// <summary>The characters a call's result holds as it was saved, before any replay cut.</summary>
    private static int RawResultChars(JObject call)
        => call["result"] is { Type: not JTokenType.Null } result
            ? result.Type == JTokenType.String ? result.ToString().Length : result.ToString(Newtonsoft.Json.Formatting.None).Length
            : 0;

    /// <summary>Whether any tool result of <paramref name="message"/> is long enough to be stubbed when its messages are pruned.</summary>
    internal static bool IsStubbed(JObject message)
        => message["toolCalls"] is JArray calls && calls.OfType<JObject>().Any(c => c["result"] is { Type: not JTokenType.Null } && ExtendedLLMInput.ReplayedResultChars(c) > PruneMinChars);

    /// <summary>An estimate of the tokens the documents on these messages add to a request.</summary>
    private static long EstimateDocuments(IEnumerable<JObject> messages, int documentBudget)
        => (Math.Min(messages.Sum(ChatDocuments.ReferencedCost), Math.Max(0, documentBudget)) + 3) / 4;

    /// <summary>An estimate of the tokens of one saved message as a later request carries it: its text and its calls, with each call's result replayed
    /// as <see cref="ExtendedLLMInput.ReplayedResultText"/> replays it under the profile's cap (<paramref name="toolReplayChars"/>). This is what summarizing the message takes out of a request.</summary>
    public static int EstimateReplayedMessage(JObject message, int toolReplayChars = ToolConstants.MaxReplayedResultTextChars, double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar)
    {
        long chars = message["content"]?.ToString().Length ?? 0;
        foreach (JObject call in (message["toolCalls"] as JArray)?.OfType<JObject>() ?? [])
        {
            chars += call.Properties().Where(p => p.Name is not ("result" or "resultText")).Sum(p => p.Value.ToString(Newtonsoft.Json.Formatting.None).Length);
            chars += ExtendedLLMInput.ReplayedResultChars(call, toolReplayChars);
        }
        return (int)Math.Ceiling(chars * tokensPerChar);
    }

    /// <summary>An estimate of one saved message's tokens: its text, plus the calls it made and what they returned, as a later request replays them.</summary>
    public static int EstimateMessage(JObject message, double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar)
    {
        int chars = message["content"]?.ToString().Length ?? 0;
        if (message["toolCalls"] is JArray calls)
        {
            foreach (JObject call in calls.OfType<JObject>())
            {
                chars += call.Properties().Where(p => p.Name is not ("result" or "resultText")).Sum(p => p.Value.ToString(Newtonsoft.Json.Formatting.None).Length);
                chars += ExtendedLLMInput.ReplayedResultChars(call);
            }
        }
        return (int)Math.Ceiling(chars * tokensPerChar);
    }

    /// <summary>The tokens a text takes at <paramref name="tokensPerChar"/>.</summary>
    public static long Tokens(string text, double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar)
        => string.IsNullOrEmpty(text) ? 0 : (long)Math.Ceiling(text.Length * tokensPerChar);

    /// <summary>Whether a conversation of <paramref name="contextTokens"/> in a window of <paramref name="window"/> is due for compaction.
    /// An unknown window (0) is never due, and nor is a threshold outside (0, 1].</summary>
    public static bool IsDue(long contextTokens, int window, double threshold)
        => window > 0 && threshold is > 0 and <= 1 && contextTokens >= window * threshold;

    /// <summary>The default transcript limits used when no explicit working context window is configured.</summary>
    internal const int TranscriptMessageChars = 6000, TranscriptToolArgsChars = 300;

    /// <summary>Whether the default transcript would omit part of a message or a tool call's arguments.</summary>
    internal static bool TranscriptWouldClip(IEnumerable<JObject> messages)
        => messages.Any(message => (message["content"]?.ToString().Length ?? 0) > TranscriptMessageChars
            || (message["toolCalls"] as JArray)?.OfType<JObject>().Any(call =>
                (call["arguments"]?.ToString(Newtonsoft.Json.Formatting.None).Length ?? 0) > TranscriptToolArgsChars) == true);

    /// <summary>The text of <paramref name="messages"/> for the summarizer to read: role, text, and one line per tool call, each message cut to
    /// <paramref name="perMessageChars"/> characters and tool arguments to <paramref name="perToolArgsChars"/> characters.</summary>
    public static string BuildTranscript(IEnumerable<JObject> messages, int perMessageChars = TranscriptMessageChars, int perToolArgsChars = TranscriptToolArgsChars)
    {
        StringBuilder sb = new();
        foreach (JObject message in messages)
        {
            string role = message["role"]?.ToString() == "assistant" ? "Assistant" : "User";
            sb.Append(role).Append(": ").AppendLine(Clip(message["content"]?.ToString() ?? "", perMessageChars));
            if (message["toolCalls"] is JArray calls)
            {
                foreach (JObject call in calls.OfType<JObject>())
                {
                    string outcome = call["result"]?["success"]?.Value<bool?>() == false ? "failed" : "ok";
                    sb.Append("  [tool ").Append(call["name"]).Append(' ').Append(Clip(call["arguments"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "", perToolArgsChars)).Append(" -> ").Append(outcome).AppendLine("]");
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>The prompt that asks the summarizer for the new summary: the previous summary (if any), then the messages to fold in.
    /// When <paramref name="preserveFullText"/> is true, do not clip message text or tool arguments.</summary>
    public static string BuildPrompt(CompactionPlan plan, string extraInstructions = null, bool preserveFullText = false)
    {
        StringBuilder sb = new();
        if (plan.Previous is not null)
        {
            sb.AppendLine("Summary so far:").AppendLine(plan.Previous.Summary).AppendLine();
            sb.AppendLine("Newer messages to fold into it:");
        }
        else
        {
            sb.AppendLine("Conversation to summarize:");
        }
        sb.AppendLine(BuildTranscript(plan.ToSummarize, preserveFullText ? int.MaxValue : TranscriptMessageChars, preserveFullText ? int.MaxValue : TranscriptToolArgsChars));
        if (!string.IsNullOrWhiteSpace(extraInstructions))
        {
            sb.AppendLine().Append("Also: ").AppendLine(extraInstructions.Trim());
        }
        return sb.ToString();
    }

    /// <summary>The headings a summary is written under, in order. A checker and a reader both rely on them, so the summarizer is told them exactly.</summary>
    public static readonly string[] SummaryHeadings = ["Goal", "Decisions", "Done", "Open", "Files", "Errors and fixes", "Preferences"];

    /// <summary>What the summarizer is told to be: a structured summary under <see cref="SummaryHeadings"/>, then the working-memory update (see <see cref="WorkingMemory.SplitUpdate"/>).</summary>
    public const string SummarizerSystemPrompt =
        "You shorten a conversation so it can continue in less space. Write a summary that the assistant will read in place of the messages. "
        + "Write it under these headings, in this order: Goal, Decisions, Done, Open, Files, Errors and fixes, Preferences. Under each heading write short, concrete bullet points, or \"None\". "
        + "Keep exact names and identifiers supplied by the user, together with what they refer to. Use the latest correction and mark superseded names as former if needed. "
        + "Name files, tasks still open and errors still unresolved exactly as they were written, so nothing is lost. Write in the third person, with no preamble and no closing remarks. Do not answer or continue the conversation. "
        + "Then, on its own last line, write " + WorkingMemory.UpdateMarker + " followed by one JSON object with the keys goal (a string: the user's overall goal, or empty to keep the current one), "
        + "and constraints, decisions, errors and preferences (arrays of short strings) for what the rest of the work must still remember. Write {} when there is nothing to add.";

    /// <summary>Return the continuity guidance for a roleplay summary while keeping the standard headings and memory-update contract.</summary>
    public static string SummaryPrompt(bool roleplay) => roleplay
        ? SummarizerSystemPrompt + " For a roleplay, use these headings to preserve scene continuity: identify characters, their relationships and locations; track possessions and whether they changed hands; record confirmed events and unresolved questions. Label character claims, theories and disputed details as such, not established fact. Preserve the user character's choices and boundaries without inventing their thoughts, speech or actions. "
            + "Include only details established in the conversation or earlier summary, and let later corrections supersede earlier statements. Leave unspecified locations, conditions, purposes and other details unspecified; do not infer a goal or condition from an object's presence. Keep retracted theories labeled as retracted, and respect the user's exclusions. Apply these rules to the working-memory update too; use None or an empty value when a detail is unknown."
        : SummarizerSystemPrompt;

    /// <summary>The text cut to <paramref name="max"/> characters, with a marker when something was dropped.</summary>
    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + " …[cut]";
}
