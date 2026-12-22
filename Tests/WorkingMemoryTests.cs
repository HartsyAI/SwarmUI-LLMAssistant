using Hartsy.Extensions.LLMAssistant.Services.Context;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The working memory a chat keeps through compactions: its stored shape, what a summarizer's update adds, how it is rendered for the model, and the
/// reply's update read from the summarizer. Pure, except for the open-task filter, which reads only the thread it is given.</summary>
public class WorkingMemoryTests
{
    [Fact]
    public void NormalizeFillsEveryFieldDedupesKeepsNewestAndCutsLongText()
    {
        JObject memory = WorkingMemory.Normalize(new JObject
        {
            ["goal"] = new string('g', 1200),
            ["decisions"] = new JArray("A", "B", "a"),
            ["bogus"] = "dropped",
        });
        Assert.Equal(WorkingMemory.MaxGoalChars + " …[cut]".Length, memory["goal"]!.ToString().Length);
        Assert.Equal(new[] { "B", "a" }, memory["decisions"]!.Select(t => t.ToString()).ToArray());
        Assert.Empty(memory["constraints"]!);
        Assert.Empty(memory["commands"]!);
        Assert.Null(memory["bogus"]);
    }

    [Fact]
    public void NormalizeKeepsOnlyTheNewestItems()
    {
        JArray many = new();
        for (int i = 0; i < WorkingMemory.MaxItems + 5; i++)
        {
            many.Add($"item {i}");
        }
        JArray kept = (JArray)WorkingMemory.Normalize(new JObject { ["errors"] = many })["errors"]!;
        Assert.Equal(WorkingMemory.MaxItems, kept.Count);
        Assert.Equal("item 5", kept[0].ToString());
        Assert.Equal($"item {WorkingMemory.MaxItems + 4}", kept[^1].ToString());
    }

    [Fact]
    public void MergeReplacesTheGoalOnlyWhenTheUpdateGivesOneAndAddsListItemsWithoutRepeats()
    {
        JObject current = WorkingMemory.Normalize(new JObject { ["goal"] = "old goal", ["decisions"] = new JArray("use X") });
        JObject kept = WorkingMemory.Merge(current, new JObject());
        Assert.Equal("old goal", kept["goal"]!.ToString());

        JObject merged = WorkingMemory.Merge(current, new JObject { ["goal"] = "new goal", ["decisions"] = new JArray("use X", "use Y") });
        Assert.Equal("new goal", merged["goal"]!.ToString());
        Assert.Equal(new[] { "use X", "use Y" }, merged["decisions"]!.Select(t => t.ToString()).ToArray());
    }

    [Fact]
    public void MergeLeavesTheCommandsAndThePinsAlone()
    {
        JObject current = WorkingMemory.WithCommand(WorkingMemory.WithPin(WorkingMemory.Empty(), "m1", "user", "keep this", true), WorkingMemory.CommandFor("dotnet test", 0, true));
        JObject merged = WorkingMemory.Merge(current, new JObject { ["constraints"] = new JArray("no new packages") });
        Assert.Single(merged["commands"]!);
        Assert.Single(merged["pinned"]!);
        Assert.Equal("keep this", merged["pinned"]![0]!["text"]!.ToString());
    }

    [Fact]
    public void AnEmptyMemoryWithNoTasksOrFilesRendersNothing()
    {
        Assert.Equal("", WorkingMemory.Render(WorkingMemory.Empty(), [], []));
        Assert.Equal("", WorkingMemory.Render(null, null, null));
    }

    [Fact]
    public void RenderNamesTheGoalTheOpenTasksTheFilesAndTheNotes()
    {
        JObject memory = WorkingMemory.Normalize(new JObject
        {
            ["goal"] = "Ship the calibration fix",
            ["constraints"] = new JArray("keep the public API"),
            ["errors"] = new JArray("CS0103 in Parser.cs"),
            ["preferences"] = new JArray("short answers"),
        });
        memory = WorkingMemory.WithCommand(memory, WorkingMemory.CommandFor("dotnet test", 1, false));
        string text = WorkingMemory.Render(memory,
            [new JObject { ["content"] = "Write the tests", ["status"] = "in_progress" }],
            ["src/Parser.cs"]);
        Assert.StartsWith("# Working memory", text);
        Assert.Contains("Goal: Ship the calibration fix", text);
        Assert.Contains("- keep the public API", text);
        Assert.Contains("- [in_progress] Write the tests", text);
        Assert.Contains("- src/Parser.cs", text);
        Assert.Contains("- `dotnet test` -> failed (exit 1)", text);
        Assert.Contains("- CS0103 in Parser.cs", text);
        Assert.Contains("- short answers", text);
    }

    [Fact]
    public void RenderLeavesOutSectionsPastTheBudgetAndSaysSo()
    {
        JObject memory = WorkingMemory.Empty();
        JArray decisions = [];
        for (int i = 0; i < WorkingMemory.MaxItems; i++)
        {
            decisions.Add(new string((char)('a' + i % 26), WorkingMemory.MaxItemChars));
        }
        memory["decisions"] = decisions;
        memory["errors"] = new JArray(new string('e', WorkingMemory.MaxItemChars));
        memory["constraints"] = new JArray(new string('c', WorkingMemory.MaxItemChars));
        // Several long sections: the render stops before it passes the budget, and the note says some were left out.
        List<string> files = [.. Enumerable.Range(0, 60).Select(i => $"src/some/long/folder/name/file{i:D3}.cs")];
        string text = WorkingMemory.Render(memory, [], files);
        Assert.True(text.Length <= WorkingMemory.MaxRenderChars + 200);
        Assert.Contains("not shown", text);
    }

    [Fact]
    public void SplitUpdateReadsTheJsonAfterTheLastMarkerAndTheSummaryBeforeIt()
    {
        string summary = WorkingMemory.SplitUpdate("Goal\n- ship it\n\nWORKING_MEMORY: {\"goal\":\"ship it\",\"decisions\":[\"use X\"]}", out JObject update);
        Assert.Equal("Goal\n- ship it", summary);
        Assert.Equal("ship it", update!["goal"]!.ToString());
        Assert.Equal("use X", update["decisions"]![0]!.ToString());
    }

    [Fact]
    public void SplitUpdateAcceptsAFencedBlockAndIgnoresJsonThatIsNotAnObject()
    {
        string summary = WorkingMemory.SplitUpdate("Goal\n- a\nWORKING_MEMORY:\n```json\n{\"goal\":\"fenced\"}\n```", out JObject fenced);
        Assert.Equal("Goal\n- a", summary);
        Assert.Equal("fenced", fenced!["goal"]!.ToString());

        string broken = WorkingMemory.SplitUpdate("Goal\n- a\nWORKING_MEMORY: not json at all", out JObject none);
        Assert.Equal("Goal\n- a", broken);
        Assert.Null(none);
    }

    [Fact]
    public void SplitUpdateWithNoMarkerGivesTheWholeSummaryAndNoUpdate()
    {
        string summary = WorkingMemory.SplitUpdate("  Goal\n- a  ", out JObject update);
        Assert.Equal("Goal\n- a", summary);
        Assert.Null(update);
    }

    [Fact]
    public void PinningAddsRefreshesAndRemovesAndKeepsTheNewestTen()
    {
        JObject memory = WorkingMemory.Empty();
        for (int i = 0; i < WorkingMemory.MaxPinned + 2; i++)
        {
            memory = WorkingMemory.WithPin(memory, $"m{i}", "user", $"text {i}", true);
        }
        JArray pins = (JArray)memory["pinned"]!;
        Assert.Equal(WorkingMemory.MaxPinned, pins.Count);
        Assert.Equal("m2", pins[0]!["messageId"]!.ToString());

        JObject refreshed = WorkingMemory.WithPin(memory, "m5", "assistant", "new text", true);
        Assert.Equal(WorkingMemory.MaxPinned, refreshed["pinned"]!.Count());
        Assert.Equal("new text", refreshed["pinned"]!.Last()!["text"]!.ToString());

        JObject removed = WorkingMemory.WithPin(memory, "m5", "", "", false);
        Assert.DoesNotContain(removed["pinned"]!, p => p["messageId"]!.ToString() == "m5");
    }

    [Fact]
    public void CommandsKeepTheNewestFive()
    {
        JObject memory = WorkingMemory.Empty();
        for (int i = 0; i < WorkingMemory.MaxCommands + 3; i++)
        {
            memory = WorkingMemory.WithCommand(memory, WorkingMemory.CommandFor($"cmd {i}", i, true));
        }
        JArray commands = (JArray)memory["commands"]!;
        Assert.Equal(WorkingMemory.MaxCommands, commands.Count);
        Assert.Equal("cmd 3", commands[0]!["command"]!.ToString());
    }

    [Fact]
    public void OpenTasksLeaveOutTheCompletedOnes()
    {
        JObject thread = new()
        {
            ["todos"] = new JArray(
                new JObject { ["content"] = "a", ["status"] = "pending" },
                new JObject { ["content"] = "b", ["status"] = "completed" },
                new JObject { ["content"] = "c", ["status"] = "in_progress" }),
        };
        Assert.Equal(new[] { "a", "c" }, WorkingMemoryService.OpenTasks(thread).Select(t => t["content"]!.ToString()).ToArray());
        Assert.Empty(WorkingMemoryService.OpenTasks(new JObject()));
    }
}
