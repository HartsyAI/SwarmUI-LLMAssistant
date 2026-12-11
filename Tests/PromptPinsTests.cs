using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>A chat keeps the notes block and date its instruction was first built with until the notes change, so its instruction text, the start of every
/// prompt, stays the same from turn to turn and the engine's held conversation stays a reusable prefix.</summary>
public class PromptPinsTests
{
    private static MemoryNoteSet Notes(params (string Id, string Text)[] notes)
    {
        MemoryNoteSet set = new();
        foreach ((string id, string text) in notes)
        {
            set.Notes.Add(new MemoryNote { Id = id, Text = text });
        }
        return set;
    }

    private static JObject Thread(string stamp) => new()
    {
        ["id"] = "t1",
        [ChatEndpoints.PromptPinsKey] = new JObject { ["stamp"] = stamp, ["userProfile"] = "- likes tabs", ["currentDate"] = "2026-12-10" },
    };

    [Fact]
    public void TheSameNotesInAnyOrder_HaveOneStamp()
    {
        Assert.Equal(MemoryService.NotesStamp(Notes(("a", "likes tabs"), ("b", "uses C#"))), MemoryService.NotesStamp(Notes(("b", "uses C#"), ("a", "likes tabs"))));
    }

    [Fact]
    public void AChangedAddedOrRemovedNote_ChangesTheStamp()
    {
        string before = MemoryService.NotesStamp(Notes(("a", "likes tabs")));

        Assert.NotEqual(before, MemoryService.NotesStamp(Notes(("a", "likes spaces"))));
        Assert.NotEqual(before, MemoryService.NotesStamp(Notes(("a", "likes tabs"), ("b", "uses C#"))));
        Assert.NotEqual(before, MemoryService.NotesStamp(Notes()));
    }

    [Fact]
    public void PinsAreUsedWhileTheNotesAreUnchanged()
    {
        Dictionary<string, string> pinned = ChatEndpoints.PinnedPromptVariables(Thread("s1"), "s1");

        Assert.NotNull(pinned);
        Assert.Equal("- likes tabs", pinned["userProfile"]);
        Assert.Equal("2026-12-10", pinned["currentDate"]);
    }

    [Fact]
    public void ChangedNotesOrAChatWithoutPins_ChooseAgain()
    {
        Assert.Null(ChatEndpoints.PinnedPromptVariables(Thread("s1"), "s2"));
        Assert.Null(ChatEndpoints.PinnedPromptVariables(new JObject { ["id"] = "t1" }, "s1"));
        Assert.Null(ChatEndpoints.PinnedPromptVariables(null, "s1"));
    }
}
