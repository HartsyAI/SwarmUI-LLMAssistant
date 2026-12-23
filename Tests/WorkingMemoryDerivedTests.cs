using Hartsy.Extensions.LLMAssistant.LLMs;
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
    public void CorrectedSceneDoesNotRepeatSupersededGeneratedDecisionsOnThisBranch()
    {
        JObject thread = Thread(12);
        JObject owner = WorkingMemory.WithPin(new JObject { ["decisions"] = new JArray("Owner canon") }, "m1", "user", "Pinned fact", true);
        thread[WorkingMemory.Key] = owner.DeepClone();
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        JObject first = new() { ["decisions"] = new JArray("Ana holds the key", "The door is locked") };
        JObject correction = new()
        {
            ["decisions"] = new JArray("Bo holds the key"),
            ["supersededDecisions"] = new JArray("Ana holds the key", "Owner canon", "Pinned fact"),
        };
        thread["compactions"] = new JArray(RecordWithUpdate(path, 3, first).ToJson(),
            (RecordWithUpdate(path, 7, correction) with { Id = "c2", Summary = "Ana handed the key to Bo." }).ToJson());

        string section = WorkingMemory.Render(WorkingMemoryService.Get(thread), [], []);
        Assert.DoesNotContain("Ana holds the key", section);
        Assert.Contains("Bo holds the key", section);
        Assert.Contains("The door is locked", section);
        Assert.Contains("Owner canon", section);
        Assert.Contains("Pinned fact", section);
        Assert.True(JToken.DeepEquals(owner, WorkingMemoryService.Stored(thread)));
        JObject edited = new() { ["decisions"] = new JArray("Bo has the key") };
        Assert.Null(WorkingMemoryService.SetGeneratedUpdate(thread, "c2", correction, edited));
        Assert.DoesNotContain("Ana holds the key", WorkingMemoryService.Get(thread)["decisions"]!.Values<string>());
        thread["activeLeafId"] = "m5";
        string before = WorkingMemory.Render(WorkingMemoryService.Get(thread), [], []);
        Assert.Contains("Ana holds the key", before);
        Assert.DoesNotContain("Bo holds the key", before);
    }

    [Fact]
    public void AllShortDecisionsOnTheActiveBranchFitWithoutStoredNotesOrPins()
    {
        JObject thread = Thread(12);
        thread[WorkingMemory.Key] = WorkingMemory.WithPin(new JObject { ["decisions"] = new JArray("Owner note") }, "m1", "user", "Pinned fact", true);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        string[] notes = [.. Enumerable.Range(1, WorkingMemory.MaxItems).Select(i => $"Fact {i}")];
        thread["compactions"] = new JArray(RecordWithUpdate(path, 3, new JObject { ["decisions"] = new JArray(notes) }).ToJson(),
            (RecordWithUpdate(path, 7, new JObject { ["decisions"] = new JArray("Other branch") }) with { Id = "c2" }).ToJson());
        thread["activeLeafId"] = "m5";
        ExtendedLLMInput input = ExtendedLLMInput.Create("Original transcript", CompactionPlanner.SummaryPrompt(true));
        (ExtendedLLMInput request, string[] offered) = CompactionService.WithEarlierDecisions(input, WorkingMemoryService.Generated(thread), ModelContextProfile.Defaults, 0.25);
        Assert.Equal(notes, offered);
        Assert.EndsWith(input.UserMessage, request.UserMessage);
        Assert.DoesNotContain("Owner note", request.UserMessage);
        Assert.DoesNotContain("Pinned fact", request.UserMessage);
        Assert.DoesNotContain("Other branch", request.UserMessage);
    }

    [Fact]
    public void SerializedDecisionBudgetCountsEscapesAndSkipsWholeNotesNewestFirst()
    {
        string[] notes = [.. Enumerable.Range(1, 4).Select(i => i + new string('"', WorkingMemory.MaxItemChars - 1))];
        JObject generated = new() { ["decisions"] = new JArray("Old", notes[0], notes[1], notes[2], notes[3]) };
        ExtendedLLMInput input = ExtendedLLMInput.Create("Transcript", "Summary prompt");
        (ExtendedLLMInput request, string[] offered) = CompactionService.WithEarlierDecisions(input, generated, ModelContextProfile.Defaults, 0.25);
        Assert.Equal(new[] { "Old", notes[2], notes[3] }, offered);
        Assert.True(new JArray(offered).ToString(Newtonsoft.Json.Formatting.None).Length <= CompactionService.DecisionJsonChars);
        Assert.Contains(new JArray(offered).ToString(Newtonsoft.Json.Formatting.None), request.UserMessage);
    }

    [Fact]
    public void OnlyExactShownDecisionsCanBeRetiredAcrossSummaryChunks()
    {
        JObject initial = new() { ["decisions"] = new JArray("A", "B", "Unshown", "C", "Ana holds the key") };
        ExtendedLLMInput input = ExtendedLLMInput.Create("Ana gives the key to Bo.", CompactionPlanner.SummaryPrompt(true));
        // Leave room for the four other decisions and the full reply, but no room for "Unshown".
        JObject shorter = new() { ["decisions"] = new JArray("A", "B", "C", "Ana holds the key") };
        ExtendedLLMInput fits = CompactionService.WithEarlierDecisions(input, shorter, ModelContextProfile.Defaults, 1).Input;
        ModelContextProfile profile = ModelContextProfile.Defaults with { ContextWindow = (int)fits.SentChars() + ModelContextProfile.Defaults.SummaryMaxTokens + 1 };
        (ExtendedLLMInput augmented, string[] offered) = CompactionService.WithEarlierDecisions(input, initial, profile, 1);
        Assert.True(CompactionService.SummaryFitsWindow(profile.ContextWindow, augmented.SentChars(), 1, profile.SummaryMaxTokens));
        Assert.Contains("supersededDecisions", augmented.SystemPrompt);
        Assert.EndsWith(input.UserMessage, augmented.UserMessage);
        Assert.DoesNotContain("Unshown", augmented.UserMessage);
        Assert.Equal(new[] { "A", "B", "C", "Ana holds the key" }, offered);
        JObject first = JObject.Parse("{decisions:['Bo holds the key'],supersededDecisions:['Ana holds the key','Unshown','a',42]}");
        JObject second = JObject.Parse("{decisions:['Key lost'],supersededDecisions:['Bo holds the key']}");
        JObject combined = WorkingMemory.MergeGenerated(null, first, offered);
        combined = WorkingMemory.MergeGenerated(combined, second, ["Bo holds the key"]);
        JObject replay = WorkingMemory.MergeGenerated(initial, combined, initial["decisions"]!.Values<string>().ToArray());
        Assert.Equal(new[] { "A", "B", "Unshown", "C", "Key lost" }, replay["decisions"]!.Values<string>());
    }

    [Fact]
    public void OptionalCorrectionsNeverCrowdOutTheTranscriptOrApplyWhenNoNotesWereShown()
    {
        JObject generated = new() { ["decisions"] = new JArray("Keep this") };
        ExtendedLLMInput input = ExtendedLLMInput.Create("Transcript", "Summary prompt");
        ModelContextProfile tiny = ModelContextProfile.Defaults with { ContextWindow = 1550 };
        (ExtendedLLMInput original, string[] shown) = CompactionService.WithEarlierDecisions(input, generated, tiny, 1);
        Assert.Same(input, original);
        Assert.Empty(shown);
        Assert.Same(input, CompactionService.WithEarlierDecisions(input, null, ModelContextProfile.Defaults, 1).Input);
        JObject update = new() { ["supersededDecisions"] = new JArray("Keep this") };
        Assert.True(JToken.DeepEquals(WorkingMemory.Normalize(generated), WorkingMemory.MergeGenerated(generated, update, shown)));
    }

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

    [Theory]
    [InlineData("constraints")]
    [InlineData("decisions")]
    [InlineData("errors")]
    [InlineData("preferences")]
    public void StoredNotesKeepTheirSlotsWhenGeneratedNotesFillTheList(string key)
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread[WorkingMemory.Key] = new JObject { [key] = new JArray("Owner chose Beta") };
        string[] generated = [.. Enumerable.Range(1, WorkingMemory.MaxItems).Select(i => $"Generated {i}")];
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7, new JObject { [key] = new JArray(generated) }).ToJson());
        JToken before = thread.DeepClone();
        JObject effective = WorkingMemoryService.Get(thread);
        Assert.Equal(generated.Skip(1).Prepend("Owner chose Beta"), effective[key]!.Values<string>());
        Assert.Contains("Owner chose Beta", WorkingMemory.Render(effective, [], []));
        Assert.True(JToken.DeepEquals(before, thread));
        thread["activeLeafId"] = "m4";
        Assert.Equal(new[] { "Owner chose Beta" }, WorkingMemoryService.Get(thread)[key]!.Values<string>());
    }

    [Fact]
    public void StoredNotesWinCaseInsensitiveDuplicatesAndCanUseEverySlot()
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        string[] owner = [.. Enumerable.Range(1, WorkingMemory.MaxItems).Select(i => $"Owner {i}")];
        thread[WorkingMemory.Key] = new JObject { ["decisions"] = new JArray(owner.SkipLast(1)) };
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7,
            new JObject { ["decisions"] = new JArray("Extra decision", "OWNER 1") }).ToJson());
        Assert.Equal(owner.SkipLast(1).Append("Extra decision"), WorkingMemoryService.Get(thread)["decisions"]!.Values<string>());
        thread[WorkingMemory.Key]!["decisions"] = new JArray(owner);
        Assert.Equal(owner, WorkingMemoryService.Get(thread)["decisions"]!.Values<string>());
    }

    [Fact]
    public void OwnersGoalOverridesActiveGeneratedGoal_AndBlankFallsBack()
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        thread["compactions"] = new JArray(RecordWithUpdate(path, 7,
            new JObject { ["goal"] = "generated goal", ["decisions"] = new JArray("generated decision") }).ToJson());
        thread[WorkingMemory.Key] = WorkingMemory.Normalize(new JObject { ["goal"] = "owner goal", ["decisions"] = new JArray("owner decision") });
        JObject effective = WorkingMemoryService.Get(thread);
        Assert.Equal("owner goal", effective["goal"]!.ToString());
        Assert.Equal(new[] { "owner decision", "generated decision" }, effective["decisions"]!.Values<string>());
        thread[WorkingMemory.Key]!["goal"] = "";
        Assert.Equal("generated goal", WorkingMemoryService.Get(thread)["goal"]!.ToString());
        thread["activeLeafId"] = "m4";
        Assert.Equal("", WorkingMemoryService.Get(thread)["goal"]!.ToString());
    }

    [Fact]
    public void OwnerGoalAndGeneratedDecisionCorrectionsBothApply()
    {
        JObject thread = Thread(12);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord first = RecordWithUpdate(path, 4,
            new JObject { ["goal"] = "generated old goal", ["decisions"] = new JArray("Ana holds key") });
        CompactionRecord second = RecordWithUpdate(path, 7,
            new JObject { ["goal"] = "generated new goal", ["decisions"] = new JArray("Bo holds key"), ["supersededDecisions"] = new JArray("Ana holds key") }) with { Id = "c2" };
        thread["compactions"] = new JArray(first.ToJson(), second.ToJson());
        thread[WorkingMemory.Key] = WorkingMemory.Normalize(new JObject { ["goal"] = "owner goal", ["decisions"] = new JArray("owner note") });
        JObject effective = WorkingMemoryService.Get(thread);
        Assert.Equal("owner goal", effective["goal"]!.ToString());
        Assert.Equal(new[] { "owner note", "Bo holds key" }, effective["decisions"]!.Values<string>());
        thread[WorkingMemory.Key]!["goal"] = "";
        effective = WorkingMemoryService.Get(thread);
        Assert.Equal("generated new goal", effective["goal"]!.ToString());
        Assert.Equal(new[] { "owner note", "Bo holds key" }, effective["decisions"]!.Values<string>());
        thread["activeLeafId"] = "m4";
        effective = WorkingMemoryService.Get(thread);
        Assert.Equal("generated old goal", effective["goal"]!.ToString());
        Assert.Equal(new[] { "owner note", "Ana holds key" }, effective["decisions"]!.Values<string>());
    }
}
