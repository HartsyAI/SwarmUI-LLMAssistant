using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>The API for a chat's working memory (see <see cref="WorkingMemory"/>): read it as the model is told it, replace the notes the user edits, and pin
/// or unpin a message so its text is kept in the memory.</summary>
public static class WorkingMemoryEndpoints
{
    /// <summary>Reads a chat's working memory. Request: <c>{ threadId }</c>. Returns <c>{ success, workingMemory, section }</c>, where <c>section</c> is the text the
    /// model is given (the notes with the open tasks and touched files), or "" when there is nothing.</summary>
    public static async Task<JObject> LLMAssistantGetWorkingMemory(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        JObject thread = ThreadOf(session, rawInput, out JObject failure);
        if (thread is null)
        {
            return failure;
        }
        return new JObject
        {
            ["success"] = true,
            ["threadId"] = thread["id"]?.ToString(),
            ["workingMemory"] = WorkingMemoryService.Get(thread),
            ["section"] = WorkingMemoryService.Section(session.User, thread),
        };
    }

    /// <summary>Replaces a chat's working memory with the one given (cut to its caps, see <see cref="WorkingMemory.Normalize"/>). Request:
    /// <c>{ threadId, workingMemory }</c>. Returns the memory as it is now stored.</summary>
    public static async Task<JObject> LLMAssistantSetWorkingMemory(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string threadId = rawInput["threadId"]?.ToString();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return Fail("threadId is required.");
        }
        if (rawInput["workingMemory"] is not JObject)
        {
            return Fail("workingMemory must be an object.");
        }
        JObject thread = WorkingMemoryService.Save(session.User, threadId, rawInput["workingMemory"]);
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        return new JObject { ["success"] = true, ["threadId"] = threadId, ["workingMemory"] = WorkingMemoryService.Get(thread) };
    }

    /// <summary>Pins a message of the chat, or unpins it. Request: <c>{ threadId, messageId, pinned }</c>. A pinned message's text is kept in the memory as it is
    /// when pinned. Returns the memory as it is now stored.</summary>
    public static async Task<JObject> LLMAssistantPinMessage(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string threadId = rawInput["threadId"]?.ToString();
        string messageId = rawInput["messageId"]?.ToString();
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(messageId))
        {
            return Fail("threadId and messageId are required.");
        }
        if (rawInput["pinned"]?.Type != JTokenType.Boolean)
        {
            return Fail("pinned must be true or false.");
        }
        JObject thread = WorkingMemoryService.Pin(session.User, threadId, messageId, rawInput["pinned"].Value<bool>(), out string error);
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        if (error is not null)
        {
            return Fail(error);
        }
        return new JObject { ["success"] = true, ["threadId"] = threadId, ["workingMemory"] = WorkingMemoryService.Get(thread) };
    }

    private static JObject ThreadOf(Session session, JObject rawInput, out JObject failure)
    {
        failure = null;
        string threadId = rawInput["threadId"]?.ToString();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            failure = Fail("threadId is required.");
            return null;
        }
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null)
        {
            failure = Fail($"Chat '{threadId}' not found.");
        }
        return thread;
    }

    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };
}
