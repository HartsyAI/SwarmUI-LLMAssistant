using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class ToolDiscoveryTests
{
    private static JObject Stock(string id) => (JObject)ToolRegistryService.BuildDefaultTools()[id];

    [Fact]
    public void WorkingWindowResidentTargetAndReplyAllConstrainTheShare()
    {
        Assert.Equal(1024, ToolDiscovery.Target(0, 0, 1024, 256));
        Assert.Equal(384, ToolDiscovery.Target(2048, 0, 1024, 256));
        Assert.Equal(1000, ToolDiscovery.Target(16000, 8192, 2048, 144));
        Assert.Equal(2048, ToolDiscovery.Target(64000, 0, 4096, 1000));
    }

    [Fact]
    public void DoesNotReplaceSmallCatalogsOrCollideWithCustomTools()
    {
        List<JObject> tools = [Stock("file_list")];
        Assert.Null(ToolDiscovery.Plan(tools, tools, "", 2048, .25, 8192, 512));
        tools.Add(new JObject { ["id"] = "FIND_TOOLS" });
        Assert.Null(ToolDiscovery.Plan(tools, [], "", 384, .25, 8192, 512));
    }

    [Fact]
    public void OnlyEnabledToolsBecomeAvailableAfterSearchAndOnlyNextRound()
    {
        JObject custom = new() { ["id"] = "custom", ["handlerId"] = "mcp" };
        JObject docs = Stock("swarm_docs");
        List<JObject> tools = [Stock("file_list"), docs, custom, Stock("recall_history"), Stock("skill")];
        ToolDiscovery plan = ToolDiscovery.Plan(tools, [tools[0], custom], "file_list", 2048, .25, 8192, 512);
        Assert.True(plan.Offered("custom"));
        Assert.True(plan.Offered("recall_history"));
        Assert.True(plan.Offered("skill"));
        Assert.True(plan.Offered("find_tools"));
        Assert.True(plan.Offered("file_list"));
        Assert.False(plan.Offered("swarm_docs"));
        Assert.False(plan.Search(new JObject { ["query"] = new string('a', 161) }).Value<bool>("success"));
        Assert.Empty((JArray)plan.Search(new JObject { ["query"] = "nonexistent" })["matches"]);
        List<JObject> initial = plan.Initial;
        Assert.Contains("swarm_docs", plan.Search(new JObject { ["query"] = "help" })["matches"].Values<string>());
        Assert.False(plan.Offered("swarm_docs"));
        ExtendedLLMInput next = new() { Tools = initial };
        plan.PrepareRound(next);
        Assert.Contains(docs, next.Tools);
        Assert.DoesNotContain(docs, initial);
        Assert.False(plan.Offered("web_search"));
        Assert.True(plan.Offered("swarm_docs"));
        Assert.Contains("Already available", plan.Search(new JObject { ["query"] = "swarm_docs" }).Value<string>("message"));
    }

    [Fact]
    public void OversizedOnlyMatchDoesNotAddAnEmptySearchCatalog()
    {
        JObject read = Stock("file_read");
        read["description"] = new string('r', 2100);
        List<JObject> tools = [read, new JObject { ["id"] = "custom", ["handlerId"] = "mcp" }];
        Assert.Null(ToolDiscovery.Plan(tools, tools, "file_read", 384, .25, 8192, 512));
        Assert.NotNull(ToolDiscovery.Plan(tools, tools, "hello", 384, .25, 8192, 512));
    }

    [Fact]
    public void ExactSearchRotatesLargeDefinitionsWithoutCuttingSchemas()
    {
        JObject read = Stock("file_read");
        JObject list = Stock("file_list");
        read["description"] = new string('r', 2100);
        list["description"] = new string('l', 2100);
        ToolDiscovery plan = ToolDiscovery.Plan([read, list], [list], "file_list", 384, .25, 8192, 512);
        Assert.True(plan.Offered("file_list"));
        Assert.True(plan.Search(new JObject { ["query"] = "file_read" }).Value<bool>("success"));
        ExtendedLLMInput next = new();
        plan.PrepareRound(next);
        Assert.Contains(read, next.Tools);
        Assert.False(plan.Offered("file_list"));
    }
}
