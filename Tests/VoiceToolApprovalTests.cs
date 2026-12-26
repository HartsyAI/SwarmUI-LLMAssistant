using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public sealed class VoiceToolApprovalTests
{
    private const string Owner = "voice-test";

    [Theory]
    [InlineData("allow", false)]
    [InlineData("deny", true)]
    [InlineData("allow_chat", true)]
    public async Task EachRequestOnlyAcceptsAnExplicitOneTimeApproval(string answer, bool denied)
    {
        PendingRequestRegistry<string> pending = new();
        ToolApprovalGrants grants = new();
        List<JObject> frames = [];
        VoiceWsSink sink = new(frame =>
        {
            frames.Add(frame);
            string key = frame["tool_approval"]["approvalId"].ToString();
            Assert.False(pending.TryResolve("another-user", key, "allow"));
            Assert.True(pending.TryResolve(Owner, key, answer));
            Assert.False(pending.TryResolve(Owner, key, "allow"));
            return Task.CompletedTask;
        }, () => true, []) { CanApprove = true };
        ToolApprovalGate gate = new(ApprovalModes.Ask, Owner, null, sink, pending, grants);
        for (int i = 0; i < 2; i++)
        {
            JObject result = await gate.CheckAsync("write", ToolRisk.Exec, new JObject { ["value"] = i }, $"c{i}", default);
            Assert.Equal(denied, result?["denied"]?.Value<bool>() == true);
            Assert.Equal(0, pending.Count);
        }
        Assert.Equal(2, frames.Count);
        Assert.NotEqual(frames[0]["tool_approval"]["approvalId"].ToString(), frames[1]["tool_approval"]["approvalId"].ToString());
        Assert.Equal(90_000, frames[0]["expiresInMs"].Value<int>());
        Assert.Equal("write", frames[0]["tool_approval"]["name"].ToString());
        Assert.Equal(1, frames[1]["tool_approval"]["arguments"]["value"].Value<int>());
        Assert.All(frames, frame => Assert.Null(frame["native_tool_call"]));
    }

    [Fact]
    public async Task ClosedSocketAndExpiredRequestsCannotAuthorizeATool()
    {
        PendingRequestRegistry<string> pending = new();
        string id = null;
        bool open = true;
        VoiceWsSink sink = new(frame =>
        {
            id = frame["tool_approval"]["approvalId"].ToString();
            return Task.CompletedTask;
        }, () => open, []) { CanApprove = true, ApprovalTimeout = TimeSpan.Zero };
        ToolApprovalGate gate = new(ApprovalModes.Ask, Owner, null, sink, pending);
        JObject result = await gate.CheckAsync("write", ToolRisk.Exec, [], "first", default);
        Assert.True(result["denied"].Value<bool>());
        Assert.NotNull(id);
        Assert.False(pending.TryResolve(Owner, id, "allow"));
        Assert.Equal(0, pending.Count);
        id = null;
        open = false;
        result = await gate.CheckAsync("write", ToolRisk.Exec, [], "next", default);
        Assert.True(result["denied"].Value<bool>());
        Assert.Null(id);
    }

    [Fact]
    public async Task InterruptedTurnDropsThePendingCall()
    {
        PendingRequestRegistry<string> pending = new();
        using CancellationTokenSource stop = new();
        string id = null;
        VoiceWsSink sink = new(frame =>
        {
            id = frame["tool_approval"]["approvalId"].ToString();
            return Task.CompletedTask;
        }, () => true, []) { CanApprove = true };
        ToolApprovalGate gate = new(ApprovalModes.Ask, Owner, null, sink, pending);
        Task<JObject> waiting = gate.CheckAsync("write", ToolRisk.Exec, [], "c", stop.Token);
        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, pending.Count);
        Assert.False(pending.TryResolve(Owner, id, "allow"));
    }

    [Fact]
    public async Task ExistingVoiceClientsNeverReceiveApprovalFramesAndReadPolicyIsPreserved()
    {
        VoiceWsSink sink = new(_ => throw new InvalidOperationException(), () => true, []);
        ToolApprovalGate gate = new(ApprovalModes.Auto, Owner, null, sink);
        Assert.False(sink.CanApprove);
        Assert.Null(await gate.CheckAsync("write", ToolRisk.Exec, [], "c1", default));
        Assert.True((await gate.CheckAsync("write", ToolRisk.Exec, [], "c2", default, forceAsk: true))["denied"].Value<bool>());
        VoiceWsSink interactive = new(_ => throw new InvalidOperationException(), () => true, []) { CanApprove = true };
        ToolApprovalGate ask = new(ApprovalModes.Ask, Owner, null, interactive);
        Assert.Null(await ask.CheckAsync("lookup", ToolRisk.Read, [], "c3", default));
    }
}
