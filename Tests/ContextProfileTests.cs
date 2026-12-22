using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The per-model compaction profile: its layers, from the built-in default up to a chat's own override, and what a bad value falls back to.</summary>
public class ContextProfileTests
{
    [Fact]
    public void ExplicitWorkingWindowsReserveTheActualReplyButLegacyWindowsDoNot()
    {
        ModelContextProfile initial = ModelContextProfile.Defaults;
        JObject explicitGlobal = new() { ["parameters"] = new JObject { ["contextWindow"] = 8192 } };
        JObject explicitModel = new() { [ContextProfileService.ModelsKey] = new JObject { ["small"] = new JObject { ["contextWindow"] = 8192 } } };
        Assert.Equal(0, ContextProfileService.WithReplyReservation(initial, "small", new JObject(), null, 4096).ReserveOutputTokens);
        Assert.Equal(0, ContextProfileService.WithReplyReservation(initial, "small", explicitGlobal, null, 4096).ReserveOutputTokens);
        Assert.Equal(2048, ContextProfileService.WithReplyReservation(initial, "small", explicitModel, null, 2048).ReserveOutputTokens);
        Assert.Equal(4096, ContextProfileService.WithReplyReservation(initial, "small", explicitModel, null, 0).ReserveOutputTokens);
        Assert.Equal(5000, ContextProfileService.WithReplyReservation(initial with { ReserveOutputTokens = 5000 }, "small", explicitModel, null, 2048).ReserveOutputTokens);
        Assert.False(ContextProfileService.HasWorkingWindow("small", explicitGlobal, null));
        Assert.True(ContextProfileService.HasWorkingWindow("small", explicitModel, null));
        Assert.True(ContextProfileService.HasWorkingWindow("small", explicitGlobal, new JObject { [ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 4096 } }));
    }

    [Fact]
    public void SummaryRequestAccountsForInputAndOutputWithinConfiguredWindow()
    {
        Assert.True(CompactionService.SummaryFitsWindow(0, 10000, 0.25, 1500));
        Assert.True(CompactionService.SummaryFitsWindow(4096, 8000, 0.25, 1500));
        Assert.False(CompactionService.SummaryFitsWindow(2000, 8000, 0.25, 1500));
    }
    [Fact]
    public void WorkingWindowUsesChatThenModelThenGlobalThenAdvertised()
    {
        LLMs.LLMModelInfo model = new() { Id = "small", ContextLength = 262144 };
        JObject settings = new() { ["parameters"] = new JObject { ["contextWindow"] = 32768 },
            [ContextProfileService.ModelsKey] = new JObject { ["small"] = new JObject { ["contextWindow"] = 16384 } } };
        JObject chat = new() { [ContextProfileService.ThreadKey] = new JObject { ["contextWindow"] = 8192 } };
        Assert.Equal(8192, ContextWindowService.Resolve(model, settings, chat));
        Assert.Equal(16384, ContextWindowService.Resolve(model, settings));
        Assert.Equal(32768, ContextWindowService.Resolve(new LLMs.LLMModelInfo { Id = "other" }, settings));
        Assert.Equal(262144, ContextWindowService.Resolve(model, new JObject()));
        Assert.Equal(8192, ContextProfileService.CleanEntry((JObject)chat[ContextProfileService.ThreadKey]).Value<int>("contextWindow"));
        Assert.Empty(ContextProfileService.CleanEntry(new JObject { ["contextWindow"] = -1 }).Properties());
    }
    [Fact]
    public void BudgetSlicesExposeNamedValuesDirectly()
    {
        JObject budget = TurnSetupService.BuildBudget(8192, ModelContextProfile.Defaults, 0.25, 150, 50, "", [], 0, 0, [], false, 0, false);
        JArray slices = Assert.IsType<JArray>(budget["slices"]);
        Assert.Equal(6, slices.Count);
        Assert.All(slices, slice => Assert.IsType<JObject>(slice));
        JToken tools = slices.Single(slice => slice.Value<string>("name") == "toolDefinitions");
        Assert.Equal(50L, tools.Value<long>("wanted"));
        Assert.Equal(50L, tools.Value<long>("granted"));
    }

    [Fact]
    public void WithNothingSetEveryModelGetsTheValuesItAlwaysHad()
    {
        ModelContextProfile profile = ContextProfileService.Resolve("any-model", new JObject());
        Assert.Equal(new ModelContextProfile(true, CompactionPlanner.DefaultThreshold, CompactionPlanner.KeepRecentMessages, CompactionService.SummaryMaxTokens), profile);
        Assert.Equal(ModelContextProfile.Defaults, ContextProfileService.Resolve(null, null, null));
    }

    [Fact]
    public void TheGlobalParametersStillApplyToEveryModel()
    {
        JObject settings = new() { ["parameters"] = new JObject { ["compactThreshold"] = 0.6, ["autoCompact"] = false } };
        Assert.Equal(0.6, ContextProfileService.Resolve("a", settings).CompactThreshold);
        Assert.Equal(0.6, ContextProfileService.Resolve("b", settings).CompactThreshold);
        Assert.False(ContextProfileService.Resolve("b", settings).AutoCompact);
    }

    [Fact]
    public void AnAdminsModelEntryChangesOnlyThatModel()
    {
        JObject settings = new()
        {
            ["parameters"] = new JObject { ["compactThreshold"] = 0.7 },
            [ContextProfileService.ModelsKey] = new JObject { ["small"] = new JObject { ["keepRecentMessages"] = 2, ["summaryMaxTokens"] = 800, ["compactThreshold"] = 0.5 } },
        };
        ModelContextProfile small = ContextProfileService.Resolve("small", settings);
        Assert.Equal(2, small.KeepRecentMessages);
        Assert.Equal(800, small.SummaryMaxTokens);
        Assert.Equal(0.5, small.CompactThreshold);
        ModelContextProfile big = ContextProfileService.Resolve("big", settings);
        Assert.Equal(CompactionPlanner.KeepRecentMessages, big.KeepRecentMessages);
        Assert.Equal(CompactionService.SummaryMaxTokens, big.SummaryMaxTokens);
        Assert.Equal(0.7, big.CompactThreshold);
    }

    [Fact]
    public void AChatsOwnOverrideWinsOverTheModelAndTheGlobalSettings()
    {
        JObject settings = new()
        {
            ["parameters"] = new JObject { ["compactThreshold"] = 0.7 },
            [ContextProfileService.ModelsKey] = new JObject { ["m"] = new JObject { ["compactThreshold"] = 0.5, ["keepRecentMessages"] = 6 } },
        };
        JObject thread = new() { [ContextProfileService.ThreadKey] = new JObject { ["compactThreshold"] = 0.3 } };
        ModelContextProfile profile = ContextProfileService.Resolve("m", settings, thread);
        Assert.Equal(0.3, profile.CompactThreshold);
        Assert.Equal(6, profile.KeepRecentMessages);
    }

    [Theory]
    [InlineData("compactThreshold", 1.5)]
    [InlineData("compactThreshold", 0)]
    [InlineData("keepRecentMessages", 0)]
    [InlineData("keepRecentMessages", 1000)]
    [InlineData("summaryMaxTokens", 50)]
    public void AValueOutOfRangeFallsBackToTheLayerBelow(string key, double value)
    {
        JObject settings = new() { [ContextProfileService.ModelsKey] = new JObject { ["m"] = new JObject { [key] = value } } };
        ModelContextProfile profile = ContextProfileService.Resolve("m", settings);
        Assert.Equal(ModelContextProfile.Defaults, profile);
    }

    [Fact]
    public void AValueOfTheWrongTypeIsIgnoredNotThrownOn()
    {
        JObject settings = new()
        {
            ["parameters"] = new JObject { ["autoCompact"] = "sometimes", ["compactThreshold"] = "0.5" },
            [ContextProfileService.ModelsKey] = new JObject { ["m"] = new JObject { ["keepRecentMessages"] = "six" } },
        };
        Assert.Equal(ModelContextProfile.Defaults, ContextProfileService.Resolve("m", settings));
    }

    [Fact]
    public void CleanEntryKeepsOnlyKnownFieldsInRange()
    {
        JObject values = new()
        {
            ["autoCompact"] = false,
            ["compactThreshold"] = 0.42,
            ["keepRecentMessages"] = 8,
            ["summaryMaxTokens"] = 4000,
            ["reserveOutputTokens"] = 2048,
            ["toolReplayChars"] = 8000,
            ["memoryBudgetChars"] = 12000,
            ["nonsense"] = 1,
            ["compactThreshold2"] = 0.9,
        };
        JObject clean = ContextProfileService.CleanEntry(values);
        Assert.Equal(7, clean.Count);
        Assert.Equal(false, clean["autoCompact"].Value<bool>());
        Assert.Equal(0.42, clean["compactThreshold"].Value<double>());
        Assert.Equal(8, clean["keepRecentMessages"].Value<int>());
        Assert.Equal(4000, clean["summaryMaxTokens"].Value<int>());
        Assert.Equal(2048, clean["reserveOutputTokens"].Value<int>());
        Assert.Equal(8000, clean["toolReplayChars"].Value<int>());
        Assert.Equal(12000, clean["memoryBudgetChars"].Value<int>());
        JObject settings = new() { [ContextProfileService.ModelsKey] = new JObject { ["test"] = clean } };
        ModelContextProfile resolved = ContextProfileService.Resolve("test", settings);
        Assert.False(resolved.AutoCompact);
        Assert.Equal(0.42, resolved.CompactThreshold);
        Assert.Equal(8, resolved.KeepRecentMessages);
        Assert.Equal(4000, resolved.SummaryMaxTokens);
        Assert.Equal(2048, resolved.ReserveOutputTokens);
        Assert.Equal(8000, resolved.ToolReplayChars);
        Assert.Equal(12000, resolved.MemoryBudgetChars);
    }

    [Theory]
    [InlineData("autoCompact", "yes")]
    [InlineData("compactThreshold", 0)]
    [InlineData("compactThreshold", 1.5)]
    [InlineData("keepRecentMessages", 0)]
    [InlineData("keepRecentMessages", 65)]
    [InlineData("summaryMaxTokens", 199)]
    [InlineData("summaryMaxTokens", 8001)]
    [InlineData("reserveOutputTokens", -1)]
    [InlineData("toolReplayChars", 199)]
    [InlineData("memoryBudgetChars", 499)]
    public void CleanEntryDropsOutOfRangeAndWrongTypedValues(string key, object value)
    {
        JObject clean = ContextProfileService.CleanEntry(new JObject { [key] = value is string s ? s : JToken.FromObject(value) });
        Assert.Empty(clean);
    }

    [Fact]
    public void CleanEntryRoundsTheThresholdAndRejectsNull()
    {
        JObject clean = ContextProfileService.CleanEntry(new JObject { ["compactThreshold"] = 0.123456789, ["keepRecentMessages"] = JValue.CreateNull() });
        Assert.Equal(0.1235, clean["compactThreshold"].Value<double>());
        Assert.Single(clean);
        Assert.Empty(ContextProfileService.CleanEntry(null));
    }
}
