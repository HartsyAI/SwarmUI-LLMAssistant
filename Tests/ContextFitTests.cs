using Hartsy.Extensions.LLMAssistant;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Fitting the history into the window: the newest messages that fit, a summary kept at the front, the reply's reserve, and the per-model replay and memory caps.</summary>
public class ContextFitTests
{
    [Fact]
    public void RepeatedImageEditsCanCompactWithinTheResidentCacheWithoutOverridingUserChoices()
    {
        LLMModelInfo model = new() { Id = "local", Provider = "hartsy-local", IsLoaded = true, ContextLength = 131072, ResidentKvTokens = 8192 };
        JArray messages = [];
        for (int i = 0; i < 9; i++)
        {
            JObject message = new()
            {
                ["id"] = $"m{i}", ["parentId"] = i == 0 ? null : $"m{i - 1}",
                ["role"] = i % 2 == 0 ? "user" : "assistant",
                ["content"] = i == 0 ? new string('x', 40000) : $"Change colour {i}"
            };
            if (i % 2 == 1)
            {
                message["toolCalls"] = new JArray(new JObject { ["name"] = ToolConstants.GenerateImage, ["result"] = new JObject { ["url"] = $"View/me/{i}.png" } });
            }
            messages.Add(message);
        }
        JObject thread = new() { ["messages"] = messages, ["activeLeafId"] = "m8" };
        JObject before = (JObject)thread.DeepClone();
        bool Due() => ChatEndpoints.CompactionDue(thread, new JObject(), model, "instructions", replyTokens: 1024);
        Assert.True(Due());
        Assert.True(JToken.DeepEquals(before, thread));
        Assert.False(ChatEndpoints.CompactionDue(thread, new JObject(), model, "", replyTokens: 8192));
        Assert.False(ChatEndpoints.CompactionDue(thread, new JObject(), model, "", rawInput: new JObject { ["maxContextMessages"] = 2 }, replyTokens: 1024));
        thread["contextProfile"] = new JObject { ["contextWindow"] = 65536 };
        Assert.False(Due());
        thread["contextProfile"] = new JObject { ["autoCompact"] = false };
        Assert.False(Due());
        thread.Remove("contextProfile");
        model.Provider = "openai_api";
        Assert.False(Due());
        model.Provider = "hartsy-local";
        model.IsLoaded = false;
        Assert.False(Due());
        model.IsLoaded = true;
        foreach (JObject message in messages) message.Remove("toolCalls");
        Assert.False(Due());
        model.RetriedUpload = true;
        Assert.True(Due());
        model.ResidentKvTokens = 0;
        Assert.False(Due());
    }

    [Fact]
    public void SoftTargetProtectsRecentEditPairsAndDoesNotReduceReplyLimits()
    {
        List<ChatMessageData> edits = Conversation(9);
        for (int i = 1; i < edits.Count; i += 2) edits[i].Role = "assistant";
        List<long> sizes = edits.Select(m => (long)TurnSetupService.MessageTokens(m, 1000)).ToList();
        ModelContextProfile profile = ModelContextProfile.Defaults with { KeepRecentMessages = 4, ReserveOutputTokens = 150 };
        (int window, ModelContextProfile fitted) = TurnSetupService.FitTarget(edits, sizes, false, profile, 50, 10000, 1040, 200);
        Assert.Equal(1040, window);
        Assert.Equal(200, fitted.ReserveOutputTokens);
        List<ChatMessageData> kept = TurnSetupService.FitHistory(edits, false, window, fitted, 50 + 128);
        Assert.Equal(edits.TakeLast(5), kept);
        Assert.Equal((10000, profile), TurnSetupService.FitTarget(edits, sizes, false, profile, 50, 10000, 900, 200));
        Assert.Equal((10000, profile), TurnSetupService.FitTarget(edits, sizes, true, profile, 50, 10000, 1000, 200));
    }

    [Fact]
    public void MediaFilteringKeepsTheLatestBatchAndAllReferencesWithoutTouchingOtherLanes()
    {
        List<ChatMessageData> history = Conversation(8);
        foreach (int i in new[] { 0, 1, 7 })
        {
            history[i].Content += $" [Attached image URL: View/me/{i}.png]";
            history[i].Media = [new() { Type = "url", Data = $"View/me/{i}.png" }];
        }
        history[7].Media.Add(new() { Type = "url", Data = "View/me/second.png" });
        ModelContextProfile profile = ModelContextProfile.Defaults;
        LLMModelInfo model = new() { Provider = "openai_api" };
        Assert.Same(history, TurnSetupService.FilterMedia(history, model, profile, false, out _));
        Assert.Same(history, TurnSetupService.FilterMedia(history, model, profile with { AutoCompact = false }, true, out _));
        Assert.Same(history, TurnSetupService.FilterMedia(history, null, profile, true, out _));
        List<ChatMessageData> api = TurnSetupService.FilterMedia(history, model, profile, true, out int omitted);
        Assert.Equal(2, omitted);
        Assert.Null(api[0].Media);
        Assert.Contains("View/me/0.png", api[0].Content);
        Assert.Equal(2, api[^1].Media.Count);
        Assert.Single(history[0].Media);
        model.Provider = "hartsy-local";
        Assert.Equal(2, TurnSetupService.FilterMedia(history, model, profile, false, out _)[^1].Media.Count);
        history.Add(Msg(8));
        model.Provider = "anthropic";
        Assert.Equal(2, TurnSetupService.FilterMedia(history, model, profile, true, out _)[7].Media.Count);
        model.Provider = "hartsy-local";
        Assert.All(TurnSetupService.FilterMedia(history, model, profile, false, out _), message => Assert.Null(message.Media));
        Assert.Equal(2, history[7].Media.Count);
    }

    [Fact]
    public void TrimmedLocalFollowupKeepsTheImageOnItsJoinedUserTurn()
    {
        List<ChatMessageData> fitted = [Msg(0), Msg(1, "assistant"), Msg(2), Msg(3)];
        fitted[0].Media = [new() { Type = "url", Data = "View/me/old.png" }];
        fitted[2].Media = [new() { Type = "url", Data = "View/me/portrait.png" }];
        fitted[3].Content = "Change the background to blue.";
        List<ChatMessageData> sent = TurnSetupService.PrepareFittedHistory(fitted, 2,
            new LLMModelInfo { Provider = "hartsy-local" }, ModelContextProfile.Defaults, true, out int omittedMedia);
        Assert.Equal(4, fitted.Count);
        Assert.Equal(3, sent.Count);
        Assert.Equal(1, omittedMedia);
        Assert.Null(sent[0].Media);
        Assert.Contains("2 earlier messages", sent[0].Content);
        Assert.DoesNotContain("2 earlier messages", fitted[0].Content);
        Assert.Equal("View/me/portrait.png", Assert.Single(sent[^1].Media).Data);
        Assert.Contains(fitted[3].Content, sent[^1].Content);
        Assert.Single(fitted[0].Media);
    }

    [Fact]
    public void CompareFitsEachLaneIndependentlyWithoutChangingSavedHistory()
    {
        List<ChatMessageData> history = Conversation(10);
        ModelContextProfile profile = ModelContextProfile.Defaults with { AutoCompact = false };
        (List<ChatMessageData> small, int omitted) = ChatEndpoints.FitCompareHistory(history, false, 1000, profile, 0, 0.25);
        (List<ChatMessageData> big, int bigOmitted) = ChatEndpoints.FitCompareHistory(history, false, 10000, profile, 0, 0.25);
        Assert.True(omitted > 0);
        Assert.Equal(0, bigOmitted);
        Assert.Equal(10, history.Count);
        Assert.Contains(history[^1].Content, small[^1].Content);
        Assert.Same(history, big);
        Assert.Throws<InvalidOperationException>(() => ChatEndpoints.FitCompareHistory(history, false, 100, profile, 100, 0.25, enforceWindow: true));
        Assert.NotNull(ChatEndpoints.FitCompareHistory(history, false, 100, profile, 100, 0.25).History);
    }

    [Fact]
    public void CompareRefusesWhenSummaryAndNewestCannotFitTogether()
    {
        List<ChatMessageData> history = [Msg(0), Msg(1)];
        Assert.Throws<InvalidOperationException>(() => ChatEndpoints.FitCompareHistory(history, true, 150, ModelContextProfile.Defaults, 0, 0.25, enforceWindow: true));
    }
    // Each message is 400 characters, which is 100 tokens. Its first two characters name it, so a test can tell which were kept.
    private static ChatMessageData Msg(int i, string role = "user") => new() { Role = role, Content = $"{i:D2}" + new string('x', 398) };

    private static List<ChatMessageData> Conversation(int count) => [.. Enumerable.Range(0, count).Select(i => Msg(i))];

    private static string Id(ChatMessageData m) => m.Content[..2];

    [Fact]
    public void KeepNewestTakesTheNewestThatFitAndAlwaysTheMustKeep()
    {
        List<long> sizes = [100, 100, 100, 100, 100];
        Assert.Equal(5, ContextBudget.KeepNewest(sizes, 500, 1));
        Assert.Equal(4, ContextBudget.KeepNewest(sizes, 499, 1));
        Assert.Equal(2, ContextBudget.KeepNewest(sizes, 250, 2));
        // The must-keep messages count even when they alone are over budget.
        Assert.Equal(3, ContextBudget.KeepNewest(sizes, 50, 3));
    }

    [Fact]
    public void KeepNewestStopsAtTheFirstThatDoesNotFit()
    {
        // The oldest is small enough, but a trimmed history is a run of the newest messages: a gap in the middle is never kept.
        Assert.Equal(1, ContextBudget.KeepNewest([10, 500, 100], 150, 1));
    }

    [Fact]
    public void AHistoryThatFitsIsReturnedAsItWas()
    {
        List<ChatMessageData> history = Conversation(5);
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(history, false, 10000, ModelContextProfile.Defaults, 0);
        Assert.Same(history, fitted);
    }

    [Fact]
    public void AnUnknownWindowTrimsNothing()
    {
        List<ChatMessageData> history = Conversation(20);
        Assert.Same(history, TurnSetupService.FitHistory(history, false, 0, ModelContextProfile.Defaults, 0));
    }

    [Fact]
    public void ATrimDropsAnUnpairedAnswerButRespectsTheRecentFloor()
    {
        List<ChatMessageData> edits = Conversation(9);
        for (int i = 1; i < edits.Count; i += 2)
        {
            edits[i].Role = "assistant";
        }
        // Eight rows fit. The first answer has lost its question.
        ModelContextProfile profile = ModelContextProfile.Defaults with { KeepRecentMessages = 4 };
        Assert.Equal(edits.Skip(2), TurnSetupService.FitHistory(edits, false, 1000, profile, 0));
        Assert.Equal(edits.Skip(1), TurnSetupService.FitHistory(edits, false, 1000, profile with { KeepRecentMessages = 8 }, 0));
        Assert.Equal(9, edits.Count);
        Assert.Equal("assistant", edits[1].Role);
    }

    [Fact]
    public void TheOldestMessagesGoFirstAndTheNewestStay()
    {
        // 10 messages of 100 tokens in a 1000-token window. The fit plans within 900 (a tenth is headroom), so 8 fit.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, ModelContextProfile.Defaults, 0);
        Assert.Equal(8, fitted.Count);
        Assert.Equal("02", Id(fitted[0]));
        Assert.Equal("09", Id(fitted[^1]));
    }

    [Fact]
    public void ASummaryAtTheFrontIsKeptWhateverTheRoomAndTheRestIsTrimmed()
    {
        List<ChatMessageData> history = Conversation(11);
        history[0] = new ChatMessageData { Role = "user", Content = CompactionPlanner.SummaryHeading + new string('s', 400 - CompactionPlanner.SummaryHeading.Length - 2) };
        // The summary takes 100 tokens; the rest have 799 tokens of room (900 planned, less the summary), so 7 of the 10 newest fit.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(history, true, 1000, ModelContextProfile.Defaults, 0);
        Assert.Equal(CompactionPlanner.SummaryHeading, fitted[0].Content[..CompactionPlanner.SummaryHeading.Length]);
        Assert.Equal(8, fitted.Count);
        Assert.Equal("10", Id(fitted[^1]));
        Assert.Equal("04", Id(fitted[1]));
    }

    [Fact]
    public void TheReplyReserveLeavesLessRoomForHistory()
    {
        ModelContextProfile reserved = ModelContextProfile.Defaults with { ReserveOutputTokens = 500 };
        // 900 planned less a 500-token reserve leaves 399 (one token kept back): the newest 3 messages of 100 tokens. The newest 4 do not fit with the reserve.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, reserved, 0);
        Assert.Equal(3, fitted.Count);
        Assert.Equal("07", Id(fitted[0]));
    }

    [Fact]
    public void TheInstructionsAndToolsTakeTheirRoomFirst()
    {
        // 600 tokens of instructions and tools leave 300 of the 900 planned for history. The keep-recent floor (4 messages, 400 tokens) does not fit that, so only
        // the newest message is held to; the room then keeps the newest 2 messages of 100 tokens.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, ModelContextProfile.Defaults, 600);
        Assert.Equal(2, fitted.Count);
        Assert.Equal("08", Id(fitted[0]));
    }

    [Fact]
    public void OnlyTheNewestMessageIsHeldToWhenTheKeptFloorCannotFit()
    {
        // The newest four alone are over the window, so only the newest message is held to (the last tier, which the caller announces): the newest 2 of
        // 100 tokens fit in the 299 that are left.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 300, ModelContextProfile.Defaults, 0);
        Assert.Equal(2, fitted.Count);
        Assert.Equal("08", Id(fitted[0]));
    }

    [Fact]
    public void ARoundsMessageCountsItsProseOnce()
    {
        // The request replays each round's text, and the content is those texts joined; the rounds' JSON is not sent, so it is not counted.
        ChatMessageData message = new()
        {
            Role = "assistant",
            Content = new string('x', 100) + new string('y', 100),
            Rounds =
            [
                new JObject { ["text"] = new string('x', 100), ["toolCallIds"] = new JArray() },
                new JObject { ["text"] = new string('y', 100), ["toolCallIds"] = new JArray() },
            ],
        };
        Assert.Equal(50, TurnSetupService.MessageTokens(message, 1000));
    }

    [Fact]
    public void WhenTheFixedPartsFillTheWindowOnlyTheNewestMessageIsSent()
    {
        // The instructions and tools alone (1000 tokens) fill this window, so no history fits. The smallest request is the newest message beside them, so
        // the older ones are left out of it (not sent whole, which would overflow by far more).
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, ModelContextProfile.Defaults, 1000);
        Assert.Single(fitted);
        Assert.Equal("09", Id(fitted[0]));
    }

    [Fact]
    public void AKeptSummaryAndTheUserMessageAfterItJoinIntoOneUserMessage()
    {
        // A trim can keep the summary (a user-role message) and then a user message; the request must not carry two user messages side by side.
        List<ChatMessageData> kept =
        [
            new() { Role = "user", Content = "[Summary]", Id = "s", Media = [new LLMMediaAttachment { Type = "url", Data = "a.png" }] },
            new() { Role = "user", Content = "newest question", Id = "q", Media = [new LLMMediaAttachment { Type = "url", Data = "b.png" }] },
            new() { Role = "assistant", Content = "answer", Id = "a" },
        ];
        List<ChatMessageData> joined = TurnSetupService.JoinUserRuns(kept);
        Assert.Equal(2, joined.Count);
        Assert.Equal("user", joined[0].Role);
        Assert.Equal("[Summary]\n\nnewest question", joined[0].Content);
        Assert.Equal("s", joined[0].Id);
        Assert.Equal(["a.png", "b.png"], joined[0].Media.Select(m => m.Data));
        Assert.Equal("assistant", joined[1].Role);
    }

    [Fact]
    public void TheRequestAlternatesRolesAfterTheNoticeIsAdded()
    {
        List<ChatMessageData> kept =
        [
            new() { Role = "user", Content = "[Summary]", Id = "s" },
            new() { Role = "user", Content = "question", Id = "q" },
        ];
        List<ChatMessageData> withNotice = TurnSetupService.WithOmittedNotice(TurnSetupService.JoinUserRuns(kept), 3);
        Assert.Single(withNotice);
        Assert.Contains("[Summary]", withNotice[0].Content);
        Assert.Contains("question", withNotice[0].Content);
    }

    [Fact]
    public void AMessageCountsItsCallsAndTheirCappedResults()
    {
        ChatMessageData message = new()
        {
            Role = "assistant",
            Content = new string('a', 40),
            ToolCalls = [new JObject { ["id"] = "c1", ["name"] = "read", ["arguments"] = new JObject(), ["result"] = new string('r', 5000) }],
        };
        int capped = TurnSetupService.MessageTokens(message, 1000);
        int uncapped = TurnSetupService.MessageTokens(message, 100000);
        Assert.True(capped < uncapped);
        Assert.True(capped >= (40 + 1000) / 4);
    }

    [Fact]
    public void AResultTextCountsOnlyWhatTheReplayCarries()
    {
        // A call saved with the exact text the model was shown replays that text capped, like any result: the whole text is not counted.
        ChatMessageData message = new()
        {
            Role = "assistant",
            Content = "",
            ToolCalls = [new JObject { ["id"] = "c1", ["name"] = "read", ["arguments"] = new JObject(), ["result"] = new JObject { ["success"] = true }, ["resultText"] = new string('r', 5000) }],
        };
        int tokens = TurnSetupService.MessageTokens(message, 1000);
        Assert.True(tokens < 300, $"expected about {(1000 + 14 + 30) / 4} tokens, got {tokens}");
    }

    [Fact]
    public void AToolResultReplaysOnlyUpToTheProfilesCap()
    {
        JObject call = new() { ["id"] = "c1", ["name"] = "read", ["arguments"] = new JObject(), ["result"] = new string('r', 2000) };
        ChatMessageData turn = new() { Role = "assistant", Content = "", ToolCalls = [call] };
        string replayed = ExtendedLLMInput.CreateFromHistory([turn], null, null, null, 300).Messages.Single(m => m.Role == "tool").Content;
        Assert.Equal(300 + "...[truncated]".Length, replayed.Length);
    }

    [Fact]
    public void MemoryRecallUsesTheBudgetItIsGiven()
    {
        List<MemoryNote> notes = [.. Enumerable.Range(0, 10).Select(i => new MemoryNote { Id = $"n{i}", Text = new string((char)('a' + i), 200), Kind = MemoryKinds.Fact, Created = "2026-01-01T00:00:00Z" })];
        Assert.False(MemoryRecall.NeedsRanking(notes, MemoryRecall.PromptBudgetChars));
        Assert.True(MemoryRecall.NeedsRanking(notes, 500));
        List<MemoryNote> chosen = MemoryRecall.Select(notes, new MemoryRecallRequest("", null, null, false, 500));
        Assert.True(chosen.Count < notes.Count);
        Assert.Equal(notes.Count, MemoryRecall.Select(notes, new MemoryRecallRequest("", null, null, false)).Count);
    }
}
