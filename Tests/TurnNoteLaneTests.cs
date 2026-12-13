using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>A compare lane carries its own turn note on a copy of the shared history, so the saved history and the other lanes are untouched.</summary>
public class TurnNoteLaneTests
{
    [Fact]
    public void TheNoteGoesOnACopyOfTheNewestUserMessageOnly()
    {
        List<ChatMessageData> shared = [new ChatMessageData { Role = "user", Content = "first" }, new ChatMessageData { Role = "assistant", Content = "reply" }, new ChatMessageData { Role = "user", Content = "second" }];
        List<ChatMessageData> copy = CodeModePromptService.WithTurnNote(shared, "NOTE");
        Assert.Equal("second\n\nNOTE", copy[2].Content);
        Assert.Equal("second", shared[2].Content);
        Assert.Equal("first", copy[0].Content);
        Assert.Same(shared[0], copy[0]);
    }

    [Fact]
    public void TwoLanesCanCarryDifferentNotes()
    {
        List<ChatMessageData> shared = [new ChatMessageData { Role = "user", Content = "hi" }];
        string auto = CodeModePromptService.WithTurnNote(shared, "auto note")[0].Content;
        string ask = CodeModePromptService.WithTurnNote(shared, "ask note")[0].Content;
        Assert.Equal("hi\n\nauto note", auto);
        Assert.Equal("hi\n\nask note", ask);
        Assert.Equal("hi", shared[0].Content);
    }

    [Fact]
    public void AnEmptyNoteLeavesTheHistoryAsItWas()
    {
        List<ChatMessageData> shared = [new ChatMessageData { Role = "user", Content = "hi" }];
        Assert.Equal("hi", CodeModePromptService.WithTurnNote(shared, null)[0].Content);
    }
}
