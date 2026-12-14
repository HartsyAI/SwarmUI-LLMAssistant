using Hartsy.Extensions.LLMAssistant;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The reserve, tool-replay and memory fields of the per-model profile: defaults, the layers that set them, and what a bad value falls back to.</summary>
public class ContextProfileBudgetTests
{
    [Fact]
    public void TheDefaultsAreWhatEveryModelHadBefore()
    {
        ModelContextProfile profile = ContextProfileService.Resolve("any", new JObject());
        Assert.Equal(0, profile.ReserveOutputTokens);
        Assert.Equal(ToolConstants.MaxReplayedResultTextChars, profile.ToolReplayChars);
        Assert.Equal(MemoryRecall.PromptBudgetChars, profile.MemoryBudgetChars);
    }

    [Fact]
    public void AnAdminsEntryAndAChatOverrideSetTheFields()
    {
        JObject settings = new() { [ContextProfileService.ModelsKey] = new JObject { ["small"] = new JObject { ["reserveOutputTokens"] = 1024, ["toolReplayChars"] = 1500, ["memoryBudgetChars"] = 2000 } } };
        ModelContextProfile small = ContextProfileService.Resolve("small", settings);
        Assert.Equal((1024, 1500, 2000), (small.ReserveOutputTokens, small.ToolReplayChars, small.MemoryBudgetChars));
        Assert.Equal(ToolConstants.MaxReplayedResultTextChars, ContextProfileService.Resolve("other", settings).ToolReplayChars);

        JObject thread = new() { [ContextProfileService.ThreadKey] = new JObject { ["memoryBudgetChars"] = 9000 } };
        ModelContextProfile chat = ContextProfileService.Resolve("small", settings, thread);
        Assert.Equal(9000, chat.MemoryBudgetChars);
        Assert.Equal(1024, chat.ReserveOutputTokens);
    }

    [Theory]
    [InlineData("reserveOutputTokens", -1)]
    [InlineData("reserveOutputTokens", 200000)]
    [InlineData("toolReplayChars", 50)]
    [InlineData("toolReplayChars", 200000)]
    [InlineData("memoryBudgetChars", 100)]
    [InlineData("memoryBudgetChars", 500000)]
    public void AnOutOfRangeValueFallsBackToTheLayerBelow(string key, int value)
    {
        JObject settings = new() { [ContextProfileService.ModelsKey] = new JObject { ["m"] = new JObject { [key] = value } } };
        ModelContextProfile profile = ContextProfileService.Resolve("m", settings);
        Assert.Equal(ModelContextProfile.Defaults.ReserveOutputTokens, profile.ReserveOutputTokens);
        Assert.Equal(ModelContextProfile.Defaults.ToolReplayChars, profile.ToolReplayChars);
        Assert.Equal(ModelContextProfile.Defaults.MemoryBudgetChars, profile.MemoryBudgetChars);
    }

    [Fact]
    public void AWrongTypeIsIgnored()
    {
        JObject settings = new() { [ContextProfileService.ModelsKey] = new JObject { ["m"] = new JObject { ["memoryBudgetChars"] = "lots" } } };
        Assert.Equal(MemoryRecall.PromptBudgetChars, ContextProfileService.Resolve("m", settings).MemoryBudgetChars);
    }
}
