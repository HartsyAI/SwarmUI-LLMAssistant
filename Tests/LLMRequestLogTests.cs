using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using HartsyInference.Engine.Requests;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

// Swarm's log level and trackers are process-wide.
[CollectionDefinition(nameof(LLMRequestLogTests), DisableParallelization = true)]
[Collection(nameof(LLMRequestLogTests))]
public sealed class LLMRequestLogTests
{
    private static string[] Capture(Action send, Logs.LogLevel level = Logs.LogLevel.Verbose)
    {
        Logs.LogLevel previous = Logs.MinimumLevel;
        Logs.LogTracker tracker = Logs.Trackers[(int)Logs.LogLevel.Verbose];
        long start = tracker.LastSeq;
        try
        {
            Logs.MinimumLevel = level;
            send();
            lock (tracker.Lock)
            {
                return tracker.Messages.Where(m => m.Sequence > start && m.Message.StartsWith("[LLMAssistant]["))
                    .Select(m => m.Message).ToArray();
            }
        }
        finally
        {
            Logs.MinimumLevel = previous;
        }
    }

    private static string Part(string[] lines, string label)
    {
        string line = Assert.Single(lines, l => l.StartsWith($"[LLMAssistant][{label}]["));
        return line[(line.IndexOf(' ') + 1)..];
    }

    [Fact]
    public void NonVerboseRequestsNeverEnterSwarmsInMemoryTracker()
    {
        Assert.Empty(Capture(() =>
        {
            LLMRequestLog.Remote(1, false, new JObject { ["messages"] = new JArray() });
            LLMRequestLog.Local(2, "local.gguf", new TextRequest { Messages = [] });
        }, Logs.LogLevel.Debug));
    }

    [Fact]
    public void RemoteLogMatchesProviderPayloadAndSeparatesRequests()
    {
        RemoteOpenAILLMProvider provider = new()
        {
            SettingsRaw = new RemoteOpenAILLMProvider.RemoteOpenAILLMProviderSettings { Address = "http://localhost", ThinkingControl = "template" }
        };
        ExtendedLLMInput input = ExtendedLLMInput.Create("hello", "First line\nSecond line ☕", "sample");
        input.EnableThinking = false;
        input.Tools.Add(new JObject { ["id"] = "lookup", ["description"] = "Look up a topic." });
        input.ForceToolId = "lookup";
        JObject body = provider.BuildRequestBody(input, true);
        JObject expected = (JObject)body.DeepClone();
        string[] lines = Capture(() => LLMRequestLog.Remote(4, false, body));
        Assert.Equal(6, lines.Length);
        string id = Assert.Single(lines.Select(l => l.Split(']')[2]).Distinct());
        Assert.Matches(@"^\[[0-9a-f]{12}$", id);
        Assert.DoesNotContain(Capture(() => LLMRequestLog.Remote(4, false, body)), l => l.Contains(id));
        Assert.Contains("openai  |  backend 4", Part(lines, "Request"));
        Assert.Equal("#1\n    First line\n    Second line ☕", Part(lines, "SystemPrompt"));
        Assert.Contains("01  SYSTEM", Part(lines, "Messages"));
        Assert.Contains("02  USER\n        hello", Part(lines, "Messages"));
        Assert.Contains("\n      {", Part(lines, "Tools"));
        Assert.True(JToken.DeepEquals(expected["tools"], JArray.Parse(Part(lines, "Tools"))));
        Assert.Contains("enable_thinking", Part(lines, "Parameters"));
        Assert.Contains("tool_choice=", Part(lines, "Parameters"));
        Assert.DoesNotContain("messages=", Part(lines, "Parameters"));
        Assert.Equal(expected.ToString(Newtonsoft.Json.Formatting.None), Part(lines, "RawRequest"));
        Assert.True(JToken.DeepEquals(expected, body));
    }

    [Fact]
    public void MultiplePromptsAndUntrustedLinesStayInsideTheirEntries()
    {
        JObject body = JObject.Parse("""
            {"messages":[{"role":"system","content":"first"},{"role":"system","content":"second"},
                {"role":"user","content":"one\r\n[Warning] fake\r\u001b[31mred"}]}
            """);
        string[] lines = Capture(() => LLMRequestLog.Remote(1, false, body));
        Assert.Equal("\n    #1\n    first\n    \n    #2\n    second", Part(lines, "SystemPrompt"));
        Assert.Contains("see SystemPrompt #2", Part(lines, "Messages"));
        Assert.Contains("one\n        [Warning] fake\n        \\u001b[31mred", Part(lines, "Messages"));
        Assert.Equal("None", Part(lines, "Tools"));
        Assert.Equal("Defaults", Part(lines, "Parameters"));
        Assert.DoesNotContain('\n', Part(lines, "RawRequest"));
        Assert.All(lines, line => Assert.DoesNotContain('\u001b', line));
    }

    [Fact]
    public void RedactionKeepsTheOriginalRequestIntact()
    {
        JObject body = JObject.Parse("""
            {"messages":[{"role":"user","content":[{"type":"text","text":"keep me"},
                {"type":"image_url","image_url":{"url":"https://example.test/?signature=private"}},
                {"type":"image_url","image_url":{"url":"data:image/png;base64,private"}}]},
                {"role":"assistant","tool_calls":[{"function":{"arguments":"{\"api_key\":\"private\",\"query\":\"keep me\"}"}}]},
                {"role":"tool","content":"Authorization: Bearer private\n[Attached image URL: https://example.test/private]"}]}
            """);
        string original = body.ToString();
        string[] lines = Capture(() => LLMRequestLog.Remote(1, false, body));
        Assert.All(lines, line => Assert.DoesNotContain("private", line));
        Assert.Contains("keep me", Part(lines, "Messages"));
        Assert.Contains("[omitted media URL]", Part(lines, "Messages"));
        JToken messages = JObject.Parse(Part(lines, "RawRequest"))["messages"];
        JObject args = JObject.Parse(messages[1]["tool_calls"][0]["function"].Value<string>("arguments"));
        Assert.Equal("[redacted]", args.Value<string>("api_key"));
        Assert.Equal("keep me", args.Value<string>("query"));
        Assert.Equal("keep me", messages[0]["content"][0].Value<string>("text"));
        Assert.Equal(original, body.ToString());
    }

    [Fact]
    public void NativeLogUsesConvertedMessagesAndOmitsMediaBytes()
    {
        byte[] pixels = [1, 2, 3, 4, 5, 6];
        TextMessage message = new() { Role = TextRole.User, Content = "describe",
            Images = [new ImageData { Width = 2, Height = 1, Rgb = pixels }], Video = new VideoClip { Data = pixels } };
        TextRequest request = new()
        {
            Messages = [new TextMessage { Role = TextRole.System, Content = "guide" }, message,
                new TextMessage { Role = TextRole.Assistant, Content = "", ToolCalls =
                    [new NativeToolCall { Id = "call1", Name = "lookup", Arguments = """{"password":"private"}""" }] },
                new TextMessage { Role = TextRole.Tool, Content = "result", ToolCallId = "call1" }],
            Tools = [new ToolDefinition { Name = "lookup", Description = "Find a topic.", JsonSchema = """{"type":"object"}""" }],
            Temperature = null, MaxTokens = 456, EnableThinking = false, Device = "cpu"
        };
        string[] lines = Capture(() => LLMRequestLog.Local(7, "example.gguf", request));
        Assert.All(lines, line => Assert.DoesNotContain(Convert.ToBase64String(pixels), line));
        Assert.All(lines, line => Assert.DoesNotContain("private", line));
        Assert.Equal("#1\n    guide", Part(lines, "SystemPrompt"));
        Assert.Contains("03  ASSISTANT", Part(lines, "Messages"));
        Assert.Contains("04  TOOL\n        result", Part(lines, "Messages"));
        Assert.Contains("call1", Part(lines, "Messages"));
        Assert.Contains("MaxTokens=456", Part(lines, "Parameters"));
        Assert.Contains("EnableThinking=false", Part(lines, "Parameters"));
        Assert.DoesNotContain("Temperature", Part(lines, "Parameters"));
        Assert.Equal("object", JArray.Parse(Part(lines, "Tools"))[0]["JsonSchema"].Value<string>("type"));
        JToken raw = JObject.Parse(Part(lines, "RawRequest"));
        Assert.Equal(request.Tools[0].JsonSchema, raw["Tools"][0].Value<string>("JsonSchema"));
        Assert.Equal("describe", raw["Messages"][1].Value<string>("Content"));
        Assert.Equal("[omitted 6 bytes]", raw["Messages"][1]["Images"][0].Value<string>("Rgb"));
        Assert.Equal("call1", raw["Messages"][2]["ToolCalls"][0].Value<string>("Id"));
        Assert.Equal("call1", raw["Messages"][3].Value<string>("ToolCallId"));
        Assert.Equal(JTokenType.Null, raw["Temperature"].Type);
        Assert.Equal(request.MaxTokens, raw.Value<int>("MaxTokens"));
        Assert.False(raw.Value<bool>("EnableThinking"));
        Assert.Same(pixels, request.Messages[1].Images[0].Rgb);
    }
}
