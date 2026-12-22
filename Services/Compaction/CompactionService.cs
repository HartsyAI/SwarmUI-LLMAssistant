using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services.Compaction;

/// <summary>Shortens a long conversation: asks a model to summarize the start of the active branch, and saves the summary on the thread
/// (<see cref="CompactionRecord"/>). The decisions live in <see cref="CompactionPlanner"/>; this adds the model call and the save.</summary>
public static class CompactionService
{
    /// <summary>The token cap for a summary. A summary that needs more than this is not short enough to be worth sending.</summary>
    public const int SummaryMaxTokens = 1500;

    /// <summary>The temperature for a summary: low, so it stays faithful to what was said.</summary>
    public const double SummaryTemperature = 0.3;

    /// <summary>Threads being compacted now, so two requests (an auto-compaction and a <c>/compact</c>) cannot summarize the same chat at once.</summary>
    private static readonly HashSet<string> Running = [];

    /// <summary>Runs the summarizer for a request; replaced in tests.</summary>
    public delegate Task<LLMGenerateResult> Summarizer(ExtendedLLMInput input, CancellationToken ct);

    /// <summary>Compacts the thread's active branch and saves the summary. Returns the new record, or null when there is nothing worth compacting
    /// (a short conversation, or one already compacted as far as it can be). Throws when the model fails or writes nothing, and when the
    /// thread is already being compacted, so the caller can report it; the thread is not changed in that case.</summary>
    public static async Task<CompactionRecord> CompactAsync(Session session, string threadId, string model, string extraInstructions, CancellationToken ct,
        Summarizer summarize = null)
    {
        string key = $"{session.User.UserID}|{threadId}";
        lock (Running)
        {
            if (!Running.Add(key))
            {
                throw new SwarmReadableErrorException("This chat is already being compacted.");
            }
        }
        try
        {
            JObject thread = ThreadStorageService.GetThread(session.User, threadId) ?? throw new SwarmReadableErrorException($"Chat '{threadId}' not found.");
            (CompactionRecord record, JObject update) = await SummarizeWithUpdateAsync(thread, session, model, extraInstructions, ct, summarize);
            if (record is not null)
            {
                // The summarizer's working-memory update stays on its own record: it applies only while that record's covered messages do (see
                // WorkingMemoryService.Get), so an edit or branch that drops them drops the notes they gave too.
                record = update is null ? record : record with { WorkingMemoryUpdate = update };
                ThreadStorageService.AddCompaction(session.User, threadId, record.ToJson());
            }
            return record;
        }
        finally
        {
            lock (Running)
            {
                Running.Remove(key);
            }
        }
    }

    /// <summary>Plans a compaction of <paramref name="thread"/>'s active branch and has the model write the summary, without saving it.
    /// Null when there is nothing to compact.</summary>
    public static async Task<CompactionRecord> SummarizeAsync(JObject thread, Session session, string model, string extraInstructions, CancellationToken ct,
        Summarizer summarize = null)
        => (await SummarizeWithUpdateAsync(thread, session, model, extraInstructions, ct, summarize)).Record;

    /// <summary>The summary and the working-memory update (null when the model gave none) for the next compaction of <paramref name="thread"/>; neither is saved.
    /// A summary that does not name every open task and every touched file is asked for once more, with the gaps listed (see <see cref="CompactionChecker"/>). The second
    /// summary is kept even when it still leaves some out: working memory carries the task list and the touched files whole, so the model still has them.</summary>
    public static async Task<(CompactionRecord Record, JObject Update)> SummarizeWithUpdateAsync(JObject thread, Session session, string model, string extraInstructions,
        CancellationToken ct, Summarizer summarize = null)
    {
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord active = CompactionPlanner.FindActive(thread, path);
        // The chat's model and its user's settings decide the profile. With no user (a bare summary, as in a test) only the defaults and the chat's own override apply.
        JObject profileSettings = session?.User is null ? new JObject() : SettingsService.GetMergedSettings(session.User);
        ModelContextProfile profile = ContextProfileService.Resolve(model, profileSettings, thread);
        CompactionPlan plan = CompactionPlanner.Plan(path, active, profile.KeepRecentMessages);
        if (plan is null)
        {
            return (null, null);
        }
        List<JObject> openTasks = WorkingMemoryService.OpenTasks(thread);
        List<string> touchedFiles = WorkingMemoryService.TouchedFiles(session?.User, thread);
        string summary = null;
        JObject update = null;
        string extra = extraInstructions;
        for (int attempt = 0; ; attempt++)
        {
            ExtendedLLMInput input = ExtendedLLMInput.Create(CompactionPlanner.BuildPrompt(plan, extra), CompactionPlanner.SummarizerSystemPrompt, model);
            input.MaxTokens = profile.SummaryMaxTokens;
            input.Temperature = SummaryTemperature;
            if (ContextProfileService.HasWorkingWindow(model, profileSettings, thread))
            {
                double ratio = TokenCalibrationService.RatioFor(session?.User, model);
                if (!SummaryFitsWindow(profile.ContextWindow, input.SentChars(), ratio, input.MaxTokens))
                {
                    throw new InvalidOperationException("The conversation to summarize and summary reply exceed the working context window. Increase the window, reduce Summary Max Tokens, or shorten the conversation manually.");
                }
            }
            input.RequestSession = session;
            // No conversation id: the summarizer's prompt is not the chat's, and must not evict the chat's prefix cache.
            input.ConversationId = null;
            LLMGenerateResult result = await (summarize ?? LLMDispatcher.GenerateDetailed)(input, ct);
            string candidate = WorkingMemory.SplitUpdate(result?.Response, out JObject candidateUpdate);
            if (attempt > 0 && string.IsNullOrWhiteSpace(candidate))
            {
                // The optional gap check must not discard a usable first answer.
                break;
            }
            summary = candidate;
            update = candidateUpdate ?? update;
            if (string.IsNullOrWhiteSpace(summary))
            {
                throw new SwarmReadableErrorException("The model did not write a summary, so the chat was left as it is."
                    + (result?.FinishReason == LLMGenerateResult.Length ? " It ran out of tokens first; try a model that thinks less." : ""));
            }
            List<string> gaps = CompactionChecker.Gaps(summary, openTasks, touchedFiles);
            if (gaps.Count == 0 || attempt >= 1)
            {
                break;
            }
            extra = string.IsNullOrWhiteSpace(extraInstructions) ? CompactionChecker.RetryInstruction(gaps) : $"{extraInstructions.Trim()} {CompactionChecker.RetryInstruction(gaps)}";
        }
        // Attached documents count as far as a request would carry them.
        int documentBudget = int.MaxValue;
        if (ChatDocuments.ThreadHasDocuments(thread))
        {
            JObject settings = SettingsService.GetMergedSettings(session.User);
            documentBudget = DocumentCaps.From(settings).Budget(ContextWindowService.Resolve(await LLMModelLookup.GetByIdAsync(model, session), settings));
        }
        (long before, _) = CompactionPlanner.EstimateContext(path, active, documentBudget: documentBudget);
        CompactionRecord record = new(Guid.NewGuid().ToString("N"), path[plan.AnchorIndex]["id"]?.ToString(), CompactionPlanner.Fingerprint(path.Take(plan.AnchorIndex + 1)),
            summary, plan.AnchorIndex + 1, before, model ?? "", DateTime.UtcNow.ToString("o"), path[^1]["id"]?.ToString() ?? "");
        return (record, update);
    }

    internal static bool SummaryFitsWindow(int window, long sentChars, double ratio, int outputTokens)
        => window <= 0 || ContextBudget.FixedFits(window, (long)Math.Ceiling(sentChars * ratio) + outputTokens);
}
