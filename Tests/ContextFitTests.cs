using Hartsy.Extensions.LLMAssistant;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Fitting the history into the window: the newest messages that fit, a summary kept at the front, the reply's reserve, and the per-model replay and memory caps.</summary>
public class ContextFitTests
{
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
    public void TheOldestMessagesGoFirstAndTheNewestStay()
    {
        // 10 messages of 100 tokens in a 1000-token window: one token is kept back, so 9 fit.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, ModelContextProfile.Defaults, 0);
        Assert.Equal(9, fitted.Count);
        Assert.Equal("01", Id(fitted[0]));
        Assert.Equal("09", Id(fitted[^1]));
    }

    [Fact]
    public void ASummaryAtTheFrontIsKeptWhateverTheRoomAndTheRestIsTrimmed()
    {
        List<ChatMessageData> history = Conversation(11);
        history[0] = new ChatMessageData { Role = "user", Content = CompactionPlanner.SummaryHeading + new string('s', 400 - CompactionPlanner.SummaryHeading.Length - 2) };
        // The summary takes 100 tokens; the rest have 899 tokens of room, so 8 of the 10 newest fit.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(history, true, 1000, ModelContextProfile.Defaults, 0);
        Assert.Equal(CompactionPlanner.SummaryHeading, fitted[0].Content[..CompactionPlanner.SummaryHeading.Length]);
        Assert.Equal(9, fitted.Count);
        Assert.Equal("10", Id(fitted[^1]));
        Assert.Equal("03", Id(fitted[1]));
    }

    [Fact]
    public void TheReplyReserveLeavesLessRoomForHistory()
    {
        ModelContextProfile reserved = ModelContextProfile.Defaults with { ReserveOutputTokens = 500 };
        // 1000 tokens less a 500-token reserve and one token kept back leaves 499: 4 messages of 100 tokens.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, reserved, 0);
        Assert.Equal(4, fitted.Count);
        Assert.Equal("06", Id(fitted[0]));
    }

    [Fact]
    public void TheInstructionsAndToolsTakeTheirRoomFirst()
    {
        // 600 tokens of instructions and tools leave 399 for history: 3 messages of 100 tokens are kept, but the keep-recent floor (4) is never cut.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 1000, ModelContextProfile.Defaults, 600);
        Assert.Equal(4, fitted.Count);
    }

    [Fact]
    public void TheKeepRecentFloorStaysWhenTheRequestCannotFit()
    {
        // Floors alone are over the window, so nothing is trimmed below the newest four: the compaction check decides what happens next.
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(Conversation(10), false, 300, ModelContextProfile.Defaults, 0);
        Assert.Equal(4, fitted.Count);
        Assert.Equal("06", Id(fitted[0]));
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
