using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class ChatInstructionsTests
{
    [Theory]
    [InlineData("template", true)]
    [InlineData("template", false)]
    [InlineData("effort", true)]
    [InlineData("effort", false)]
    [InlineData("disabled", true)]
    [InlineData("template", null)]
    [InlineData("effort", null)]
    public void RemoteThinkingOnlyUsesConfiguredProtocol(string protocol, bool? enabled)
    {
        RemoteOpenAILLMProvider remote = new()
        {
            SettingsRaw = new RemoteOpenAILLMProvider.RemoteOpenAILLMProviderSettings { Address = "http://localhost", ThinkingControl = protocol }
        };
        ExtendedLLMInput input = ExtendedLLMInput.Create("hello");
        input.EnableThinking = enabled;
        JObject request = remote.BuildRequestBody(input, true);
        Assert.Equal(protocol == "template" ? enabled : null, request["chat_template_kwargs"]?.Value<bool?>("enable_thinking"));
        Assert.Equal(protocol == "effort" && enabled.HasValue ? (enabled.Value ? "high" : "none") : null, request.Value<string>("reasoning_effort"));
    }

    [Fact]
    public void RemoteReasoningPicksOneTextField()
    {
        JObject delta = new() { ["reasoning"] = "alternative", ["reasoning_content"] = "primary" };
        Assert.Equal("primary", RemoteOpenAILLMProvider.ReasoningDelta(delta));
        delta["reasoning_content"] = "";
        Assert.Equal("alternative", RemoteOpenAILLMProvider.ReasoningDelta(delta));
        delta["reasoning"] = new JObject();
        Assert.Null(RemoteOpenAILLMProvider.ReasoningDelta(delta));
    }

    [Fact]
    public void WinnerReportsSourceEvenWhenTheChildOverridesOnlyTheDefault()
    {
        string child = Guid.NewGuid().ToString("N");
        JObject settings = JObject.Parse("""
            { "assistants": { "parent": { "id": "parent", "instructions": { "chat": {
                "variants": [ { "matchKind": "exact", "match": "model", "text": "special" } ]
            } } } } }
            """);
        settings["assistants"][child] = new JObject { ["id"] = child, ["extends"] = "parent", ["instructions"] = new JObject { ["chat"] = "child default" } };
        ResolvedAssistant resolved = AssistantResolver.Resolve(child, null, settings);
        Assert.Equal("parent", resolved.Winner("chat", new LLMModelInfo { Id = "model" }).SourceId);
        Assert.Equal(child, resolved.Winner("chat", null).SourceId);
    }
}
