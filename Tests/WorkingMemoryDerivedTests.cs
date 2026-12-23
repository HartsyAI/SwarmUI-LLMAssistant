using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The summarizer's working-memory notes are read from the records that still apply to the chat's active path, so an edit or branch that drops the
/// messages a summary covers drops the notes it gave too. The chat's own stored notes are never touched by that.</summary>
public class WorkingMemoryDerivedTests
{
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
                ["content"] = $"text {i}",
            });
        }
        return new JObject { ["messages"] = messages, ["activeLeafId"] = $"m{count - 1}" };
    }

    private static CompactionRecord RecordWithUpdate(List<JObject> path, int anchorIndex, JObject update)
        => new("c1", path[anchorIndex]["id"]!.ToString(), CompactionPlanner.Fingerprint(path.Take(anchorIndex + 1)), "summary", anchorIndex + 1, 0, "m", "",
            WorkingMemoryUpdate: update);

    [Fact]
    public void AnUpdateAppliesWhileItsSummaryStillApplies()
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, new JObject { ["goal"] = "ship the parser" }).ToJson());
        Assert.Equal("ship the parser", WorkingMemoryService.Get(thread)["goal"]?.ToString());
    }

    [Fact]
    public void AnUpdateStopsApplyingWhenACoveredMessageIsEdited()
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, new JObject { ["goal"] = "ship the parser", ["decisions"] = new JArray("use X") }).ToJson());
        path[3]["content"] = "edited after the summary was written";
        Assert.Equal("", WorkingMemoryService.Get(thread)["goal"]?.ToString());
        Assert.Empty(WorkingMemoryService.Get(thread)["decisions"]!);
    }

    [Fact]
    public void StoredNotesStayWhenAnUpdateStopsApplying()
    {
        JObject thread = Thread(12);
        thread[WorkingMemory.Key] = WorkingMemory.Normalize(new JObject { ["goal"] = "the owner's own goal" });
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, new JObject { ["goal"] = "generated" }).ToJson());
        path[3]["content"] = "edited";
        Assert.Equal("the owner's own goal", WorkingMemoryService.Get(thread)["goal"]?.ToString());
        Assert.Equal("the owner's own goal", WorkingMemoryService.Stored(thread)["goal"]?.ToString());
    }

    [Fact]
    public void AnUpdateOnAnotherBranchDoesNotApplyHere()
    {
        // The record covers m0..m7 on the path; switching the active leaf to a shorter branch that does not reach m7 leaves it out.
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, new JObject { ["goal"] = "from the long branch" }).ToJson());
        thread["activeLeafId"] = "m4";
        Assert.Equal("", WorkingMemoryService.Get(thread)["goal"]?.ToString());
    }

    [Fact]
    public void GeneratedCorrectionsRejectStaleEditsAndStayScopedToTheirBranch()
    {
        JObject thread = Thread(12);
        thread[WorkingMemory.Key] = WorkingMemory.Normalize(new JObject { ["preferences"] = new JArray("owner note") });
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        JObject old = new() { ["decisions"] = new JArray("lantern is red", "lantern is blue") };
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, old).ToJson());
        JObject corrected = new() { ["decisions"] = new JArray("lantern is blue") };
        Assert.Null(WorkingMemoryService.SetGeneratedUpdate(thread, "c1", old, corrected));
        Assert.Equal(new[] { "lantern is blue" }, WorkingMemoryService.Get(thread)["decisions"]!.Values<string>());
        Assert.Equal("owner note", WorkingMemoryService.Stored(thread)["preferences"]![0]!.ToString());
        Assert.Contains("changed", WorkingMemoryService.SetGeneratedUpdate(thread, "c1", old, corrected));
        JObject saved = (JObject)thread["compactions"]![0]!["workingMemoryUpdate"]!.DeepClone();
        thread["activeLeafId"] = "m4";
        Assert.Contains("no longer apply", WorkingMemoryService.SetGeneratedUpdate(thread, "c1", saved, corrected));
        Assert.Empty(WorkingMemoryService.Get(thread)["decisions"]!);
        Assert.True(JToken.DeepEquals(saved, thread["compactions"]![0]!["workingMemoryUpdate"]));
    }
}
