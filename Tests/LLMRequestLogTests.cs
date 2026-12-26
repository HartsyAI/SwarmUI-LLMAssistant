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

    private static JToken Part(string[] lines, string label)
    {
        string line = Assert.Single(lines, l => l.StartsWith($"[LLMAssistant][{label}]["));
        return JToken.Parse(line[(line.IndexOf(' ') + 1)..]);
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
        Assert.All(lines, line => Assert.DoesNotContain('\n', line));
        string id = Assert.Single(lines.Select(l => l.Split(']')[2]).Distinct());
        Assert.DoesNotContain(Capture(() => LLMRequestLog.Remote(4, false, body)), l => l.Contains(id));
        Assert.Equal(4, Part(lines, "Request").Value<int>("backendId"));
        Assert.Equal(input.SystemPrompt, Part(lines, "SystemPrompt")[0].Value<string>());
        Assert.True(JToken.DeepEquals(expected["messages"], Part(lines, "Messages")));
        Assert.True(JToken.DeepEquals(expected["tools"], Part(lines, "Tools")));
        Assert.True(JToken.DeepEquals(expected, Part(lines, "RawRequest")));
        Assert.True(JToken.DeepEquals(expected, body));
        expected.Remove("messages");
        expected.Remove("tools");
        Assert.True(JToken.DeepEquals(expected, Part(lines, "Parameters")));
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
        JToken messages = Part(lines, "RawRequest")["messages"];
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
            Tools = [new ToolDefinition { Name = "lookup", Description = "Find a topic." }],
            Temperature = null, MaxTokens = 456, EnableThinking = false, Device = "cpu"
        };
        string[] lines = Capture(() => LLMRequestLog.Local(7, "example.gguf", request));
        Assert.All(lines, line => Assert.DoesNotContain(Convert.ToBase64String(pixels), line));
        Assert.All(lines, line => Assert.DoesNotContain("private", line));
        Assert.Equal("guide", Part(lines, "SystemPrompt")[0].Value<string>());
        Assert.Equal("lookup", Part(lines, "Tools")[0].Value<string>("Name"));
        JToken raw = Part(lines, "RawRequest");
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
