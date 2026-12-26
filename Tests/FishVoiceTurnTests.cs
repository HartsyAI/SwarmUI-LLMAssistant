using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.Services;
using HartsyInference.LLM.ChatTemplates;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class FishVoiceTurnTests
{
    private static ExtendedLLMInput Input() => new()
    {
        Model = "fixture",
        Tools = [new JObject { ["id"] = "lookup", ["name"] = "Visible label", ["parameters"] = new JObject { ["type"] = "object" } }]
    };

    private static FishThinkerReply Proposal(string value = "blue") => new("Checking.",
        [new ChatToolCall("call_0", "lookup", new JObject { ["key"] = value }.ToString(Newtonsoft.Json.Formatting.None))],
        40, false, false, false, 0);

    private static FishThinkerReply Answer(string text) => new(text, [], 3, false, false, false, 0);

    [Fact]
    public void ANewTurnKeepsVisibleHistoryAndReplacesInstructionsAndToolOffers()
    {
        List<ChatMessage> history = FishVoiceTurn.History("Current assistant", [
            new TextMessage { Role = TextRole.System, Content = "Earlier assistant" },
            new TextMessage { Role = TextRole.User, Content = "Find blue" },
            new TextMessage { Role = TextRole.Assistant, Content = "", ToolCalls = [new NativeToolCall { Id = "x", Name = "lookup" }] },
            new TextMessage { Role = TextRole.Tool, ToolCallId = "x", Content = "raw" },
            new TextMessage { Role = TextRole.Assistant, Content = "Blue", ReasoningContent = "private" }
        ]);
        Assert.Equal([ChatMessage.System("Current assistant"), ChatMessage.User("Find blue"), ChatMessage.Assistant("Blue")], history);
        Assert.Empty(FishVoiceTurn.History("", null));
    }

    [Theory]
    [InlineData("allow", 1)]
    [InlineData("deny", 0)]
    [InlineData("allow_chat", 0)]
    [InlineData("interrupt", 0)]
    public async Task VoiceApprovalControlsARealLoopAndInterruptionStopsReplay(string answer, int expected)
    {
        using CancellationTokenSource stop = new();
        PendingRequestRegistry<string> pending = new();
        List<JObject> frames = [];
        string id = null;
        VoiceWsSink sink = new(frame =>
        {
            frames.Add(frame);
            if (frame["tool_approval"] is JObject request)
            {
                id = request.Value<string>("approvalId");
                Assert.Equal("lookup", request.Value<string>("name"));
                Assert.Equal("blue", request["arguments"]["key"].ToString());
                if (answer == "interrupt") stop.Cancel();
                else Assert.True(pending.TryResolve("owner", id, answer));
            }
            return Task.CompletedTask;
        }, () => true, []) { CanApprove = true };
        ToolApprovalGate gate = new(ApprovalModes.Ask, "owner", null, sink, pending);
        int rounds = 0, invoked = 0;
        ToolTurnOutcome outcome = await FishVoiceTurn.RunResolvedAsync(Input(), "assistant", sink, new(),
            (options, text, _) =>
            {
                Assert.Contains("\"name\":\"lookup\"", Assert.Single(options.Tools).Json);
                FishThinkerReply reply = ++rounds == 1 ? Proposal() : Answer("Done.");
                text(reply.Text);
                return reply;
            }, stop.Token, async (call, token) =>
            {
                JObject denied = await gate.CheckAsync(call.Name, ToolRisk.Exec, JObject.Parse(call.Arguments), call.Id, token);
                if (denied is not null) return denied;
                token.ThrowIfCancellationRequested();
                invoked++;
                return new JObject { ["success"] = true };
            });

        Assert.NotNull(id);
        Assert.False(pending.TryResolve("owner", id, "allow"));
        Assert.Equal(0, pending.Count);
        Assert.Equal(expected, invoked);
        Assert.Single(frames, frame => frame["tool_approval"] is not null);
        Assert.Equal(answer == "interrupt" ? 1 : 2, rounds);
        Assert.Equal(answer == "interrupt" ? "cancelled" : null, outcome.StopReason);
        Assert.Equal(answer == "interrupt" ? "Checking." : "Checking.Done.", outcome.SpokenText);
        if (answer != "interrupt")
        {
            JObject result = (JObject)Assert.Single(outcome.ToolEvents)["result"];
            Assert.Equal(answer != "allow", result.Value<bool>("denied"));
        }
    }

    [Fact]
    public async Task ARepeatedProposalCannotRunAgain()
    {
        int invoked = 0;
        VoiceWsSink sink = new(_ => Task.CompletedTask, () => true, []);
        await Assert.ThrowsAsync<InvalidDataException>(() => FishVoiceTurn.RunResolvedAsync(Input(), "assistant", sink,
            new(), (_, _, _) => Proposal(), default, (_, _) =>
            {
                invoked++;
                return Task.FromResult(new JObject { ["success"] = true });
            }));
        Assert.Equal(1, invoked);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("malformed")]
    [InlineData("limited")]
    [InlineData("closed")]
    public async Task InvalidOrAbandonedRepliesNeverReleaseCalls(string reason)
    {
        bool open = true;
        int invoked = 0;
        VoiceWsSink sink = new(_ => Task.CompletedTask, () => open, []);
        Task<ToolTurnOutcome> run = FishVoiceTurn.RunResolvedAsync(Input(), "assistant", sink, new(), (_, _, _) =>
        {
            open = reason != "closed";
            return Proposal() with
            {
                TruncatedCall = reason == "partial", Malformed = reason == "malformed", ReachedTokenLimit = reason == "limited"
            };
        }, default, (_, _) =>
        {
            invoked++;
            return Task.FromResult(new JObject());
        });
        if (reason is "partial" or "malformed") await Assert.ThrowsAsync<InvalidDataException>(() => run);
        else Assert.Equal(reason == "closed" ? "cancelled" : "length", (await run).StopReason);
        Assert.Equal(0, invoked);
    }

    [Fact]
    public async Task NoToolTurnUsesOnlyTheSpokenModel()
    {
        List<JObject> frames = [];
        VoiceWsSink sink = new(frame => { frames.Add(frame); return Task.CompletedTask; }, () => true, []);
        ToolTurnOutcome answer = await FishVoiceTurn.RunResolvedAsync(new() { Model = "fixture" }, "assistant", sink,
            new(), (options, emit, _) =>
            {
                Assert.Empty(options.Tools);
                emit("A");
                emit("B");
                return Answer("AB");
            }, default, (_, _) => throw new InvalidOperationException("Unexpected tool dispatch."));
        Assert.Equal("AB", answer.SpokenText);
        Assert.Equal("AB", frames.Last()["full_text"].ToString());
        Assert.Null(answer.StopReason);
    }
}
