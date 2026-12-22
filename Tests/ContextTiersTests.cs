using HartsyInference.Engine.Requests;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>These tests temporarily replace the process-wide calibration file resolver.</summary>
[CollectionDefinition("Token calibration storage", DisableParallelization = true)]
public sealed class TokenCalibrationStorageCollection
{
}

/// <summary>The tiers of context control: a model's measured token rate, pruning old tool results to stubs (which keeps the reused prefix stable), and the
/// last tier that leaves the oldest messages out of one request with a notice.</summary>
[Collection("Token calibration storage")]
public class ContextTiersTests
{
    private static JObject Msg(int i, string role = "user", string content = "", JArray calls = null) => new()
    {
        ["id"] = i.ToString("00"),
        ["role"] = role,
        ["content"] = content,
        ["toolCalls"] = calls,
    };

    /// <summary>An assistant message that ran a read tool whose result is <paramref name="chars"/> long.</summary>
    private static JObject ReadTurn(int i, int chars) => Msg(i, "assistant", "reading", new JArray(new JObject
    {
        ["id"] = $"c{i}",
        ["name"] = "code_read",
        ["arguments"] = new JObject { ["path"] = $"src/{i}.js" },
        ["result"] = new string('r', chars),
    }));

    private static readonly string TestFile = Path.Combine(Path.GetTempPath(), "llma-tokens-" + Guid.NewGuid().ToString("N"), "tokens.json");

    [Fact]
    public void WithNoMeasurementTheUsualQuarterTokenPerCharacterApplies()
    {
        Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.RatioFor(null, "any"));
        Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.RatioFor(null, ""));
    }

    [Fact]
    public void ObservationsMoveTheRatioTowardWhatTheModelMeasuredAndStayInRange()
    {
        Assert.Equal(0.325, TokenCalibrationService.Blend(0.25, 0.5), 6);
        Assert.Equal(TokenCalibrationService.MaxTokensPerChar, TokenCalibrationService.Clamp(7.0));
        Assert.Equal(TokenCalibrationService.MinTokensPerChar, TokenCalibrationService.Clamp(0.01));
        Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.Clamp(double.NaN));
    }

    [Fact]
    public void AModelsMeasuredRateMovesByAMovingAverageAndGuessesAreNotLearned()
    {
        string root = Path.GetDirectoryName(TestFile);
        Func<User, string> saved = TokenCalibrationService.FileFor;
        try
        {
            // The file hook ignores the user here, so no account is needed: the ratios live in a temp file.
            TokenCalibrationService.FileFor = _ => TestFile;
            TokenCalibrationService.Observe(null, "qwen", 0, 1000);      // no prompt count: not learned
            TokenCalibrationService.Observe(null, "qwen", 500, 0);       // no sent size: not learned
            Assert.False(File.Exists(TestFile));
            Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.RatioFor(null, "qwen"));

            TokenCalibrationService.Observe(null, "qwen", 500, 1000);    // first measurement: 0.5
            Assert.Equal(0.5, TokenCalibrationService.RatioFor(null, "qwen"), 4);
            TokenCalibrationService.Observe(null, "qwen", 250, 1000);    // moves 30% of the way to 0.25
            Assert.Equal(0.425, TokenCalibrationService.RatioFor(null, "qwen"), 4);
            Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.RatioFor(null, "other-model"));
        }
        finally
        {
            TokenCalibrationService.FileFor = saved;
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void ADamagedRatioFileIsLearnedAgainRatherThanFailingAReply()
    {
        string root = Path.GetDirectoryName(TestFile);
        Func<User, string> saved = TokenCalibrationService.FileFor;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(TestFile, "{ not json");
            TokenCalibrationService.FileFor = _ => TestFile;
            Assert.Equal(TokenCalibrationService.DefaultTokensPerChar, TokenCalibrationService.RatioFor(null, "qwen"));
        }
        finally
        {
            TokenCalibrationService.FileFor = saved;
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void PruningStubsOnlyOldLargeResultsAndKeepsTheSavedChatAsItWas()
    {
        List<JObject> path = [Msg(0), ReadTurn(1, 5000), Msg(2, "user", "next"), ReadTurn(3, 100), Msg(4, "user", "later"), ReadTurn(5, 5000)];
        List<JObject> pruned = CompactionPlanner.Pruned(path, 3);

        // Message 1 is old and large: its result is a stub that names the tool and its size.
        JObject call = (JObject)pruned[1]["toolCalls"]![0]!;
        string stub = call["result"]!.ToString();
        Assert.Contains("code_read", stub);
        Assert.Contains("5,000 characters", stub);
        Assert.True(ExtendedLLMInput.ReplayedResultChars(call) < 500);

        // Message 3 is old but small: kept whole. Message 5 is past the watermark: kept whole too.
        Assert.Same(path[3], pruned[3]);
        Assert.Equal(5000, ((JObject)pruned[5]["toolCalls"]![0]!)["result"]!.ToString().Length);

        // The saved chat is untouched.
        Assert.Equal(5000, ((JObject)path[1]["toolCalls"]![0]!)["result"]!.ToString().Length);
    }

    [Fact]
    public void PruningDropsTheExactTextSoTheStubIsWhatIsReplayed()
    {
        JObject read = ReadTurn(1, 5000);
        ((JObject)read["toolCalls"]![0]!)[Services.ToolTurnRunner.ToolResultTextKey] = new string('x', 7000);
        List<JObject> pruned = CompactionPlanner.Pruned([read, Msg(2, "user", "next")], 0);

        JObject call = (JObject)pruned[0]["toolCalls"]![0]!;
        string replayed = ExtendedLLMInput.ReplayedResultText(call);
        Assert.Contains("removed to save room", replayed);
        Assert.DoesNotContain("xxxxx", replayed);
        // The stub states the size of the text the model was shown (7,000), not the serialized result's (5,000).
        Assert.Contains("7,000 characters", call["result"]!.ToString());
    }

    [Fact]
    public void ANegativeWatermarkPrunesNothingAndAMissingOneIsNotOnThePath()
    {
        List<JObject> path = [Msg(0), ReadTurn(1, 5000)];
        Assert.Same(path, CompactionPlanner.Pruned(path, -1));
        JObject thread = new() { ["pruneThrough"] = "zz", ["pruneTip"] = "01" };
        Assert.Equal(-1, CompactionPlanner.PruneIndex(thread, path));
        Assert.Equal(1, CompactionPlanner.PruneTipIndex(thread, path));
    }

    [Fact]
    public void AReplyBeforeTheStubsReportedASizeThatNoLongerDescribesWhatIsSent()
    {
        // Message 2 reported 9,000 tokens before the stubs; the tip of the stubs is 2, so that figure is not trusted and the estimate is made from the messages.
        JObject reported = Msg(2, "assistant", "ok");
        reported["meta"] = new JObject { ["usage"] = new JObject { ["contextTokens"] = 9000 } };
        List<JObject> path = [Msg(0), ReadTurn(1, 8000), reported, Msg(3, "user", "more")];
        (long tokens, bool fromReport) = CompactionPlanner.EstimateContext(path, null, 0, int.MaxValue, 0.25, pruneIndex: 1, pruneTipIndex: 2);
        Assert.False(fromReport);
        Assert.True(tokens < 9000);
    }

    [Fact]
    public void AStubbedPathIsEstimatedSmallerThanTheFullOne()
    {
        List<JObject> path = [Msg(0), ReadTurn(1, 20000), Msg(2, "user", "next"), Msg(3, "assistant", "a"), Msg(4, "user", "q")];
        long full = CompactionPlanner.EstimateContext(path, null, 0, int.MaxValue, 0.25, -1).Tokens;
        long stubbed = CompactionPlanner.EstimateContext(path, null, 0, int.MaxValue, 0.25, 1).Tokens;
        // A saved result replays at most 4,000 characters, so the full figure is about 1,000 tokens; its stub is a line.
        Assert.True(stubbed * 5 < full, $"stubbed {stubbed} should be well under full {full}");
    }

    [Fact]
    public void TheRatioSizesEveryEstimate()
    {
        JObject message = Msg(1, "user", new string('a', 400));
        Assert.Equal(100, CompactionPlanner.EstimateMessage(message));
        Assert.Equal(200, CompactionPlanner.EstimateMessage(message, 0.5));
        Assert.Equal(50, CompactionPlanner.EstimateMessage(message, 0.125));
        Assert.Equal(100, CompactionPlanner.Tokens(new string('a', 400)));
        Assert.Equal(200, CompactionPlanner.Tokens(new string('a', 400), 0.5));
    }

    [Fact]
    public void ARequestsSizeCountsItsInstructionsMessagesAndTools()
    {
        ExtendedLLMInput input = new()
        {
            SystemPrompt = new string('s', 100),
            Messages = [new LLMMessage { Role = "user", Content = new string('m', 50) }],
            Tools = [new JObject { ["name"] = "t" }],
        };
        long before = input.SentChars();
        Assert.Equal(100 + 50 + ContextWindowService.ToolDefinitionChars(input.Tools), before);
        long withRound = input.SentChars([new LLMMessage { Role = "tool", Content = new string('r', 30) }]);
        Assert.Equal(before + 30, withRound);
    }

    [Fact]
    public void ASystemPromptAlreadyInTheMessagesIsCountedOnce()
    {
        // Create and CreateFromHistory put the prompt into Messages as the system message; it must not be counted again from SystemPrompt.
        ExtendedLLMInput input = new()
        {
            SystemPrompt = new string('s', 100),
            Messages = [new LLMMessage { Role = "system", Content = new string('s', 100) }, new LLMMessage { Role = "user", Content = new string('m', 50) }],
        };
        Assert.Equal(150, input.SentChars());
    }

    [Fact]
    public void TheUsageOfARoundCarriesItsSizeAndSurvivesSaving()
    {
        LLMUsage usage = new();
        usage.Add(new TextUsage { PromptTokens = 800, CompletionTokens = 40 }, sentChars: 3200);
        JObject saved = usage.ToJson();
        Assert.Equal(800, saved["lastPromptTokens"]!.Value<long>());
        Assert.Equal(3200, saved["sentChars"]!.Value<long>());

        LLMUsage back = LLMUsage.FromJson(saved);
        Assert.Equal(800, back.LastPromptTokens);
        Assert.Equal(3200, back.LastSentChars);
    }

    [Fact]
    public void AnOmittedNoticeJoinsAUserMessageOrStandsAlone()
    {
        List<ChatMessageData> kept = [new() { Role = "user", Content = "latest" }];
        TurnSetupService.WithOmittedNotice(kept, 3);
        Assert.Single(kept);
        Assert.StartsWith("[3 earlier messages were left out", kept[0].Content);
        Assert.EndsWith("latest", kept[0].Content);

        List<ChatMessageData> startsWithAssistant = [new() { Role = "assistant", Content = "answer" }];
        TurnSetupService.WithOmittedNotice(startsWithAssistant, 1);
        Assert.Equal(2, startsWithAssistant.Count);
        Assert.Equal("user", startsWithAssistant[0].Role);
        Assert.StartsWith("[1 earlier message was left out", startsWithAssistant[0].Content);
    }

    [Fact]
    public void AModelWithAMeasuredRateFitsMoreTightly()
    {
        List<ChatMessageData> history = [.. Enumerable.Range(0, 10).Select(i => new ChatMessageData { Role = "user", Content = new string('x', 400) })];
        ModelContextProfile profile = ModelContextProfile.Defaults;
        // At a quarter token per character each message is 100 tokens; measured at half a token per character each is 200, so fewer fit the room.
        int quarter = TurnSetupService.FitHistory(history, false, 1500, profile, 0, 0.25).Count;
        int half = TurnSetupService.FitHistory(history, false, 1500, profile, 0, 0.5).Count;
        Assert.True(half < quarter, $"half {half} should keep fewer than quarter {quarter}");
    }
}
