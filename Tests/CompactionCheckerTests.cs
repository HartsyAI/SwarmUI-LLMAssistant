using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The checker that every open task and touched file must still be named after a summary, and the one retry it allows when they are not.</summary>
public class CompactionCheckerTests
{
    [Fact]
    public async Task OversizedTranscriptUsesAdvertisedWindowWithoutClipping()
    {
        JObject thread = Thread(20);
        thread.Remove("todos");
        thread["messages"][0]["content"] = new string('x', 20_000) + " Reference ORCHID.";
        LLMModelInfo model = new() { Id = "model-a", ContextLength = 16_384 };
        (CompactionRecord record, _) = await CompactionService.SummarizeWithUpdateAsync(thread, null, model.Id, null,
            CancellationToken.None, (input, _) =>
            {
                Assert.False(input.EnableThinking);
                Assert.Contains("Reference ORCHID.", input.UserMessage);
                return Task.FromResult(new LLMGenerateResult("Reference ORCHID.", "", LLMGenerateResult.Stop));
            }, modelInfo: model);
        Assert.Contains("Reference ORCHID.", record.Summary);
        Assert.Null(thread[ContextProfileService.ThreadKey]);
    }

    [Fact]
    public async Task LongUserMessagesKeepExactReferencesEvenWhenTheModelReturnsNone()
    {
        JObject thread = Thread(20);
        thread.Remove("todos");
        string padding = new string('x', 800) + ". ";
        thread["messages"][0]["content"] = "Project ORCHID costs 12.50 euros. " + padding + "The reference is EGRET.";
        thread["messages"][1]["content"] = padding + "Assistant says WRONG.";
        thread["messages"][16]["content"] = padding + "Recent message LATER.";
        thread["messages"][2]["content"] = padding + "Ticket 51234 is open.";
        CompactionRecord record = await CompactionService.SummarizeAsync(thread, null, "model-a", null, CancellationToken.None,
            (_, _) => Task.FromResult(new LLMGenerateResult("None", "", LLMGenerateResult.Stop)));
        Assert.Contains("Project ORCHID costs 12.50 euros.", record.Summary);
        Assert.StartsWith("Earlier user excerpts", record.Summary);
        Assert.Contains("The reference is EGRET.", record.Summary);
        Assert.Contains("Ticket 51234 is open.", record.Summary);
        Assert.DoesNotContain("WRONG", record.Summary);
        Assert.DoesNotContain("LATER", record.Summary);
        Assert.DoesNotContain(padding, record.Summary);
    }

    [Fact]
    public async Task PlaceholderAloneCannotMarkMessagesAsSummarized()
    {
        JObject thread = Thread(20);
        thread.Remove("todos");
        await Assert.ThrowsAsync<SwarmUI.Utils.SwarmReadableErrorException>(() =>
            CompactionService.SummarizeAsync(thread, null, "model-a", null, CancellationToken.None,
                (_, _) => Task.FromResult(new LLMGenerateResult("None", "", LLMGenerateResult.Stop))));
        Assert.Null(thread["compactions"]);
    }

    [Fact]
    public void RepeatedSummariesKeepOnlyVerifiedPriorUserReferences()
    {
        JObject ticket = new() { ["role"] = "user", ["content"] = "Use ORCHID-742 for delivery." };
        string first = CompactionChecker.WithExcerpts("Delivery scheduled.", [ticket], 512, .25);
        Assert.Contains("ORCHID-742", first);
        string second = CompactionChecker.WithExcerpts("Shipped.", [], 512, .25, first + "\n> Invented FAKE-123.", [ticket]);
        Assert.Contains("ORCHID-742", second);
        Assert.DoesNotContain("FAKE-123", second);
        Assert.Equal("Shipped.", CompactionChecker.WithExcerpts("Shipped.", [], 512, .25, first, []));
        Assert.Equal("ORCHID-742 shipped.", CompactionChecker.WithExcerpts("ORCHID-742 shipped.", [], 512, .25, first, [ticket]));
    }

    [Fact]
    public void ExcerptsRespectLimitsAndAvoidRepeatingKnownReferences()
    {
        JObject message = new() { ["role"] = "user", ["content"] = new string('x', 600) + ". Delivery is on 2028-04-22. Name is IBIS." };
        string complete = "IBIS on 2028-04-22";
        Assert.Equal(complete, CompactionChecker.WithExcerpts(complete, [message], 512, 0.25));
        string nearLimit = new('z', 790);
        Assert.Equal(nearLimit, CompactionChecker.WithExcerpts(nearLimit, [message], 200, 0.25));
        string result = CompactionChecker.WithExcerpts("IBIS", [message, message], 200, 0.5);
        Assert.Equal(2, result.Split("Delivery is on 2028-04-22.").Length);
        Assert.DoesNotContain("Name is IBIS", result);
        Assert.True(result.Length <= 400);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongHistoryIsSummarizedInBoundedConsecutiveChunks(bool useResidentCache)
    {
        JObject thread = Thread(20);
        LLMModelInfo model = useResidentCache ? new LLMModelInfo
        {
            Id = "model-a", Provider = "hartsy-local", ContextLength = 65536,
            IsLoaded = true, ResidentKvTokens = 4096, RetriedUpload = true
        } : null;
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = useResidentCache ? 0 : 4096, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = message["id"] + ":" + new string('x', 3000);
        }
        string arguments = new string('a', 500) + "_TOOL_ARGUMENT_END";
        thread["messages"][1]["toolCalls"] = new JArray(new JObject
        {
            ["name"] = "code_read",
            ["arguments"] = new JObject { ["path"] = arguments },
            ["result"] = new JObject { ["success"] = true },
        });
        List<ExtendedLLMInput> calls = [];
        (CompactionRecord record, JObject update) = await CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (input, _) =>
        {
            calls.Add(input);
            return Task.FromResult(new LLMGenerateResult($"Write calibration tests; chunk {calls.Count}\nWORKING_MEMORY: {{\"decisions\":[\"step {calls.Count}\"]}}", "", LLMGenerateResult.Stop));
        }, modelInfo: model);
        Assert.Equal(useResidentCache ? 0 : 4096, thread[ContextProfileService.ThreadKey].Value<int>("contextWindow"));
        Assert.True(calls.Count > 1);
        Assert.All(calls, input => Assert.True(CompactionService.SummaryFitsWindow(4096, input.SentChars(), 0.25, input.MaxTokens)));
        Assert.DoesNotContain("Summary so far:", calls[0].UserMessage);
        Assert.Contains("Summary so far:", calls[1].UserMessage);
        for (int i = 0; i < 16; i++)
        {
            string marker = $"m{i}:";
            Assert.Single(calls.Where(input => input.UserMessage.Contains(marker)));
        }
        Assert.Single(calls.Where(input => input.UserMessage.Contains(arguments)));
        Assert.Equal("m15", record.UpToMessageId);
        Assert.Equal(16, record.MessageCount);
        Assert.Equal(CompactionPlanner.Fingerprint(ThreadStorageService.GetActivePath(thread).Take(16)), record.CoverHash);
        Assert.Equal(calls.Count, ((JArray)update["decisions"]).Count);
        Assert.Null(thread["compactions"]);
    }

    [Fact]
    public async Task IncrementalSummaryContinuesFromActivePriorSummary()
    {
        JObject thread = Thread(20);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 4096, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = message["id"] + ":" + new string('x', 3000);
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord prior = new("old", "m3", CompactionPlanner.Fingerprint(path.Take(4)), "older facts", 4, 0, "model-a", "");
        thread["compactions"] = new JArray(prior.ToJson());
        List<string> prompts = [];
        CompactionRecord record = await CompactionService.SummarizeAsync(thread, null, "model-a", null, CancellationToken.None, (input, _) =>
        {
            prompts.Add(input.UserMessage);
            return Task.FromResult(new LLMGenerateResult("Write calibration tests; ongoing facts", "", LLMGenerateResult.Stop));
        });
        Assert.True(prompts.Count > 1);
        Assert.Contains("older facts", prompts[0]);
        Assert.DoesNotContain("m0:", prompts[0]);
        Assert.Contains("m4:", prompts[0]);
        Assert.Equal("m15", record.UpToMessageId);
        Assert.Equal(CompactionPlanner.Fingerprint(path.Take(16)), record.CoverHash);
        Assert.Single((JArray)thread["compactions"]);
    }

    [Fact]
    public async Task FailedLaterChunkDoesNotMutateThread()
    {
        JObject thread = Thread(20);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 4096, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = new string('x', 3000);
        }
        string original = thread.ToString();
        int calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            if (++calls == 2) throw new InvalidOperationException("model failure");
            return Task.FromResult(new LLMGenerateResult("Write calibration tests", "", LLMGenerateResult.Stop));
        }));
        Assert.Equal(2, calls);
        Assert.Equal(original, thread.ToString());
    }

    [Fact]
    public async Task CancellationBetweenChunksLeavesTheThreadUnchanged()
    {
        JObject thread = Thread(20);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 4096, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = new string('x', 3000);
        }
        string original = thread.ToString();
        using CancellationTokenSource source = new();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, source.Token, (_, _) =>
        {
            calls++;
            source.Cancel();
            return Task.FromResult(new LLMGenerateResult("Write calibration tests", "", LLMGenerateResult.Stop));
        }));
        Assert.Equal(1, calls);
        Assert.Equal(original, thread.ToString());
    }

    [Fact]
    public async Task OneTurnTooBigFailsWithoutSummarizingOrMutating()
    {
        JObject thread = Thread(8);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 2048, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = new string('x', 6000);
        }
        string original = thread.ToString();
        int calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(new LLMGenerateResult("Write calibration tests", "", LLMGenerateResult.Stop));
        }));
        Assert.Equal(0, calls);
        Assert.Equal(original, thread.ToString());
    }

    [Fact]
    public async Task BoundedSummaryIncludesContentPastOldClipLimit()
    {
        JObject thread = Thread(8);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 8192, ["summaryMaxTokens"] = 500 };
        thread["messages"][0]["content"] = new string('x', 7000) + " END_SENTINEL";
        List<string> prompts = [];
        CompactionRecord record = await CompactionService.SummarizeAsync(thread, null, "model-a", null, CancellationToken.None, (input, _) =>
        {
            prompts.Add(input.UserMessage);
            return Task.FromResult(new LLMGenerateResult("Write calibration tests", "", LLMGenerateResult.Stop));
        });
        Assert.Contains(prompts, prompt => prompt.Contains("END_SENTINEL"));
        Assert.Equal("m3", record.UpToMessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultSummaryRefusesInputThatWouldBeClipped(bool toolArguments)
    {
        JObject thread = Thread(8);
        if (toolArguments)
        {
            thread["messages"][0]["toolCalls"] = new JArray(new JObject { ["name"] = "test", ["arguments"] = new JObject { ["value"] = new string('x', 350) + " END_SENTINEL" } });
        }
        else
        {
            thread["messages"][0]["content"] = new string('x', 6000) + " END_SENTINEL";
        }
        string original = thread.ToString();
        int calls = 0;
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(new LLMGenerateResult("summary", "", LLMGenerateResult.Stop));
        }));
        Assert.Contains("too long to summarize safely", error.Message);
        Assert.Equal(0, calls);
        Assert.Equal(original, thread.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedFirstSummaryNeverClaimsCoverage(bool bounded)
    {
        JObject thread = Thread(8);
        if (bounded) thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 8192, ["summaryMaxTokens"] = 500 };
        string original = thread.ToString();
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None,
            (_, _) => Task.FromResult(new LLMGenerateResult("partial summary", "", LLMGenerateResult.Length))));
        Assert.Contains("summary was cut off", error.Message);
        Assert.Equal(original, thread.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedCheckerRetryKeepsTheCompleteFirstSummary(bool bounded)
    {
        JObject thread = Thread(8);
        if (bounded) thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 8192, ["summaryMaxTokens"] = 500 };
        int calls = 0;
        (CompactionRecord record, JObject update) = await CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? new LLMGenerateResult("First complete summary\nWORKING_MEMORY: {\"goal\":\"ship it\"}", "", LLMGenerateResult.Stop)
                : new LLMGenerateResult("cut short", "", LLMGenerateResult.Length));
        });
        Assert.Equal(2, calls);
        Assert.Equal("First complete summary", record.Summary);
        Assert.Equal("ship it", update!["goal"]!.ToString());
    }

    [Fact]
    public async Task TruncatedChunkNeverClaimsCoverage()
    {
        JObject thread = Thread(20);
        thread[ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 4096, ["summaryMaxTokens"] = 500 };
        foreach (JObject message in ((JArray)thread["messages"]).OfType<JObject>())
        {
            message["content"] = new string('x', 3000);
        }
        string original = thread.ToString();
        int calls = 0;
        await Assert.ThrowsAnyAsync<Exception>(() => CompactionService.SummarizeWithUpdateAsync(thread, null, "model-a", null, CancellationToken.None, (_, _) =>
        {
            calls++;
            return Task.FromResult(new LLMGenerateResult("Write calibration tests", "", calls == 2 ? LLMGenerateResult.Length : LLMGenerateResult.Stop));
        }));
        Assert.Equal(2, calls);
        Assert.Equal(original, thread.ToString());
    }

    [Fact]
    public void ThePlannerPromptAsksForTheTemplateAndTheUpdate()
    {
        foreach (string heading in CompactionPlanner.SummaryHeadings)
        {
            Assert.Contains(heading, CompactionPlanner.SummarizerSystemPrompt);
        }
        Assert.Contains("WORKING_MEMORY:", CompactionPlanner.SummarizerSystemPrompt);
        Assert.Contains("exact names and identifiers", CompactionPlanner.SummaryPrompt(false));
        Assert.Contains("latest correction", CompactionPlanner.SummaryPrompt(true));
    }
}
