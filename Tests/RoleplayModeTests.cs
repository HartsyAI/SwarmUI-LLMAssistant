using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class RoleplayModeTests
{
    [Fact]
    public void RoleplayIsOptInAndInheritedUnlessChildOverrides()
    {
        string key = Guid.NewGuid().ToString("N");
        JObject settings = new() { ["assistants"] = new JObject {
            [key + "p"] = new JObject { ["name"] = "Parent", ["roleplay"] = true },
            [key + "c"] = new JObject { ["name"] = "Child", ["extends"] = key + "p" },
            [key + "o"] = new JObject { ["name"] = "Override", ["extends"] = key + "p", ["roleplay"] = false },
            [key + "n"] = new JObject { ["name"] = "Normal" } } };
        Assert.True(AssistantResolver.Resolve(key + "p", null, settings).Roleplay);
        Assert.True(AssistantResolver.Resolve(key + "c", null, settings).Roleplay);
        Assert.False(AssistantResolver.Resolve(key + "o", null, settings).Roleplay);
        Assert.False(AssistantResolver.Resolve(key + "n", null, settings).Roleplay);
    }

    [Fact]
    public void SummaryUsesActiveAssistantWhenThreadIdIsNullOrEmpty()
    {
        string id = "r" + Guid.NewGuid().ToString("N");
        string off = "n" + Guid.NewGuid().ToString("N");
        JObject settings = new() { ["activeAssistantId"] = id, ["assistants"] = new JObject {
            [id] = new JObject { ["name"] = "Story", ["roleplay"] = true },
            [off] = new JObject { ["name"] = "Plain" } } };
        Assert.True(CompactionService.SummaryUsesRoleplay(new JObject(), null, settings));
        Assert.True(CompactionService.SummaryUsesRoleplay(new JObject { ["assistantId"] = "" }, null, settings));
        Assert.False(CompactionService.SummaryUsesRoleplay(new JObject { ["assistantId"] = off }, null, settings));
        Assert.False(CompactionService.SummaryUsesRoleplay(new JObject { ["mode"] = "code" }, null, settings));
    }

    [Fact]
    public void GuidanceAppliesOnlyToOptedInOrdinaryChat()
    {
        Assert.Contains("Do not decide the user character", TurnSetupService.RoleplayGuidance(new JObject(), true));
        Assert.Equal("", TurnSetupService.RoleplayGuidance(new JObject(), false));
        Assert.Equal("", TurnSetupService.RoleplayGuidance(new JObject { ["mode"] = "code" }, true));
        Assert.Equal("", TurnSetupService.RoleplayGuidance(new JObject { ["taskInCharacter"] = true }, true));
    }

    [Fact]
    public void SummaryRetainsContractAndAsksForStoryContinuity()
    {
        Assert.Equal(CompactionPlanner.SummarizerSystemPrompt, CompactionPlanner.SummaryPrompt(false));
        string prompt = CompactionPlanner.SummaryPrompt(true);
        foreach (string heading in CompactionPlanner.SummaryHeadings) Assert.Contains(heading, prompt);
        Assert.Contains("WORKING_MEMORY:", prompt);
        Assert.Contains("possessions", prompt);
        Assert.Contains("claims, theories and disputed details", prompt);
        Assert.Contains("user character", prompt);
        Assert.Contains("Leave unspecified locations, conditions, purposes and other details unspecified", prompt);
        Assert.Contains("retracted theories labeled as retracted", prompt);
        Assert.Contains("Apply these rules to the working-memory update too", prompt);
    }

    [Fact]
    public void TurnReminderIsScopedCopiedAndCounted()
    {
        string note = TurnSetupService.RoleplayTurnNote(new JObject(), true);
        Assert.Contains("not written by the user", note);
        Assert.Contains("Do not invent past events or contradict established facts; reflect events that change them", note);
        Assert.Contains("speech, thoughts, choices or actions", note);
        Assert.Null(TurnSetupService.RoleplayTurnNote(new JObject(), false));
        Assert.Null(TurnSetupService.RoleplayTurnNote(new JObject { ["mode"] = "code" }, true));
        Assert.Null(TurnSetupService.RoleplayTurnNote(new JObject { ["taskInCharacter"] = true }, true));
        List<LLMMediaAttachment> media = [new() { Type = "url", Data = "https://example.com/image.png" }];
        List<JObject> calls = [new JObject { ["name"] = "test", ["arguments"] = new JObject() }];
        List<ChatMessageData> original = [new() { Role = Roles.User, Content = "Look", Media = media }, new() { Role = Roles.Assistant, Content = "Wait", ToolCalls = calls }];
        List<ChatMessageData> copy = CodeModePromptService.WithTurnNote(original, note);
        Assert.Equal("Look", original[0].Content);
        Assert.Contains(note, copy[0].Content);
        Assert.Same(media, copy[0].Media);
        Assert.Same(calls, copy[1].ToolCalls);
        Assert.True(TurnSetupService.MessageTokens(copy[0], 1000) > TurnSetupService.MessageTokens(original[0], 1000));
        List<ChatMessageData> request = [original[0].Copy(), original[1].Copy()];
        CodeModePromptService.AddTurnNote(request, note);
        Assert.Equal(copy[0].Content, request[0].Content);
        Assert.Equal("Wait", request[1].Content);
        Assert.Equal("Look", original[0].Content);

        List<ChatMessageData> nearLimit = [new() { Role = Roles.Assistant, Content = new string('x', 500) }, new() { Role = Roles.User, Content = new string('y', 100) }];
        ModelContextProfile profile = ModelContextProfile.Defaults with { KeepRecentMessages = 1 };
        Assert.Equal(2, TurnSetupService.FitHistory(nearLimit, false, 200, profile, 0).Count);
        List<ChatMessageData> withNote = CodeModePromptService.WithTurnNote(nearLimit, note);
        Assert.Single(TurnSetupService.FitHistory(withNote, false, 200, profile, 0));
    }
}
