using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Xunit;
using LocalSettings = Hartsy.Extensions.LLMAssistant.Backends.HartsyLocalLLMProvider.HartsyLocalLLMProviderSettings;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>A chat on the local engine is titled from its first message, with no model request that would evict the chat's held conversation.</summary>
public class TitleFromMessageTests
{
    [Theory]
    [InlineData("Fix the null check in the parser, please.", "Fix the null check in the parser, please")]
    [InlineData("Refactor this so the retry loop backs off exponentially and logs every failed attempt", "Refactor this so the retry loop backs off")]
    [InlineData("```csharp\nvar x = 1;\n```\nWhy does this throw?", "Why does this throw")]
    [InlineData("\n\n# Plan for the cache\nmore text", "Plan for the cache")]
    [InlineData("[Attached image URL: View/x.png]\nWhat is in it?", "What is in it")]
    public void TakesTheFirstLineOfProse(string message, string title)
    {
        Assert.Equal(title, ChatEndpoints.TitleFromMessage(message));
    }

    [Fact]
    public void StaysWithinTheCaps()
    {
        string title = ChatEndpoints.TitleFromMessage(string.Join(' ', Enumerable.Repeat("abcdefghij", 20)))!;

        Assert.True(title.Length <= ChatEndpoints.MessageTitleMaxChars);
        Assert.True(title.Split(' ').Length <= ChatEndpoints.MessageTitleMaxWords);
        Assert.Equal(ChatEndpoints.MessageTitleMaxChars, ChatEndpoints.TitleFromMessage(new string('a', 200))!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("```\nonly code\n```")]
    public void NothingToNameItBy_KeepsTheFallback(string message)
    {
        Assert.Null(ChatEndpoints.TitleFromMessage(message));
    }

    [Theory]
    [InlineData("first-message", false)]
    [InlineData("model", true)]
    [InlineData(" Model ", true)]
    [InlineData("", false)]
    public void TheLocalBackendAsksTheModelOnlyWhenSetTo(string setting, bool fromModel)
    {
        Assert.Equal(fromModel, HartsyLocalLLMProvider.TitlesFromModelFor(setting));
        Assert.Equal("first-message", new LocalSettings().ChatTitles);
    }
}
