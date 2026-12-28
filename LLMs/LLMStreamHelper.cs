using System.Net.WebSockets;
using Hartsy.Extensions.LLMAssistant.Services;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.LLMs;

/// <summary>Chat entry point: runs one reply through <see cref="ToolTurnRunner"/> and streams it to the socket. Compare lanes share the
/// socket through <paramref name="sendLock"/>.</summary>
public static class LLMStreamHelper
{
    /// <summary>Streams one reply over a WebSocket and saves it to the thread. <paramref name="lane"/> is the compare-mode column (-1 for a
    /// single reply); <paramref name="parentMessageId"/> and <paramref name="compareGroupId"/> make compare lanes siblings;
    /// <paramref name="setActiveLeaf"/> is true for lane 0 only; <paramref name="approvalMode"/> is how tool calls are approved
    /// (<c>auto</c>, <c>ask</c> or <c>plan</c>. Anything else uses Ask.)</summary>
    public static Task StreamToWebSocket(WebSocket socket, ExtendedLLMInput input, Session session = null, string threadId = null, string assistantId = null, CancellationToken ct = default, string clientAssistantMessageId = null,
        int lane = -1, SemaphoreSlim sendLock = null, string parentMessageId = null, string compareGroupId = null, string deviceLabel = null, bool setActiveLeaf = true, string approvalMode = null, int messageLimitOmitted = 0, int windowOmitted = 0, string expectedScope = null)
    {
        ToolTurnContext context = new()
        {
            Session = session,
            ThreadId = threadId,
            ExpectedScope = expectedScope,
            AssistantId = assistantId,
            ClientMessageId = clientAssistantMessageId,
            Lane = lane,
            ParentMessageId = parentMessageId,
            CompareGroupId = compareGroupId,
            DeviceLabel = deviceLabel,
            SetActiveLeaf = setActiveLeaf,
            ApprovalMode = ApprovalPolicy.Normalize(approvalMode),
            MessageLimitOmitted = messageLimitOmitted,
            WindowOmitted = windowOmitted,
        };
        return ToolTurnRunner.RunAsync(input, context, ChatWsSink.ForSocket(socket, lane, sendLock), ct);
    }
}
