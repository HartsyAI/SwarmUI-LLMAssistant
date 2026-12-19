using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The checker that every open task and touched file must still be named after a summary, and the one retry it allows when they are not.</summary>
public class CompactionCheckerTests
{
    private static JObject OpenTodo(string content, string status = "pending") => new() { ["content"] = content, ["status"] = status };

    /// <summary>A linear chat of <paramref name="count"/> alternating messages, <c>m0</c> onward, with one open task on its task list.</summary>
    private static JObject Thread(int count)
    {
        JArray messages = [];
        for (int i = 0; i < count; i++)
        {
            messages.Add(new JObject
            {
                ["id"] = $"m{i}",
                ["parentId"] = i == 0 ? JValue.CreateNull() : $"m{i - 1}",
                ["role"] = i % 2 == 0 ? "user" : "assistant",
                ["content"] = $"text {i} " + new string('w', 200),
            });
        }
        return new JObject
        {
            ["messages"] = messages,
            ["activeLeafId"] = $"m{count - 1}",
            ["todos"] = new JArray(OpenTodo("Write calibration tests")),
        };
    }

    [Fact]
    public void AMissingTaskAndAMissingFileAreGaps()
    {
        List<string> gaps = CompactionChecker.Gaps("Goal\n- something else", [OpenTodo("Write calibration tests")], ["src/Parser.cs"]);
        Assert.Equal(new[] { "task: Write calibration tests", "file: src/Parser.cs" }, gaps.ToArray());
    }

    [Fact]
    public void ATaskQuotedOrMostlyWordedAndAFileByNameAreNamed()
    {
        Assert.Empty(CompactionChecker.Gaps("Open\n- write the calibration tests next.\nFiles\n- Parser.cs", [OpenTodo("Write calibration tests")], ["src/Parser.cs"]));
        // Two of the three longer words are enough: the summary need not copy the task word for word.
        Assert.True(CompactionChecker.NamesTask("Open: the accessibility test is still failing", "Fix the failing accessibility test"));
        Assert.False(CompactionChecker.NamesTask("Open: a test", "Fix the failing accessibility test"));
    }

    [Fact]
    public void AFileIsNamedByItsPathOrItsNameWithAnyCaseOrSlash()
    {
        Assert.True(CompactionChecker.NamesFile("Changed WorkingMemory.cs and more", "Services/Context/WorkingMemory.cs"));
        Assert.True(CompactionChecker.NamesFile("changed services\\context\\workingmemory.cs", "Services/Context/WorkingMemory.cs"));
        Assert.False(CompactionChecker.NamesFile("changed the parser", "Services/Context/WorkingMemory.cs"));
    }

    [Fact]
    public void TheRetryInstructionNamesEveryGap()
    {
        string text = CompactionChecker.RetryInstruction(["task: Write tests", "file: a.cs"]);
        Assert.Contains("task: Write tests", text);
        Assert.Contains("file: a.cs", text);
    }

    [Fact]
    public async Task ASummaryThatLeavesATaskOutIsAskedOnceMoreWithTheGapListed()
    {
        JObject thread = Thread(20);
        List<ExtendedLLMInput> seen = [];
        string[] answers =
        [
            "Goal\n- ship it\nOpen\n- none",
            "Goal\n- ship it\nOpen\n- write calibration tests after the parser\n\nWORKING_MEMORY: {\"goal\":\"ship it\"}",
        ];
        (CompactionRecord record, JObject update) = await CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (input, _) =>
        {
            seen.Add(input);
            return Task.FromResult(new LLMGenerateResult(answers[seen.Count - 1], "", LLMGenerateResult.Stop));
        });
        Assert.Equal(2, seen.Count);
        Assert.DoesNotContain("task: Write calibration tests", seen[0].UserMessage);
        Assert.Contains("task: Write calibration tests", seen[1].UserMessage);
        Assert.Contains("Open or Files section", seen[1].UserMessage);
        Assert.Equal("Goal\n- ship it\nOpen\n- write calibration tests after the parser", record.Summary);
        Assert.Equal("ship it", update!["goal"]!.ToString());
    }

    [Theory]
    [InlineData("", "First summary")]
    [InlineData("Write calibration tests", "Write calibration tests")]
    public async Task RetryKeepsUsableSummaryAndMemoryWhenMissingFromSecondAnswer(string retry, string expected)
    {
        int calls = 0;
        (CompactionRecord record, JObject update) = await CompactionService.SummarizeWithUpdateAsync(Thread(20), null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            string answer = calls++ == 0 ? "First summary\nWORKING_MEMORY: {\"goal\":\"ship it\"}" : retry;
            return Task.FromResult(new LLMGenerateResult(answer, "", LLMGenerateResult.Stop));
        });
        Assert.Equal(2, calls);
        Assert.Equal(expected, record.Summary);
        Assert.Equal("ship it", update!["goal"]!.ToString());
    }

    [Fact]
    public async Task ASecondSummaryThatStillLeavesOutAGapIsKeptAndNotAskedAThirdTime()
    {
        JObject thread = Thread(20);
        int calls = 0;
        (CompactionRecord record, JObject update) = await CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(new LLMGenerateResult("Goal\n- still nothing about the task", "", LLMGenerateResult.Stop));
        });
        Assert.Equal(2, calls);
        Assert.NotNull(record);
        Assert.Null(update);
    }

    [Fact]
    public async Task ASummaryThatNamesEverythingIsNotRetried()
    {
        JObject thread = Thread(20);
        int calls = 0;
        CompactionRecord record = await CompactionService.SummarizeAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(new LLMGenerateResult("Open\n- write calibration tests", "", LLMGenerateResult.Stop));
        });
        Assert.Equal(1, calls);
        Assert.NotNull(record);
    }

    [Fact]
    public void ThePlannerPromptAsksForTheTemplateAndTheUpdate()
    {
        foreach (string heading in CompactionPlanner.SummaryHeadings)
        {
            Assert.Contains(heading, CompactionPlanner.SummarizerSystemPrompt);
        }
        Assert.Contains("WORKING_MEMORY:", CompactionPlanner.SummarizerSystemPrompt);
    }
}
