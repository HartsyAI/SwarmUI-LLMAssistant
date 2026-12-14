using Hartsy.Extensions.LLMAssistant.Services;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The approval mode a turn really runs under, given the model that answers it (see <see cref="ApprovalPolicy.ForModel"/>).</summary>
public class ApprovalModelTests
{
    [Theory]
    [InlineData("auto", true, false, "ask")]
    [InlineData("auto", true, true, "auto")]
    [InlineData("auto", true, null, "auto")]
    [InlineData("ask", true, false, "ask")]
    [InlineData("plan", true, false, "plan")]
    // Nothing offered: the model's lack of tool calling makes no difference, so the mode is kept.
    [InlineData("auto", false, false, "auto")]
    [InlineData("plan", false, false, "plan")]
    // A missing or unknown mode is the default, then tightened as usual.
    [InlineData(null, true, false, "ask")]
    [InlineData("bogus", true, true, "auto")]
    public void TheModeForAModelIsTightenedOnlyWhenItCannotCallTools(string requested, bool toolsOffered, bool? supportsTools, string expected)
    {
        Assert.Equal(expected, ApprovalPolicy.ForModel(requested, toolsOffered, supportsTools));
    }

    [Fact]
    public void PlanIsNeverLoosenedToAskForAModelWithoutToolCalling()
    {
        Assert.Equal("plan", ApprovalPolicy.ForModel("plan", toolsOffered: true, supportsTools: false));
    }
}
