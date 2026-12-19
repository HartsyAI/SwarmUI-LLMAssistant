using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The keyword search behind <c>recall_history</c>, and when the tool is offered to a chat: only once the chat has a summary, and only when tools are on.</summary>
public class HistoryRecallTests
{
    private static JObject Message(string id, string role, string content) => new() { ["id"] = id, ["role"] = role, ["content"] = content };

    [Fact]
    public void TermsAreTheLowerCasedWordsOfTwoOrMoreLettersWithoutRepeats()
    {
        Assert.Equal(new[] { "calibration", "tokens", "42" }, HistoryRecall.Terms("Calibration, tokens and a 42: calibration").ToArray());
        Assert.Empty(HistoryRecall.Terms("a , !"));
    }

    [Fact]
    public void SearchFindsCoveredMessagesByWordWithoutCaseAndRanksThemByWordsThenNewest()
    {
        List<JObject> covered =
        [
            Message("m0", "user", "How does calibration work?"),
            Message("m1", "assistant", "Calibration uses tokens per character."),
            Message("m2", "user", "Unrelated text."),
            Message("m3", "assistant", "Tokens and calibration both matter here."),
        ];
        List<HistoryRecall.Hit> hits = HistoryRecall.Search(covered, "CALIBRATION tokens");
        Assert.Equal(new[] { "m3", "m1", "m0" }, hits.Select(h => h.MessageId).ToArray());
        Assert.Equal(2, hits[0].Score);
        Assert.Equal("assistant", hits[0].Role);
    }

    [Fact]
    public void SearchReturnsNothingForNoWordsOrNoMatch()
    {
        List<JObject> covered = [Message("m0", "user", "hello there")];
        Assert.Empty(HistoryRecall.Search(covered, "   "));
        Assert.Empty(HistoryRecall.Search(covered, "widget"));
    }

    [Fact]
    public void SearchKeepsTheLimitWithinOneAndTen()
    {
        List<JObject> covered = [.. Enumerable.Range(0, 15).Select(i => Message($"m{i}", "user", "word here"))];
        Assert.Equal(HistoryRecall.DefaultHits, HistoryRecall.Search(covered, "word").Count);
        Assert.Single(HistoryRecall.Search(covered, "word", 0));
        Assert.Equal(HistoryRecall.MaxHits, HistoryRecall.Search(covered, "word", 99).Count);
    }

    [Fact]
    public void AnExcerptIsCutAroundTheMatchAndMarkedWhereItWasCut()
    {
        string text = new string('a', 1500) + " needle " + new string('b', 1500);
        HistoryRecall.Hit hit = HistoryRecall.Search([Message("m0", "user", text)], "needle")[0];
        Assert.Contains("needle", hit.Excerpt);
        Assert.True(hit.Excerpt.Length <= HistoryRecall.ExcerptChars + 2);
        Assert.StartsWith("…", hit.Excerpt);
        Assert.EndsWith("…", hit.Excerpt);
    }

    [Fact]
    public void AChatIsOfferedTheRecallToolOnlyOnceItHasASummaryAndToolsAreOn()
    {
        JObject tool = new()
        {
            ["id"] = ToolConstants.RecallHistory,
            ["enabled"] = true,
        };
        JObject settings = new() { ["tools"] = new JObject { [ToolConstants.RecallHistory] = tool } };
        JObject thread = new()
        {
            ["messages"] = new JArray(Message("m0", "user", "a"), Message("m1", "assistant", "b")),
            ["activeLeafId"] = "m1",
        };
        List<JObject> none = RecallHistoryTool.WithRecallTool([], thread, settings, null, true);
        Assert.Empty(none);

        thread["messages"]![1]!["parentId"] = "m0";
        thread["compactions"] = new JArray(new CompactionRecord("c1", "m0", CompactionPlanner.Fingerprint([Message("m0", "user", "a")]), "summary", 1, 0, "model", "").ToJson());
        Assert.Single(RecallHistoryTool.WithRecallTool([], thread, settings, null, true));
        Assert.Empty(RecallHistoryTool.WithRecallTool([], thread, settings, null, false));

        thread["messages"]![0]!["content"] = "edited";
        Assert.Empty(RecallHistoryTool.WithRecallTool([], thread, settings, null, true));
        thread["messages"]![0]!["content"] = "a";
        tool["enabled"] = false;
        Assert.Empty(RecallHistoryTool.WithRecallTool([], thread, settings, null, true));
    }

    [Fact]
    public async Task TheToolRefusesToRunOutsideAChat()
    {
        RecallHistoryTool handler = new();
        JObject result = await handler.Execute(new ToolExecutionContext { Args = new JObject { ["query"] = "anything" } });
        Assert.False(result["success"]!.Value<bool>());
        Assert.Contains("chat", result["error"]!.ToString());
        Assert.Equal(ToolConstants.RecallHistory, handler.HandlerId);
        Assert.Equal(ToolRisk.Read, handler.Risk);
    }
}
