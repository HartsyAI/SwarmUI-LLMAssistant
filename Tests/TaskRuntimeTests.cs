using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Usage;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class TaskRuntimeTests
{
    [Theory]
    [InlineData("chat")]
    [InlineData("assistant")]
    public void Shared_state_keys_preserve_case_even_when_the_store_lowercases_them(string scope)
    {
        string key = ScheduleStore.StateKey(scope, "Alice").ToLowerInvariant();
        Assert.NotEqual(key, ScheduleStore.StateKey(scope, "alice").ToLowerInvariant());
        Assert.NotEqual(ScheduleStore.StateKey("assistant", "Alice").ToLowerInvariant(), ScheduleStore.StateKey("chat", "Alice").ToLowerInvariant());
    }

    [Fact]
    public void Only_explicitly_referenced_shared_fields_are_exposed()
    {
        JObject task = JObject.Parse("{branches:[{when:{any:[{field:'chat.scene'},{field:'assistant.turn'}]}}]}");
        JObject source = JObject.Parse("{scene:'The tavern',turn:42,privateNote:'Never attach this'}");
        Assert.True(JToken.DeepEquals(JObject.Parse("{scene:'The tavern'}"), TaskRuntime.Referenced(task, "chat", () => source)));
        Assert.True(JToken.DeepEquals(JObject.Parse("{turn:42}"), TaskRuntime.Referenced(task, "assistant", () => source)));
        Assert.Empty(TaskRuntime.Referenced(new JObject(), "chat", () => throw new InvalidOperationException()));
    }

    [Fact]
    public void Model_rounds_respect_remaining_tokens_and_the_cost_of_the_prompt()
    {
        ModelPrice price = new(1, 2);
        Assert.Equal(10, TaskBudget.OutputAllowance(10, 100, 0, null, 0));
        Assert.Equal(25, TaskBudget.OutputAllowance(100, 25, 0, null, 0));
        Assert.Equal(0, TaskBudget.OutputAllowance(100, 100, 10, price, .000295m));
        Assert.Equal(2, TaskBudget.OutputAllowance(100, 100, 10, price, .000300m));
        Assert.Equal(0, TaskBudget.OutputAllowance(-1, 100, 0, null, 0));
    }

    [Fact]
    public void Event_filters_enforce_source_chat_subscription_and_chain_limits()
    {
        JObject task = JObject.Parse("{id:'b', enabled:true, task:{threadId:'chat',triggers:[{kind:'event',event:'message'},{kind:'event',event:'external',sourceId:'delivery'}]}}");
        JObject signal = JObject.Parse("{kind:'message',sourceId:'other'}");
        Assert.False(TaskEvents.Matches(task, signal));
        signal["sourceId"] = "chat";
        Assert.True(TaskEvents.Matches(task, signal));
        signal["kind"] = "external";
        Assert.False(TaskEvents.Matches(task, signal));
        signal["sourceId"] = "delivery";
        Assert.True(TaskEvents.Matches(task, signal));
        signal["path"] = new JArray("a", "b", "c");
        Assert.False(TaskEvents.Matches(task, signal));
        signal["path"] = new JArray(Enumerable.Range(1, 8));
        Assert.False(TaskEvents.Matches(task, signal));
        signal.Remove("path");
        task["enabled"] = false;
        Assert.False(TaskEvents.Matches(task, signal));
    }

    [Fact]
    public void A_queued_signal_cannot_start_a_newly_edited_definition()
    {
        JObject task = JObject.Parse("{id:'a', enabled:true, armedAt:'2026-11-02T03:02:00Z', task:{triggers:[{kind:'event',event:'batch'}]}}");
        JObject signal = JObject.Parse("{kind:'batch',at:'2026-11-02T03:01:00Z'}");
        Assert.False(TaskEvents.Matches(task, signal));
        signal["at"] = "2026-11-02T03:02:30Z";
        Assert.True(TaskEvents.Matches(task, signal));
    }

    [Fact]
    public void Results_keep_a_bounded_history_and_the_latest_notice()
    {
        JObject schedule = [];
        TaskRuntime.History(schedule, "notification", "Open the scene.");
        for (int n = 0; n < 60; n++)
        {
            TaskRuntime.History(schedule, "done", n.ToString());
        }
        Assert.Equal(50, schedule["history"].Count());
        Assert.Equal("59", schedule["history"][0].Value<string>("reason"));
        Assert.Equal("Open the scene.", schedule["notice"].Value<string>("reason"));
    }
}
