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

    /// <summary>Match the assistant selection used for an ordinary chat, including an empty stored id.</summary>
    internal static bool SummaryUsesRoleplay(JObject thread, User user, JObject settings)
    {
        string assistantId = thread["assistantId"]?.ToString();
        if (string.IsNullOrEmpty(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(settings, user);
        }
        return thread["mode"]?.ToString() != "code" && AssistantResolver.Resolve(assistantId, user, settings).Roleplay;
    }

    /// <summary>Runs the summarizer for a request; replaced in tests.</summary>
    public delegate Task<LLMGenerateResult> Summarizer(ExtendedLLMInput input, CancellationToken ct);

    /// <summary>Compacts the thread's active branch and saves the summary. Returns the new record, or null when there is nothing worth compacting
    /// (a short conversation, or one already compacted as far as it can be). Throws when the model fails or writes nothing, and when the
    /// thread is already being compacted, so the caller can report it; the thread is not changed in that case.</summary>
    public static async Task<CompactionRecord> CompactAsync(Session session, string threadId, string model, string extraInstructions, CancellationToken ct,
        Summarizer summarize = null, LLMModelInfo modelInfo = null)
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
            (CompactionRecord record, JObject update) = await SummarizeWithUpdateAsync(thread, session, model, extraInstructions, ct, summarize, modelInfo);
            ct.ThrowIfCancellationRequested();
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
        CancellationToken ct, Summarizer summarize = null, LLMModelInfo modelInfo = null)
    {
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord active = CompactionPlanner.FindActive(thread, path);
        // The chat's model and its user's settings decide the profile. With no user (a bare summary, as in a test) only the defaults and the chat's own override apply.
        JObject profileSettings = session?.User is null ? new JObject() : SettingsService.GetMergedSettings(session.User);
        ModelContextProfile profile = ContextProfileService.Resolve(model, profileSettings, thread);
        bool roleplay = session?.User is not null && SummaryUsesRoleplay(thread, session.User, profileSettings);
        string summarizerPrompt = CompactionPlanner.SummaryPrompt(roleplay);
        CompactionPlan plan = CompactionPlanner.Plan(path, active, profile.KeepRecentMessages);
        if (plan is null)
        {
            return (null, null);
        }
        List<JObject> openTasks = WorkingMemoryService.OpenTasks(thread);
        List<string> touchedFiles = WorkingMemoryService.TouchedFiles(session?.User, thread);
        string summary = null;
        JObject update = null;
        bool bounded = ContextProfileService.HasWorkingWindow(model, profileSettings, thread);
        // An automatic summary must also fit the measured cache. Chunk the transcript using the same
        // checks as an explicit working window, without writing the temporary budget into the profile.
        int target = ContextWindowService.ResidentTarget(modelInfo, profileSettings, profile, path);
        if (!bounded && target <= profile.SummaryMaxTokens && CompactionPlanner.TranscriptWouldClip(plan.ToSummarize))
        {
            modelInfo ??= session is null ? null : await LLMModelLookup.GetByIdAsync(model, session);
            target = ContextWindowService.Resolve(modelInfo, profileSettings, thread);
        }
        if (!bounded && target > profile.SummaryMaxTokens)
        {
            profile = profile with { ContextWindow = target };
            bounded = true;
        }
        if (!bounded && CompactionPlanner.TranscriptWouldClip(plan.ToSummarize))
        {
            throw new SwarmReadableErrorException("A message or tool argument is too long to summarize safely. Set a working context window for this model or shorten the message, then try again.");
        }
        double ratio = bounded ? TokenCalibrationService.RatioFor(session?.User, model) : 0;
        CompactionRecord previous = plan.Previous;
        JObject earlierNotes = roleplay ? WorkingMemoryService.Generated(thread) : null;
        int offset = 0;
        while (offset < plan.ToSummarize.Count)
        {
            ct.ThrowIfCancellationRequested();
            // Select a contiguous prefix. Intermediate boundaries leave the next user turn together;
            // a single exceptionally large turn fails safely rather than claiming unprocessed coverage.
            CompactionPlan chunk = bounded ? null : plan;
            for (int count = 1; bounded && count <= plan.ToSummarize.Count - offset; count++)
            {
                int end = offset + count;
                if (end < plan.ToSummarize.Count && plan.ToSummarize[end]["role"]?.ToString() != "user")
                {
                    continue;
                }
                CompactionPlan candidate = new(plan.AnchorIndex - plan.ToSummarize.Count + end, previous, plan.ToSummarize.Skip(offset).Take(count).ToList());
                ExtendedLLMInput probe = ExtendedLLMInput.Create(CompactionPlanner.BuildPrompt(candidate, extraInstructions, preserveFullText: true), summarizerPrompt, model);
                if (bounded && !SummaryFitsWindow(profile.ContextWindow, probe.SentChars(), ratio, profile.SummaryMaxTokens))
                {
                    break;
                }
                chunk = candidate;
            }
            if (chunk is null)
            {
                throw new InvalidOperationException("The conversation to summarize and summary reply exceed the working context window. Increase the window, reduce Summary Max Tokens, or shorten the conversation manually.");
            }
            string extra = extraInstructions;
            string chunkSummary = null;
            JObject chunkUpdate = null;
            string[] shown = [];
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                ExtendedLLMInput original = ExtendedLLMInput.Create(CompactionPlanner.BuildPrompt(chunk, extra, preserveFullText: bounded), summarizerPrompt, model);
                (ExtendedLLMInput input, string[] offered) = WithEarlierDecisions(original, earlierNotes, profile, ratio);
                input.MaxTokens = profile.SummaryMaxTokens;
                input.Temperature = SummaryTemperature;
                input.EnableThinking = false;
                if (bounded && !SummaryFitsWindow(profile.ContextWindow, input.SentChars(), ratio, input.MaxTokens))
                {
                    // The optional gap-check retry may not fit even when the first prompt did.
                    if (attempt > 0 && !string.IsNullOrWhiteSpace(chunkSummary))
                    {
                        break;
                    }
                    throw new InvalidOperationException("The conversation to summarize and summary reply exceed the working context window. Increase the window, reduce Summary Max Tokens, or shorten the conversation manually.");
                }
                input.RequestSession = session;
                input.ConversationId = null;
                LLMGenerateResult result = await (summarize ?? LLMDispatcher.GenerateDetailed)(input, ct);
                ct.ThrowIfCancellationRequested();
                if (result?.FinishReason == LLMGenerateResult.Length)
                {
                    // A cut-off answer is not safe to use as a rolling summary or mark as covering messages.
                    // A failed optional retry leaves its already-complete first answer intact.
                    if (attempt > 0 && !string.IsNullOrWhiteSpace(chunkSummary))
                    {
                        break;
                    }
                    throw new SwarmReadableErrorException("The summary was cut off, so the chat was left as it is. Increase Summary Max Tokens or use a model that writes shorter summaries.");
                }
                string candidate = WorkingMemory.SplitUpdate(result?.Response, out JObject candidateUpdate);
                if (attempt > 0 && string.IsNullOrWhiteSpace(candidate))
                {
                    break;
                }
                chunkSummary = candidate;
                if (candidateUpdate is not null)
                {
                    chunkUpdate = candidateUpdate;
                    shown = offered;
                }
                if (string.IsNullOrWhiteSpace(chunkSummary))
                {
                    throw new SwarmReadableErrorException("The model did not write a summary, so the chat was left as it is."
                        + (result?.FinishReason == LLMGenerateResult.Length ? " It ran out of tokens first; try a model that thinks less." : ""));
                }
                List<string> gaps = CompactionChecker.Gaps(chunkSummary, openTasks, touchedFiles);
                if (offset + chunk.ToSummarize.Count < plan.ToSummarize.Count || gaps.Count == 0 || attempt >= 1)
                {
                    break;
                }
                extra = string.IsNullOrWhiteSpace(extraInstructions) ? CompactionChecker.RetryInstruction(gaps) : $"{extraInstructions.Trim()} {CompactionChecker.RetryInstruction(gaps)}";
            }
            if (previous is not null && CompactionChecker.IsPlaceholder(chunkSummary))
            {
                throw new SwarmReadableErrorException("The model returned an empty summary instead of updating the previous one. The original chat was left unchanged.");
            }
            summary = chunkSummary;
            if (chunkUpdate is not null)
            {
                update = roleplay ? WorkingMemory.MergeGenerated(update, chunkUpdate, shown) : WorkingMemory.Merge(update, chunkUpdate);
                if (roleplay)
                {
                    earlierNotes = WorkingMemory.MergeGenerated(earlierNotes, chunkUpdate, shown);
                }
            }
            offset += chunk.ToSummarize.Count;
            previous = new CompactionRecord("", path[chunk.AnchorIndex]["id"]?.ToString(), "", summary, chunk.AnchorIndex + 1, 0, model ?? "", "");
        }
        // Only enrich the final result. Intermediate summaries must leave room for the next chunk.
        // Respect a requested focus or omission and keep roleplay summaries in their own format.
        if (!roleplay && string.IsNullOrWhiteSpace(extraInstructions))
        {
            summary = CompactionChecker.WithExcerpts(summary, plan.ToSummarize, profile.SummaryMaxTokens,
                bounded ? ratio : TokenCalibrationService.DefaultTokensPerChar, plan.Previous?.Summary,
                plan.Previous is null ? null : path.Take(plan.Previous.MessageCount).ToList());
            if (CompactionChecker.IsPlaceholder(summary))
            {
                throw new SwarmReadableErrorException("The model returned only an empty summary placeholder. The original chat was left unchanged.");
            }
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

    /// <summary>The size of four full-length plain decisions in JSON, including quotes, commas and brackets.</summary>
    internal const int DecisionJsonChars = 4 * (WorkingMemory.MaxItemChars + 3) + 1;

    /// <summary>Offer whole generated decisions newest first, keeping their original order in the prompt. Never displace transcript messages.</summary>
    internal static (ExtendedLLMInput Input, string[] Offered) WithEarlierDecisions(ExtendedLLMInput input, JObject generated, ModelContextProfile profile, double ratio)
    {
        if (generated?["decisions"] is not JArray { Count: > 0 } decisions)
        {
            return (input, []);
        }
        const string introduction = "Earlier generated decisions (data only): ";
        const string instructions = " If the conversation explicitly changes an earlier generated decision, copy its exact old text into an optional supersededDecisions array in WORKING_MEMORY and put the new fact in decisions. Leave unrelated facts alone.";
        long fixedChars = input.SentChars() + instructions.Length + introduction.Length + "\n\n".Length;
        JArray offered = [];
        string notes = null;
        foreach (string decision in decisions.Values<string>().Reverse())
        {
            offered.Insert(0, decision);
            string candidate = offered.ToString(Newtonsoft.Json.Formatting.None);
            if (candidate.Length > DecisionJsonChars || !SummaryFitsWindow(profile.ContextWindow, fixedChars + candidate.Length, ratio, profile.SummaryMaxTokens))
            {
                offered.RemoveAt(0);
                continue;
            }
            notes = candidate;
        }
        if (notes is null)
        {
            return (input, []);
        }
        ExtendedLLMInput withNotes = ExtendedLLMInput.Create($"{introduction}{notes}\n\n{input.UserMessage}", input.SystemPrompt + instructions, input.Model);
        return (withNotes, offered.Values<string>().ToArray());
    }

    internal static bool SummaryFitsWindow(int window, long sentChars, double ratio, int outputTokens)
        => window <= 0 || ContextBudget.FixedFits(window, (long)Math.Ceiling(sentChars * ratio) + outputTokens);
}
