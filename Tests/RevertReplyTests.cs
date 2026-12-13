using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The revert route's reply. SwarmUI's API layer treats any reply with an <c>error</c> key as a failure, a null one included, so a successful
/// revert must carry none (found on a real run: every revert was logged and answered as an error).</summary>
public class RevertReplyTests
{
    [Fact]
    public void ASuccessfulRevert_HasNoErrorKey()
    {
        JObject reply = WorkspaceEndpoints.RevertReply(new(["a.py"], [], []));

        Assert.True(reply.Value<bool>("success"));
        Assert.False(reply.ContainsKey("error"));
    }

    [Fact]
    public void APartlyFailedRevert_IsStillASuccessWithoutAnErrorKey()
    {
        JObject reply = WorkspaceEndpoints.RevertReply(new(["a.py"], [], [("b.py", "locked")]));

        Assert.True(reply.Value<bool>("success"));
        Assert.False(reply.ContainsKey("error"));
        Assert.Equal("locked", reply["failed"]![0]!.Value<string>("error"));
    }

    [Fact]
    public void NothingToRevert_AndAFailedRevert_SayWhy()
    {
        Assert.Equal("There is nothing to put back.", WorkspaceEndpoints.RevertReply(new([], [], [])).Value<string>("error"));
        Assert.Equal("locked", WorkspaceEndpoints.RevertReply(new([], [], [("b.py", "locked")])).Value<string>("error"));
    }
}
