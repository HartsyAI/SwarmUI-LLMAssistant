using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Hartsy.Extensions.LLMAssistant.Services.PromptAssets;
using Hartsy.Extensions.LLMAssistant.Services.PromptStyles;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using HartsyInference.Engine.Requests;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>What a turn is made of, ready to run: the request, the tools it offers and the assistant it is for.</summary>
/// <param name="Input">The request to send, with its history, system prompt, parameters and tools.</param>
/// <param name="EnabledTools">The tools the request offers (empty when tool calling is off).</param>
/// <param name="AssistantId">The assistant the chat belongs to.</param>
/// <param name="Thread">The chat as it was read for this turn (after any summarizing).</param>
/// <param name="WouldCompact">For a dry run: whether the reply would summarize the start of the chat first (which a dry run does not do).</param>
/// <param name="ContextWindow">The model's window in tokens, or 0 when it is not known.</param>
/// <param name="Addendum">What the chat-model prompt style added to the system prompt (see <see cref="LlmAddendumService"/>), or null.</param>
/// <param name="ToolsUnsupportedModel">The model that answers when the turn offers tools to it and its backend says it has no tool calling of its own, else null (see <see cref="TurnSetupService.ToolsUnsupportedBy"/>).</param>
/// <param name="ApprovalMode">The approval mode this reply really runs under: the requested one, made stricter for a model that cannot call tools (see <see cref="ApprovalPolicy.ForModel"/>). Every caller passes this on, never the requested mode.</param>
/// <param name="HistoryOverflowMessages">How many of the oldest messages would not fit the window beside the reply's reserve and the fixed parts of the request.
/// They are still sent: trimming them is a later step, with a notice (see <see cref="TurnSetupService.FitHistory"/>).</param>
/// <param name="Budget">What the request's window is spent on, slice by slice (see <see cref="ContextBudget"/>), for the dry run's report and the context inspector. Null only when there is no request.</param>
public sealed record PreparedTurn(ExtendedLLMInput Input, List<JObject> EnabledTools, string AssistantId, JObject Thread, bool WouldCompact = false, int ContextWindow = 0, LlmAddendum Addendum = null, string ToolsUnsupportedModel = null, string ApprovalMode = ApprovalPolicy.DefaultMode, int HistoryOverflowMessages = 0, JObject Budget = null, int MessageLimitOmitted = 0);

/// <summary>Builds the request for one reply in a chat: the instructions, the tools, the history and the parameters. One builder for a reply on a chat socket and for a
/// session working in the background, so the two never differ in what a model is told or offered (skills, code tools, project instructions, summaries).</summary>
public static class TurnSetupService
{
    /// <summary>Builds the request for the next reply in <paramref name="thread"/>. <paramref name="rawInput"/> carries the caller's choices
    /// (<c>model</c>, <c>instructionId</c>, <c>forceToolId</c>, <c>temperature</c>, <c>topP</c>, <c>maxTokens</c>, <c>seed</c>, <c>loops</c>, <c>enableThinking</c>,
    /// <c>maxContextMessages</c>), all optional. <paramref name="notify"/> receives the progress frames of a summary made first (null: none are sent).
    /// Returns null when <paramref name="ct"/> was cancelled during setup. With <paramref name="dryRun"/> nothing is changed and no model is called: a conversation that is due to be
    /// summarized is not (the result says it would be), so the request is built exactly as it would be, from the chat as it is.
    /// <paramref name="approvalMode"/> is the mode the turn really runs with (null: the one the request or chat names), and <paramref name="unattended"/> says nobody can
    /// answer an approval, so Ask refuses instead of waiting; both only shape what a code-mode chat is told (see <see cref="CodeModePromptService"/>).</summary>
    public static async Task<PreparedTurn> PrepareAsync(Session session, string threadId, JObject thread, JObject rawInput, Func<JObject, Task> notify, CancellationToken ct, bool dryRun = false,
        string approvalMode = null, bool unattended = false, InstructionPreview preview = null)
    {
        string instructionId = rawInput["instructionId"]?.ToString();
        string forceToolId = rawInput["forceToolId"]?.ToString();
        double temperature = rawInput["temperature"]?.Value<double>() ?? -1;
        int maxTokens = rawInput["maxTokens"]?.Value<int>() ?? -1;
        long seed = rawInput["seed"]?.Value<long>() ?? -1;
        int loops = ChatEndpoints.ReadPositiveInt(rawInput, "loops");
        // The composer's Thinking toggle: true or false, or absent for the model's template default.
        bool? enableThinking = ChatEndpoints.ReadOptionalBool(rawInput, "enableThinking");
        // Assistant is locked to the thread (set at creation). Per-message override would make history
        // confusing; assistant identity is part of the thread's identity.
        string assistantId = thread["assistantId"]?.ToString();
        JObject settings = preview?.Settings ?? SettingsService.GetMergedSettings(session.User);
        if (string.IsNullOrEmpty(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(settings, session.User);
        }
        // A request that names no model gets the name of the one that will answer it, so the saved reply names it (a reply with no model name can never be priced).
        string model = await LLMModelLookup.ResolveEffectiveModelIdAsync(rawInput["model"]?.ToString(), session);
        // Resolve model facts once so per-model instruction variants can pick the right text.
        LLMModelInfo modelInfo = await LLMModelLookup.GetByIdAsync(model, session);
        // The saved notes {{userProfile}} shows depend on what the user just said (see MemoryRecall); a dry run records no use.
        string systemPrompt = await ChatEndpoints.ResolveInstructionForTurnAsync(instructionId, assistantId, settings, session, thread, dryRun, ct, modelInfo);
        systemPrompt += CharacterSheet.Guidance(settings["assistants"]?[assistantId] as JObject, instructionId, thread);
        preview?.Describe(assistantId, instructionId, modelInfo, session.User);
        preview?.Record("Assistant instructions", systemPrompt);
        // Attach the tools enabled for this assistant, unless tool calling is switched off for this thread or assistant (see EffectiveToolsEnabled).
        // A child of a failed reply with a saved result (including regeneration of that child) is text only.
        JObject leaf = MessageActions.Find(thread, thread.Value<string>("activeLeafId"));
        bool finishReply = MessageActions.CanFinishReply(leaf);
        bool toolsOn = !finishReply && ChatEndpoints.EffectiveToolsEnabled(thread, assistantId, settings, session.User);
        List<JObject> enabledTools = toolsOn
            ? ToolRegistryService.GetEnabledTools(assistantId, settings, session.User)
            : [];
        // A chat in code mode brings the code tools along (see CodeModeService).
        enabledTools = CodeModeService.WithCodeTools(enabledTools, thread, settings, session.User);
        // A chat with skills to offer gets the skill tool and a one-line-per-skill index (see PromptAssetService).
        enabledTools = PromptAssetService.WithSkillTool(enabledTools, thread, settings, session.User, toolsOn);
        if (finishReply)
        {
            enabledTools = [];
            forceToolId = null;
        }
        ModelContextProfile profile = ContextProfileService.Resolve(model, settings, thread);
        profile = ContextProfileService.WithToolDefault(profile, modelInfo,
            string.IsNullOrEmpty(model) ? null : settings?[ContextProfileService.ModelsKey]?[model] as JObject, thread);
        List<JObject> catalog = null;
        if (profile.SmartTools && !unattended && rawInput["models"] is not JArray { Count: >= 2 })
        {
            if (string.IsNullOrEmpty(forceToolId) && !CodeModeService.IsCodeThread(thread) && !SessionManager.IsSession(thread)
                && modelInfo?.SupportsTools != false && enabledTools.Count > 0)
            {
                catalog = enabledTools;
            }
            enabledTools = SmartToolSelection.Select(enabledTools, thread, forceToolId, preview);
        }
        // A chat that has a summary can search the part it covers (see RecallHistoryTool). Kept apart so a compaction in this turn can redo this step.
        List<JObject> toolsBeforeRecall = enabledTools;
        enabledTools = RecallHistoryTool.WithRecallTool(toolsBeforeRecall, thread, settings, session.User, toolsOn);
        // A session the assistant started can use only the tools it was given, whatever its assistant lists, and is told what it is for.
        enabledTools = SessionManager.NarrowTools(enabledTools, thread);
        // The chat-model style for the model answering this turn goes right after the instruction, before anything else is appended; its tools task is on when tools are really sent (see LlmAddendumService).
        (systemPrompt, LlmAddendum addendum) = await LlmAddendumService.ApplyAsync(systemPrompt, session, settings, assistantId, instructionId, model, modelInfo, enabledTools.Count > 0);
        preview?.Record("Model style", systemPrompt);
        // A chat in code mode is told how to work as a coding agent. The text never changes within a chat, so it goes early, where it keeps the reused prefix long (see CodeModePromptService).
        systemPrompt = CodeModePromptService.Append(systemPrompt, session.User, thread, enabledTools, modelInfo, ContextWindowService.Resolve(modelInfo, settings, thread));
        preview?.Record("Code mode", systemPrompt);
        bool roleplay = AssistantResolver.Resolve(assistantId, session.User, settings).Roleplay;
        systemPrompt += RoleplayGuidance(thread, roleplay);
        systemPrompt = thread.Value<bool>("taskInCharacter")
            ? systemPrompt + "\n\nStay in character. Write only your contribution to the scene. Do not speak for the user or add a work report."
            : SessionManager.AppendSessionNote(systemPrompt, thread);
        preview?.Record("Roleplay and session", systemPrompt);
        systemPrompt = PromptAssetService.AppendIndex(systemPrompt, enabledTools, session.User, thread);
        preview?.Record("Skills", systemPrompt);
        // A chat with a code tool also follows the workspace's own AGENTS.md (or CLAUDE.md).
        systemPrompt = ProjectInstructionsService.Append(systemPrompt, session.User, thread, enabledTools, ContextWindowService.Resolve(modelInfo, settings, thread), rawInput["expectedScope"]?.ToString());
        preview?.Record("Project instructions", systemPrompt);
        // The chat's working memory goes last, verbatim, and is never summarized (see WorkingMemoryService). It is read again after a compaction, which may update it.
        // The section is kept: the budget reports it as its own slice, apart from the instructions around it.
        string basePrompt = systemPrompt;
        string memorySection = WorkingMemoryService.Section(session.User, thread);
        systemPrompt = memorySection.Length == 0 ? basePrompt : $"{basePrompt}\n\n{memorySection}";
        // A conversation near the model's window is summarized first, so this request fits. The tools' definitions take room in it too.
        List<JObject> offeredTools = null;
        ToolDiscovery discovery = null;
        int deferredCount = 0;
        int window = ContextWindowService.Resolve(modelInfo, settings, thread);
        // Everything here is sized at this model's measured rate for its text (see TokenCalibrationService), so the trigger and the fit agree.
        double tokensPerChar = TokenCalibrationService.RatioFor(session.User, model);
        int toolTokens = 0;
        JObject resolvedParams = AssistantService.ResolveParameters(assistantId, settings, session.User);
        int replyTokens = ChatEndpoints.ReplyTokens(modelInfo, resolvedParams, maxTokens);
        void PrepareTools()
        {
            offeredTools = ChatEndpoints.OfferedTools(enabledTools, session, assistantId, settings);
            if (catalog is not null)
            {
                List<JObject> active = ThreadStorageService.GetActivePath(thread);
                int resident = ContextWindowService.ResidentTarget(modelInfo, settings, profile, active);
                int reserve = Math.Max(profile.ReserveOutputTokens, replyTokens > 0 ? replyTokens : ExtendedLLMInput.DefaultMaxTokens);
                int limit = ToolDiscovery.Target(window, resident, reserve, CompactionPlanner.Tokens(systemPrompt, tokensPerChar));
                HashSet<string> selected = enabledTools.Select(t => t.Value<string>("id")).ToHashSet();
                List<JObject> deferred = catalog.Where(t => !selected.Contains(t.Value<string>("id")))
                    .Select(t => SmartToolSelection.Compact(t, t.Value<string>("id"))).ToList();
                List<JObject> all = [.. offeredTools, .. ChatEndpoints.OfferedTools(deferred, session, assistantId, settings)];
                string query = active.LastOrDefault()?.Value<string>("content") ?? "";
                discovery = ToolDiscovery.Plan(all, offeredTools, query, limit, tokensPerChar, window, reserve);
                if (discovery is not null)
                {
                    offeredTools = discovery.Initial;
                    deferredCount = all.Count - offeredTools.Count + 1;
                    enabledTools = offeredTools;
                    if (preview is not null)
                    {
                        preview.OmittedTools.Clear();
                        foreach (JObject tool in all.Where(t => !discovery.Offered(t.Value<string>("id"))))
                        {
                            preview.OmittedTools.Add(tool.Value<string>("id"));
                        }
                    }
                }
            }
            toolTokens = (int)Math.Ceiling(ContextWindowService.ToolDefinitionChars(offeredTools) * tokensPerChar);
        }
        PrepareTools();
        bool wouldCompact = false;
        if (finishReply)
        {
            // Keep the exact result and the original branch intact even if compaction would normally run.
            enabledTools = [];
            offeredTools = [];
            toolTokens = 0;
        }
        else if (dryRun)
        {
            wouldCompact = ChatEndpoints.CompactionDue(thread, settings, modelInfo, systemPrompt, toolTokens, session.User, rawInput, replyTokens, model);
        }
        else
        {
            int compactionsBefore = CompactionPlanner.Records(thread).Count;
            thread = await ChatEndpoints.AutoCompactIfDueAsync(notify, session, threadId, thread, model, modelInfo, settings, systemPrompt, ct, toolTokens, rawInput, replyTokens);
            memorySection = WorkingMemoryService.Section(session.User, thread);
            systemPrompt = memorySection.Length == 0 ? basePrompt : $"{basePrompt}\n\n{memorySection}";
            if (CompactionPlanner.Records(thread).Count != compactionsBefore)
            {
                // The chat has a summary now, so recall_history is offered from this turn on, not only from the next one; its definition joins the tokens.
                enabledTools = SessionManager.NarrowTools(RecallHistoryTool.WithRecallTool(toolsBeforeRecall, thread, settings, session.User, toolsOn), thread);
                PrepareTools();
            }
        }
        preview?.Record("Working memory", systemPrompt);
        // Build LLM input from the active branch (truncated to maxContextMessages).
        // Attached documents go in as quoted data, fitted to this model's window.
        profile = ContextProfileService.WithReplyReservation(profile, model, settings, thread, replyTokens);
        List<ChatMessageData> history = ChatEndpoints.BuildHistoryWithMessageLimit(thread, settings, rawInput, out int messageLimitOmitted, session.User, window);
        string effectiveMode = ApprovalPolicy.ForModel(approvalMode ?? ChatEndpoints.ResolveApprovalMode(rawInput, thread), enabledTools.Count > 0, modelInfo?.SupportsTools);
        CodeModePromptService.AddTurnNote(history, CodeModePromptService.TurnNoteFor(session.User, thread, enabledTools, effectiveMode, unattended));
        CodeModePromptService.AddTurnNote(history, RoleplayTurnNote(thread, roleplay));
        if (finishReply)
        {
            history.Add(new ChatMessageData { Role = "user", Content = "Finish the reply using the saved tool results above. Do not repeat any actions." });
        }
        // Each message's size before any trim, for the budget's recent/older split.
        List<long> fullSizes = history.Select(m => (long)MessageTokens(m, profile.ToolReplayChars, tokensPerChar)).ToList();
        long fixedTokens = CompactionPlanner.Tokens(systemPrompt, tokensPerChar) + toolTokens;
        // The allocator says how many of the oldest messages would not fit beside the reply's reserve and the fixed parts.
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        bool leadsWithSummary = LeadsWithSummary(thread, path);
        int target = ContextWindowService.ResidentTarget(modelInfo, settings, profile, path);
        (int fitWindow, ModelContextProfile fitProfile) = FitTarget(history, fullSizes, leadsWithSummary, profile, fixedTokens, window, target, replyTokens);
        profile = fitProfile;
        List<ChatMessageData> fitted = FitHistory(history, leadsWithSummary, fitWindow, profile, fixedTokens, tokensPerChar);
        int historyOverflow = history.Count - fitted.Count;
        if (historyOverflow > 0)
        {
            fitted = FitHistory(history, leadsWithSummary, fitWindow, profile, fixedTokens + 128, tokensPerChar);
            historyOverflow = history.Count - fitted.Count;
        }
        // The smallest request that can be sent is the instructions, the tools, the reserve and the newest message. When even that overflows, no trimming makes
        // this reply fit: it is said plainly rather than sent silently over.
        long newestTokens = history.Count > 0 ? MessageTokens(history[^1], profile.ToolReplayChars, tokensPerChar) : 0;
        if (window > 0 && !ContextBudget.FixedFits(window, fixedTokens + newestTokens + profile.ReserveOutputTokens) && !dryRun)
        {
            if (ContextProfileService.HasWorkingWindow(model, settings, thread))
            {
                throw new InvalidOperationException($"The instructions, tools, newest message and reply reserve exceed the working context window. Estimated input {fixedTokens + newestTokens}, reply reserve {profile.ReserveOutputTokens}, window {window} tokens. Lower Max Tokens or increase the window.");
            }
            if (notify is not null)
            {
                await notify(new JObject { ["windowTooSmall"] = new JObject { ["window"] = window, ["fixedTokens"] = fixedTokens + newestTokens } });
            }
        }
        bool mediaPressure = historyOverflow > 0 || wouldCompact ||
            CompactionPlanner.IsDue(fixedTokens + fullSizes.Sum() + profile.ReserveOutputTokens, fitWindow, profile.CompactThreshold);
        history = PrepareFittedHistory(fitted, historyOverflow, modelInfo, profile, mediaPressure, out int omittedMedia);
        if (historyOverflow > 0 && notify is not null && !dryRun)
        {
            await notify(new JObject { ["contextTrimmed"] = historyOverflow });
        }
        if (!dryRun && ContextProfileService.HasWorkingWindow(model, settings, thread) && window > 0 && !ContextBudget.FixedFits(window, fixedTokens + profile.ReserveOutputTokens + history.Sum(m => (long)MessageTokens(m, profile.ToolReplayChars, tokensPerChar))))
        {
            throw new InvalidOperationException("The instructions, retained conversation and reply reserve exceed the working context window. Reduce them or increase the window.");
        }
        // What changes from turn to turn in code mode (the approval mode, a reminder to check unchecked changes) rides on this request's copy of the newest user message, never the saved chat.
        bool sentTrimmed = historyOverflow > 0;
        JObject budget = BuildBudget(window, profile, tokensPerChar, fixedTokens, toolTokens, memorySection, fullSizes, leadsWithSummary ? 1 : 0, fitted.Count - (leadsWithSummary ? 1 : 0), history, sentTrimmed, historyOverflow, wouldCompact);
        budget["messageLimitOmitted"] = messageLimitOmitted;
        if (fitWindow < window) budget["residentKvTarget"] = fitWindow;
        if (omittedMedia > 0) budget["omittedMedia"] = omittedMedia;
        ExtendedLLMInput input = ExtendedLLMInput.CreateFromHistory(history, systemPrompt, model, session.User, profile.ToolReplayChars);
        if (finishReply && (history.Count < 2 || history[^2].ToolCalls is not { Count: > 0 } || !MessageActions.HasCompleteResults(leaf, input)))
        {
            throw new InvalidOperationException("The saved tool result does not fit in this request. Increase the tool replay limit, chat context or message limit.");
        }
        input.RequestSession = session;
        input.ConversationId = ChatEndpoints.ThreadConversationId(threadId);
        input.EnableThinking = enableThinking;
        input.ThinkingEffort = rawInput.Value<string>("thinkingEffort");
        ChatEndpoints.ApplyParameters(input, resolvedParams, temperature, replyTokens, seed, loops, ChatEndpoints.ReadTopP(rawInput));
        ChatEndpoints.AttachTools(input, enabledTools, session, assistantId, forceToolId, offeredTools);
        input.Discovery = discovery;
        if (discovery is not null)
        {
            budget["toolBudget"] = discovery.Budget;
            budget["deferredTools"] = deferredCount;
        }
        if (notify is not null && !dryRun && !unattended && !ct.IsCancellationRequested
            && CodeModeService.MissingCodeTools(toolsOn, thread, session.User, enabledTools))
        {
            await notify(new JObject { ["codeToolsMissing"] = true });
        }
        return ct.IsCancellationRequested ? null : new PreparedTurn(input, enabledTools, assistantId, thread, wouldCompact, ContextWindowService.Resolve(modelInfo, settings, thread), addendum, ToolsUnsupportedBy(modelInfo, enabledTools), effectiveMode, historyOverflow, budget, messageLimitOmitted);
    }

    /// <summary>Prefer the resident cache only if it can keep the summary, recent instructions and reply intact.
    /// Include the user turn behind the oldest protected assistant response and room for the omission notice.</summary>
    internal static (int Window, ModelContextProfile Profile) FitTarget(List<ChatMessageData> history, List<long> sizes, bool summary,
        ModelContextProfile profile, long fixedTokens, int window, int target, int replyTokens)
    {
        if (target <= 0 || target >= window || history.Count == 0)
        {
            return (window, profile);
        }
        long reserve = Math.Max(profile.ReserveOutputTokens, replyTokens > 0 ? replyTokens : ExtendedLLMInput.DefaultMaxTokens);
        int first = Math.Max(0, history.Count - Math.Max(2, profile.KeepRecentMessages));
        while (first > 0 && history[first].Role != LLMRoles.User)
        {
            first--;
        }
        long minimum = sizes.Skip(first).Sum() + (summary && first > 0 ? sizes[0] : 0);
        if (fixedTokens + reserve + minimum + 128 >= Math.Floor(target * (1 - FitHeadroom)))
        {
            return (window, profile);
        }
        return (target, profile with { ReserveOutputTokens = (int)reserve });
    }

    /// <summary>When trimming joins consecutive user messages, an earlier attachment can become part of the
    /// final user message the local adapter sees. Filter that final shape while retaining the original row count for budgeting.</summary>
    internal static List<ChatMessageData> PrepareFittedHistory(List<ChatMessageData> fitted, int trimmed, LLMModelInfo model,
        ModelContextProfile profile, bool pressure, out int omittedMedia)
    {
        List<ChatMessageData> sent = trimmed > 0 ? WithOmittedNotice(JoinUserRuns(fitted), trimmed) : fitted;
        return FilterMedia(sent, model, profile, pressure, out omittedMedia);
    }

    /// <summary>Skip disk reads and base64 conversion for images the local adapter cannot send. Under context
    /// pressure, an API keeps the latest attachment batch and recent turns. URL annotations, tool IDs, arguments
    /// and results remain available for follow-up edits. Neither the saved chat nor another compare lane is changed.</summary>
    internal static List<ChatMessageData> FilterMedia(List<ChatMessageData> history, LLMModelInfo model, ModelContextProfile profile,
        bool pressure, out int omitted)
    {
        omitted = 0;
        bool local = model?.Provider == "hartsy-local";
        if (!local && (!pressure || !profile.AutoCompact || model?.Provider is not ("openai_api" or "anthropic")))
        {
            return history;
        }
        int lastUser = history.FindLastIndex(m => m.Role == LLMRoles.User);
        int latest = history.FindLastIndex(m => m.Role == LLMRoles.User && m.Media is { Count: > 0 });
        int protectedFrom = history.Count - profile.KeepRecentMessages;
        List<ChatMessageData> result = history;
        for (int i = 0; i < history.Count; i++)
        {
            ChatMessageData message = history[i];
            if (message.Media is not { Count: > 0 } || i == lastUser || (!local && (i == latest || i >= protectedFrom)))
            {
                continue;
            }
            if (result == history)
            {
                result = [.. history];
            }
            omitted += message.Media.Count;
            result[i] = message.Copy();
            result[i].Media = null;
        }
        return result;
    }

    /// <summary>The request's window spent slice by slice, for the dry run and the context inspector: the reply's reserve, the instructions (which include the
    /// skills index, project instructions and memory notes, since they share the prompt text), the tools' definitions, the working memory (measured on its own),
    /// the newest messages kept, and the older history a summary or the trim stands in for. Sizes are estimates at the model's calibrated rate.</summary>
    internal static JObject BuildBudget(int window, ModelContextProfile profile, double tokensPerChar, long fixedTokens, int toolTokens, string memorySection,
        List<long> fullSizes, int front, int keptBody, List<ChatMessageData> sent, bool trimmed, int historyOverflow, bool wouldCompact)
    {
        long promptTokens = fixedTokens - toolTokens;
        long memoryTokens = CompactionPlanner.Tokens(memorySection, tokensPerChar);
        long instructionsTokens = Math.Max(0, promptTokens - memoryTokens);
        long summaryTokens = front == 1 && fullSizes.Count > 0 ? fullSizes[0] : 0;
        List<long> body = fullSizes.Skip(front).ToList();
        // What the older history asks for is the summary plus every message the keep-recent rule drops; what it gets is the summary, plus those
        // messages when they are still sent (no trim, or trimming is off for this chat).
        keptBody = Math.Clamp(keptBody, 0, body.Count);
        long droppedTokens = body.Count > keptBody ? body.Take(body.Count - keptBody).Sum() : 0;
        long olderWanted = summaryTokens + droppedTokens;
        long olderGranted = summaryTokens + (trimmed ? 0 : droppedTokens);
        long recentWanted = body.Count > 0 ? body.Skip(body.Count - keptBody).Sum() : 0;
        long sentHistory = sent.Sum(m => (long)MessageTokens(m, profile.ToolReplayChars, tokensPerChar));
        long estimated = instructionsTokens + toolTokens + memoryTokens + profile.ReserveOutputTokens + sentHistory;
        JObject Slice(string name, long wanted, long granted) => new() { ["name"] = name, ["wanted"] = wanted, ["granted"] = granted };
        return new JObject
        {
            ["window"] = window,
            ["tokensPerChar"] = Math.Round(tokensPerChar, 4),
            ["estimatedTokens"] = estimated,
            ["fits"] = window > 0 && estimated < window,
            ["wouldCompact"] = wouldCompact,
            ["historyTrimmed"] = trimmed,
            ["historyOverflow"] = historyOverflow,
            ["slices"] = new JArray
            {
                Slice("reservedOutput", profile.ReserveOutputTokens, profile.ReserveOutputTokens),
                Slice("instructions", instructionsTokens, instructionsTokens),
                Slice("toolDefinitions", toolTokens, toolTokens),
                Slice("workingMemory", memoryTokens, memoryTokens),
                Slice("recentTurns", recentWanted, recentWanted),
                Slice("olderHistory", olderWanted, olderGranted),
            },
        };
    }

    /// <summary>Whether the history a request would send starts with a summary that stands in for the messages before it.</summary>
    internal static bool LeadsWithSummary(JObject thread, List<JObject> path = null)
    {
        path ??= ThreadStorageService.GetActivePath(thread);
        List<JObject> sent = CompactionPlanner.Apply(path, CompactionPlanner.FindActive(thread, path));
        return sent.Count > 0 && sent[0]["compaction"] is not null;
    }

    /// <summary>Trims the oldest messages of <paramref name="history"/> so that the request leaves <paramref name="profile"/>'s reply room and fits
    /// <paramref name="window"/> beside <paramref name="fixedTokens"/> (the instructions and the tools' definitions). The allocator gives the history what
    /// is left after the reserve and the fixed parts; <see cref="ContextBudget.KeepNewest"/> keeps the newest messages that fit, and always the newest
    /// <see cref="ModelContextProfile.KeepRecentMessages"/>. When those newest messages alone do not fit, only the newest message is kept. A summary at the front is
    /// never dropped. An unknown window, or a history that already fits, is returned as it is. The caller reports any messages omitted from the request.</summary>
    internal static List<ChatMessageData> FitHistory(List<ChatMessageData> history, bool leadsWithSummary, int window, ModelContextProfile profile, long fixedTokens,
        double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar)
    {
        // The fit plans within the window less a headroom: an estimate is never exact (the endpoint's own framing adds a little), and a request that sits on
        // the limit can still overflow. A request that fits here fits the window with room to spare.
        int planned = (int)Math.Floor(window * (1 - FitHeadroom));
        // Even when the instructions, the tools and the reserve alone fill the window, the smallest request is the newest message beside them. Trimming still
        // keeps only that message, so the overflow is as small as it can be (and the caller reports it).
        if (window <= 0 || history.Count == 0)
        {
            return history;
        }
        (List<ChatMessageData> fitted, bool overflow) = FitKeeping(history, leadsWithSummary, planned, profile, fixedTokens, Math.Max(1, profile.KeepRecentMessages), tokensPerChar);
        return overflow && profile.KeepRecentMessages > 1 ? FitKeeping(history, leadsWithSummary, planned, profile, fixedTokens, 1, tokensPerChar).Fitted : fitted;
    }

    /// <summary>Player-agency guidance for opted-in ordinary roleplay chats.</summary>
    internal static string RoleplayGuidance(JObject thread, bool roleplay) => roleplay && thread?["mode"]?.ToString() != "code" && thread?.Value<bool>("taskInCharacter") != true
        ? "\n\nRoleplay collaboratively. Write only your characters and the surroundings. Do not decide the user character's speech, thoughts, choices, or actions. Respect established facts and boundaries; distinguish observations from claims and speculation. Leave room for the user to act." : "";

    /// <summary>Request-only continuity reminder for the same ordinary roleplay chats as the system guidance.</summary>
    internal static string RoleplayTurnNote(JObject thread, bool roleplay) => string.IsNullOrEmpty(RoleplayGuidance(thread, roleplay)) ? null
        : "[Roleplay reminder, not written by the user: Check established locations, possessions and recent changes. Do not invent past events or contradict established facts; reflect events that change them and create new events for your characters. Do not decide the user's character's speech, thoughts, choices or actions.]";

    /// <summary>The share of a window a request is planned to leave free (see <see cref="FitHistory"/>).</summary>
    internal const double FitHeadroom = 0.10;

    /// <summary>The trim <see cref="FitHistory"/> makes for a given number of newest messages that must be kept, and whether those with the fixed parts overflow the window.</summary>
    private static (List<ChatMessageData> Fitted, bool Overflow) FitKeeping(List<ChatMessageData> history, bool leadsWithSummary, int window, ModelContextProfile profile,
        long fixedTokens, int keep, double tokensPerChar)
    {
        int front = leadsWithSummary ? 1 : 0;
        List<ChatMessageData> body = history.Skip(front).ToList();
        List<long> sizes = body.Select(m => (long)MessageTokens(m, profile.ToolReplayChars, tokensPerChar)).ToList();
        long summaryTokens = front == 1 ? MessageTokens(history[0], profile.ToolReplayChars, tokensPerChar) : 0;
        long floor = sizes.Skip(Math.Max(0, sizes.Count - keep)).Sum();
        BudgetResult budget = ContextBudget.Allocate(window, [
            new SliceRequest(BudgetSlice.ReservedOutput, profile.ReserveOutputTokens, profile.ReserveOutputTokens),
            new SliceRequest(BudgetSlice.Instructions, fixedTokens + summaryTokens, fixedTokens + summaryTokens),
            new SliceRequest(BudgetSlice.RecentTurns, sizes.Sum(), floor),
        ]);
        long room = budget.Slices.Single(s => s.Slice == BudgetSlice.RecentTurns).Granted;
        int count = ContextBudget.KeepNewest(sizes, room, keep);
        if (count == body.Count)
        {
            return (history, budget.Overflow);
        }
        // A cut through an exchange can leave an old answer (and its tool output)
        // without the edit request it answered. Start at the next user turn when
        // that still preserves the configured recent-message floor.
        int start = body.Count - count;
        if (count > keep && body[start].Role == LLMRoles.Assistant)
        {
            int nextUser = body.FindIndex(start + 1, m => m.Role == LLMRoles.User);
            if (nextUser >= 0 && body.Count - nextUser >= keep)
            {
                start = nextUser;
            }
        }
        List<ChatMessageData> fitted = front == 1 ? [history[0]] : [];
        fitted.AddRange(body.Skip(start));
        return (fitted, budget.Overflow);
    }

    /// <summary>Joins each run of user messages that a trim left side by side (a summary and the kept user message after it), so the request alternates
    /// roles as chat templates expect. Content and media are kept in order; the chat itself is not touched.</summary>
    internal static List<ChatMessageData> JoinUserRuns(List<ChatMessageData> fitted)
    {
        List<ChatMessageData> joined = [];
        foreach (ChatMessageData message in fitted)
        {
            if (joined.Count == 0 || joined[^1].Role != LLMRoles.User || message.Role != LLMRoles.User)
            {
                joined.Add(message);
                continue;
            }
            ChatMessageData previous = joined[^1];
            joined[^1] = new ChatMessageData
            {
                Role = LLMRoles.User,
                Content = string.Join("\n\n", new[] { previous.Content, message.Content }.Where(text => !string.IsNullOrEmpty(text))),
                Id = previous.Id,
                Media = previous.Media is null && message.Media is null ? null : [.. previous.Media ?? [], .. message.Media ?? []],
            };
        }
        return joined;
    }

    /// <summary>The history with a note at its start that <paramref name="omitted"/> earlier messages were left out of this request. The note joins the first
    /// kept message when that one is the user's, so no two user messages sit side by side (some chat templates refuse that).</summary>
    internal static List<ChatMessageData> WithOmittedNotice(List<ChatMessageData> kept, int omitted)
    {
        string note = omitted == 1
            ? "[1 earlier message was left out of this request, because the chat would not fit the model's context window. The chat itself keeps it.]"
            : $"[{omitted} earlier messages were left out of this request, because the chat would not fit the model's context window. The chat itself keeps them.]";
        if (kept.Count > 0 && kept[0].Role == LLMRoles.User)
        {
            kept[0] = kept[0].Copy();
            kept[0].Content = string.IsNullOrEmpty(kept[0].Content) ? note : note + "\n\n" + kept[0].Content;
            return kept;
        }
        kept.Insert(0, new ChatMessageData { Role = LLMRoles.User, Content = note });
        return kept;
    }

    /// <summary>An estimate of the tokens one message takes in a request, as <see cref="ExtendedLLMInput.CreateFromHistory"/> replays it: its text (each round's
    /// text when it has rounds, since those replace the message's text in a request, otherwise its content), its calls (each result cut to
    /// <paramref name="toolReplayChars"/>, as a replay cuts it).</summary>
    internal static int MessageTokens(ChatMessageData message, int toolReplayChars, double tokensPerChar = TokenCalibrationService.DefaultTokensPerChar)
    {
        long chars = 0;
        if (message.Rounds is { Count: > 0 } rounds)
        {
            foreach (JObject round in rounds)
            {
                chars += round["text"]?.ToString().Length ?? 0;
            }
        }
        else
        {
            chars += message.Content?.Length ?? 0;
        }
        foreach (JObject call in message.ToolCalls ?? [])
        {
            chars += call.Properties().Where(p => p.Name is not ("result" or "resultText")).Sum(p => (long)p.Value.ToString(Newtonsoft.Json.Formatting.None).Length);
            chars += ExtendedLLMInput.ReplayedResultChars(call, toolReplayChars);
        }
        return (int)Math.Ceiling(chars * tokensPerChar);
    }

    /// <summary>The id of <paramref name="model"/> when <paramref name="enabledTools"/> offers it a tool and its backend says it has no tool calling of its own; null otherwise, and when the backend cannot say.</summary>
    internal static string ToolsUnsupportedBy(LLMModelInfo model, List<JObject> enabledTools)
        => model?.SupportsTools == false && enabledTools.Count > 0 ? model.Id : null;
}
