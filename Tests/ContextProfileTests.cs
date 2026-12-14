using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The per-model compaction profile: its layers, from the built-in default up to a chat's own override, and what a bad value falls back to.</summary>
public class ContextProfileTests
{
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
}
