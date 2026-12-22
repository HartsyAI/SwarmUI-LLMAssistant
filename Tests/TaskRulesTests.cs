using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class TaskRulesTests
{
    /// <summary>Fixed UTC clock for all scheduler operations.</summary>
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    private static JObject Request(string triggers) => new()
    {
        ["title"] = "Review",
        ["prompt"] = "Review the project",
        ["task"] = new JObject { ["triggers"] = JArray.Parse(triggers) }
    };

    private static (JObject Schedule, string Error) Build(JObject request, JObject existing = null, bool approved = false)
        => ScheduleRules.Build(request, existing, ScheduleSources.Assistant, "source", "ask",
            ["file_read", ToolConstants.TaskCreate, ToolConstants.SessionStart, ToolConstants.ScheduleCreate], Now, approved);

    private static JObject Branches(string condition) => new()
    {
        ["branches"] = new JArray(
            new JObject { ["when"] = JObject.Parse(condition), ["actions"] = JArray.Parse("[{kind:'pause'}]") },
            new JObject { ["actions"] = JArray.Parse("[{kind:'skip'}]") })
    };

    [Fact]
    public void An_assistant_needs_trusted_activation_and_gets_no_task_or_session_tools()
    {
        JObject request = Request("[{kind:'every',everyMinutes:30}]");
        request["enabled"] = true;
        request["approved"] = true;
        request["approvalMode"] = "auto";
        (JObject draft, string error) = Build(request);
        Assert.Null(error);
        Assert.False(draft.Value<bool>("enabled"));
        Assert.Null(draft["nextRunAt"]);
        (JObject active, _) = Build(request, approved: true);
        Assert.True(active.Value<bool>("enabled"));
        Assert.Equal("assistant", active["source"]);
        Assert.Equal("ask", active["approvalMode"]);
        Assert.Equal(["file_read"], active["toolIds"].Values<string>());
        Assert.Null(TaskRules.Enable(draft, Now));
        Assert.True(JToken.DeepEquals(active["nextRunAt"], draft["nextRunAt"]));
    }

    [Fact]
    public void Multiple_clocks_share_one_cadence_and_retain_their_anchors_after_edits()
    {
        JObject request = Request("[{kind:'every',everyMinutes:10},{kind:'every',everyMinutes:15},{kind:'at',at:'2026-12-02T10:12:00Z'}]");
        (JObject schedule, string error) = Build(request, approved: true);
        Assert.Null(error);
        Assert.Null(request["task"]["triggers"][0]["anchor"]);
        (List<DateTime> times, string issue) = TaskRules.Preview(schedule, Now, 5);
        Assert.Null(issue);
        Assert.Equal([10, 15, 20, 30, 40], times.Select(t => t.Minute));
        foreach (DateTime next in times)
        {
            Assert.Equal(next, ScheduleTrigger.ReadDate(schedule["nextRunAt"]));
            ScheduleRules.Advance(schedule, next.AddSeconds(3));
        }
        JObject reordered = Request("[{kind:'every',everyMinutes:15},{kind:'every',everyMinutes:10}]");
        (JObject edit, _) = ScheduleRules.Build(reordered, schedule, ScheduleSources.User, "", null, [], Now.AddMinutes(44));
        Assert.Equal(Now.AddMinutes(45), ScheduleTrigger.ReadDate(edit["nextRunAt"]));
    }

    [Fact]
    public void Toggling_a_reloaded_timer_keeps_its_definition_identical()
    {
        JObject request = Request("[{kind:'every',everyMinutes:10},{kind:'at',at:'2026-12-02T10:20:00Z'}]");
        (JObject schedule, _) = Build(request, approved: true);
        JObject stored = JObject.Parse(schedule.ToString());
        JObject edit = (JObject)stored.DeepClone();
        edit["enabled"] = false;
        (JObject toggled, string error) = ScheduleRules.Build(edit, stored, ScheduleSources.User, "", null, ["file_read"], Now.AddMinutes(3));
        Assert.Null(error);
        Assert.True(JToken.DeepEquals(stored["trigger"], toggled["trigger"]));
        Assert.True(JToken.DeepEquals(stored["task"], toggled["task"]));
        Assert.False(stored.Value<bool>("managedByUser"));
        Assert.False(toggled.Value<bool>("enabled"));
    }

    [Fact]
    public void An_event_remains_armed_after_the_last_timer_expires()
    {
        JObject request = Request("[{kind:'event',event:'batch'},{kind:'at',at:'2026-12-02T10:30:00Z'}]");
        (JObject schedule, string error) = Build(request, approved: true);
        Assert.Null(error);
        Assert.Equal(ScheduleDecision.Run, ScheduleRules.Decide(schedule, Now.AddMinutes(30)));
        ScheduleRules.Advance(schedule, Now.AddMinutes(30));
        Assert.True(schedule.Value<bool>("enabled"));
        Assert.Null(schedule["nextRunAt"]);
        Assert.Equal(ScheduleDecision.NotDue, ScheduleRules.Decide(schedule, Now.AddDays(1)));
        Assert.Contains("batch", TaskRules.Describe(schedule, Now));
        Assert.Empty(TaskRules.Preview(schedule, Now.AddDays(1), 5).Times);
    }

    [Fact]
    public void One_shot_tasks_stop_and_cannot_be_enabled_again_after_their_time()
    {
        (JObject schedule, _) = Build(Request("[{kind:'at',at:'2026-12-02T10:30:00Z'}]"), approved: true);
        ScheduleRules.Advance(schedule, Now.AddMinutes(30));
        Assert.False(schedule.Value<bool>("enabled"));
        Assert.NotNull(TaskRules.Enable(schedule, Now.AddHours(1)));
        Assert.False(schedule.Value<bool>("enabled"));
    }

    [Fact]
    public void Promptless_silent_branches_are_valid_but_cannot_invoke_a_model()
    {
        JObject request = Request("[{kind:'manual'}]");
        request.Remove("prompt");
        request["task"]["mode"] = "silent";
        Assert.NotNull(Build(request).Error);
        request["task"]["branches"] = JArray.Parse("[{actions:[{kind:'set',key:'n',value:1},{kind:'notify',text:'Ready'}]}]");
        Assert.Null(Build(request).Error);
        request["task"]["branches"][0]["actions"] = JArray.Parse("[{kind:'run',prompt:'Go'}]");
        Assert.NotNull(Build(request).Error);
        request["task"]["mode"] = "persistent";
        Assert.Null(Build(request).Error);
    }

    [Theory]
    [InlineData("{kind:'manual',event:'message'}")]
    [InlineData("{kind:'manual',sourceId:'chat1'}")]
    [InlineData("{kind:'idle',minutes:30,event:'reply'}")]
    [InlineData("{kind:'event',event:'batch',minutes:30}")]
    [InlineData("{kind:'event',event:'message',source:'chat1'}")]
    [InlineData("{kind:'every',everyMinutes:30,event:'state'}")]
    [InlineData("{kind:'cron',cron:'0 9 * * *',anchor:'2026-12-02T10:00:00Z'}")]
    [InlineData("{kind:'at',at:'2026-12-02T10:30:00Z',unknown:true}")]
    public void Unexpected_fields_are_rejected_for_both_task_trigger_forms(string json)
    {
        JObject request = Request($"[{json}]");
        request["task"]["threadId"] = "chat1";
        Assert.Contains("Unexpected trigger field", Build(request).Error);
        request["task"]["triggers"] = new JArray();
        request["trigger"] = JObject.Parse(json);
        Assert.Contains("Unexpected trigger field", Build(request).Error);
    }

    [Theory]
    [InlineData("{mode:'linked'}")]
    [InlineData("{conditions:[]}")]
    [InlineData("{branches:[{if:{ai:'Run?'},actions:[{kind:'run'}]}]}")]
    [InlineData("{triggers:[{kind:'event',event:'other'}]}")]
    [InlineData("{threadId:'chat1',triggers:[{kind:'event',event:'message',sourceId:'chat2'}]}")]
    [InlineData("{threadId:'chat1',triggers:[{kind:'event',event:'reply',sourceId:'chat2'}]}")]
    [InlineData("{triggers:[{kind:'event',event:'workspace'}]}")]
    [InlineData("{triggers:[{kind:'idle',minutes:1}]}")]
    [InlineData("{triggers:[{kind:'every',everyMinutes:4}]}")]
    [InlineData("{triggers:[{kind:'every',everyMinutes:99999999999999999999999}]}")]
    [InlineData("{policy:{maxRunsPerDay:0}}")]
    [InlineData("{policy:{maxCostPerDay:'10'}}")]
    [InlineData("{policy:{expiresAt:'tomorrow please'}}")]
    [InlineData("{branches:[{actions:[{kind:'run'},{kind:'pause'}]}]}")]
    [InlineData("{branches:[{actions:[{kind:'tool',toolId:'shell_exec'}]}]}")]
    [InlineData("{branches:[{actions:[{kind:'set',key:'__proto__',value:2}]}]}")]
    [InlineData("{branches:[{when:{any:[]},actions:[{kind:'skip'}]}]}")]
    [InlineData("{branches:[{when:{not:{ai:'Check'},ai:'Check'},actions:[{kind:'skip'}]}]}")]
    [InlineData("{branches:[{actions:[{kind:'skip'}]},{actions:[{kind:'run'}]}]}")]
    public void Invalid_requests_are_refused(string json)
    {
        JObject request = Request("[]");
        request["task"] = JObject.Parse(json);
        request["trigger"] = JObject.Parse("{kind:'every',everyMinutes:10}");
        Assert.NotNull(Build(request).Error);
    }

    [Fact]
    public void A_missing_or_mistyped_fact_never_authorizes_else()
    {
        JObject task = Branches("{not:{field:'event.count',op:'gt',value:1}}");
        foreach (string input in new[] { "{}", "{event:{count:'2'}}", "{event:{count:null}}" })
        {
            (int branch, JArray actions, string error) = TaskRules.Select(task, JObject.Parse(input));
            Assert.NotNull(error);
            Assert.Empty(actions);
            Assert.Equal(-1, branch);
        }
    }

    [Fact]
    public void Nested_rules_use_only_the_first_match_and_ask_for_ai_lazily()
    {
        JObject task = Branches("{all:[{field:'event.count',op:'gte',value:2},{any:[{not:{field:'state.seen',op:'exists'}},{ai:'Is this news?'}]}]}");
        Assert.Null(TaskRules.Validate(task));
        JObject facts = JObject.Parse("{event:{count:1},state:{seen:true}}");
        Assert.Equal(1, TaskRules.Select(task, facts, out string skipped).Branch);
        Assert.Null(skipped);
        facts["event"]["count"] = 2.0;
        Assert.NotNull(TaskRules.Select(task, facts, out string prompt).Error);
        Assert.Equal("Is this news?", prompt);
        facts["ai"] = new JObject { [prompt] = true };
        Assert.Equal(0, TaskRules.Select(task, facts).Branch);
        facts["ai"][prompt] = false;
        Assert.Equal(1, TaskRules.Select(task, facts).Branch);
        facts.Remove("state");
        Assert.Equal("pause", TaskRules.Select(task, facts).Actions[0]["kind"]);
    }

    [Fact]
    public void Else_if_and_no_match_are_distinct_from_the_default_action()
    {
        JObject task = Branches("{field:'event.text',op:'matches',value:'*HELLO?'}");
        task["branches"][1]["when"] = JObject.Parse("{field:'event.text',op:'contains',value:'hi'}");
        Assert.Equal(0, TaskRules.Select(task, JObject.Parse("{event:{text:'Hi hello!'}}")).Branch);
        Assert.Equal(1, TaskRules.Select(task, JObject.Parse("{event:{text:'Hi there'}}")).Branch);
        (int branch, JArray actions, string error) = TaskRules.Select(task, JObject.Parse("{event:{text:'bye'}}"));
        Assert.Equal(-1, branch);
        Assert.Empty(actions);
        Assert.Null(error);
        Assert.Equal("run", TaskRules.Select(new JObject(), new JObject()).Actions[0]["kind"]);
    }

    [Fact]
    public void Events_are_bound_to_the_selected_chat_and_ignore_stale_or_recursive_delivery()
    {
        JObject request = Request("[{kind:'event',event:'message'},{kind:'event',event:'state'}]");
        request["task"]["threadId"] = "chat1";
        (JObject task, _) = Build(request, approved: true);
        JObject signal = JObject.Parse("{kind:'message',sourceId:'chat1'}");
        signal["at"] = Now.AddMinutes(1);
        Assert.True(TaskEvents.Matches(task, signal));
        signal["sourceId"] = "chat2";
        Assert.False(TaskEvents.Matches(task, signal));
        signal["kind"] = "state";
        Assert.False(TaskEvents.Matches(task, signal));
        signal["sourceId"] = task["id"];
        Assert.True(TaskEvents.Matches(task, signal));
        signal["path"] = new JArray(task["id"]);
        Assert.False(TaskEvents.Matches(task, signal));
        signal["path"] = JArray.FromObject(Enumerable.Range(0, 8));
        Assert.False(TaskEvents.Matches(task, signal));
        signal["path"] = new JArray();
        task["armedAt"] = Now.AddMinutes(2);
        Assert.False(TaskEvents.Matches(task, signal));
    }
}
