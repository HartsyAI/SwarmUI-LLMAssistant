using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Tests.Fakes;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class AssistantTaskToolTests
{
    [Fact]
    public void New_task_handlers_are_opt_in_and_removed_from_every_session()
    {
        JObject defaults = ToolRegistryService.BuildDefaultTools();
        foreach (string id in ToolConstants.TaskIds)
        {
            Assert.Equal(id, defaults[id].Value<string>("handlerId"));
            Assert.False(defaults[id].Value<bool>("enabled"));
            Assert.DoesNotContain(id, ToolConstants.BuiltInIds);
            Assert.Contains(id, ScheduleRules.BarredFromTasks);
        }
        Assert.Empty(SessionManager.NarrowToolIds(ToolConstants.TaskIds, null, null, false));
        Assert.Equal(["title"], defaults[ToolConstants.TaskCreate]["parameters"]["required"].Values<string>());
        Assert.Null(defaults[ToolConstants.TaskCreate]["parameters"]["properties"]["id"]);
        Assert.NotNull(defaults[ToolConstants.TaskUpdate]["parameters"]["properties"]["id"]);
    }

    [Fact]
    public void Plan_can_read_task_state_but_cannot_write_it()
    {
        AssistantTaskTool tool = new(ToolConstants.TaskState);
        Assert.Equal(ToolRisk.Read, tool.RiskForCall(null, new JObject { ["id"] = "task" }));
        Assert.Equal(ToolRisk.Write, tool.RiskForCall(null, new JObject { ["id"] = "task", ["key"] = "step", ["value"] = 1 }));
    }

    [Fact]
    public async Task Unattended_activation_fails_closed_even_with_chat_grant_when_no_one_can_approve()
    {
        ToolApprovalGrants grants = new();
        grants.Add("user", "chat", ToolConstants.TaskCreate);
        ToolApprovalGate gate = new("auto", "user", "chat", new RecordingChatSink { CanApprove = false }, grants: grants);
        AssistantTaskTool tool = new(ToolConstants.TaskCreate);
        JObject args = new() { ["activate"] = true };
        Assert.False(tool.NeedsApproval(null, "chat", new JObject { ["activate"] = false }, gate));
        bool forceAsk = tool.NeedsApproval(null, "chat", args, gate);
        Assert.True(forceAsk);
        JObject refusal = await gate.CheckAsync(tool.HandlerId, tool.Risk, args, "id", CancellationToken.None, forceAsk);
        Assert.True(refusal.Value<bool>("denied"));
        Assert.True(gate.HasPriorCall);
    }

    [Fact]
    public void Automatic_activation_requires_a_clean_user_turn()
    {
        JObject message = new() { ["role"] = "user", ["id"] = "a", ["content"] = "Check every hour" };
        JObject thread = new() { ["messages"] = new JArray(message), ["activeLeafId"] = "a" };
        Assert.True(AssistantTaskTool.DirectRequest(thread));
        thread["mode"] = ThreadModes.Code;
        Assert.False(AssistantTaskTool.DirectRequest(thread));
        thread.Remove("mode");
        thread["workspace"] = "user:project";
        Assert.False(AssistantTaskTool.DirectRequest(thread));
        thread.Remove("workspace");
        message["kind"] = "session_report";
        Assert.False(AssistantTaskTool.DirectRequest(thread));
        message.Remove("kind");
        message["toolCalls"] = new JArray(new JObject { ["name"] = "file_read" });
        Assert.False(AssistantTaskTool.DirectRequest(thread));
        message.Remove("toolCalls");
        thread[ChatDocuments.ThreadFlag] = true;
        Assert.False(AssistantTaskTool.DirectRequest(thread));
    }

    [Fact]
    public void Ownership_requires_a_matching_chat_and_assistant_until_user_takeover()
    {
        JObject record = new()
        {
            ["source"] = "assistant", ["createdBy"] = "my-chat", ["assistantId"] = "my-assistant",
            ["task"] = new JObject { ["threadId"] = "my-chat" }
        };
        Assert.True(AssistantTaskTool.Owns(record, "my-chat", "my-assistant"));
        Assert.False(AssistantTaskTool.Owns(record, "other", "my-assistant"));
        Assert.False(AssistantTaskTool.Owns(record, "my-chat", "other"));
        record["managedByUser"] = true;
        Assert.False(AssistantTaskTool.Owns(record, "my-chat", "my-assistant"));
    }

    [Theory]
    [InlineData("""{"triggers":[{"kind":"event","event":"message","sourceId":"another-chat"}]}""")]
    [InlineData("""{"triggers":[{"kind":"event","event":"task"}]}""")]
    [InlineData("""{"triggers":[],"branches":[{"actions":[{"kind":"trigger","id":"other"}]}]}""")]
    [InlineData("""{"triggers":[],"branches":[{"when":{"any":[{"field":"assistant.notes","op":"exists"}]},"actions":[{"kind":"skip"}]}]}""")]
    [InlineData("""{"triggers":[],"branches":[{"actions":[{"kind":"set","scope":"assistant","key":"a","value":1}]}]}""")]
    public void Chat_tools_cannot_choose_other_event_sources_trigger_peers_or_write_shared_state(string json)
        => Assert.NotNull(AssistantTaskTool.ScopeError(JObject.Parse(json)));
}
