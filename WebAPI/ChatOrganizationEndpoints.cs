using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.WebAPI;
using Hartsy.Extensions.LLMAssistant.Services.ChatLibrary;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Personal chat-list organization. These routes never change conversation content.</summary>
[API.APIClass("Personal chat groups and sidebar ordering.")]
public static class ChatOrganizationEndpoints
{
    /// <summary>Gets this user's groups and ordering.</summary>
    [API.APIDescription("Gets the current user's chat groups and sidebar ordering.", "\"success\": true, \"organization\": { \"groups\": [], \"ungrouped\": {} }")]
    public static Task<JObject> LLMAssistantGetChatOrganization(Session session)
    {
        (JObject organization, string error) = ChatOrganization.Get(session.User);
        return Task.FromResult(error is null
            ? new JObject { ["success"] = true, ["organization"] = organization }
            : new JObject { ["success"] = false, ["error"] = error });
    }

    /// <summary>Applies a single group or chat move to this user's latest organization.</summary>
    [API.APIDescription("Creates, renames, moves or removes a group, or moves one chat. A group removal keeps its chats.", "\"success\": true, \"organization\": {}")]
    public static Task<JObject> LLMAssistantOrganizeChats(Session session, JObject rawInput)
    {
        (JObject organization, string groupId, string error) = ChatOrganization.Change(session.User, rawInput);
        if (error is not null)
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = error });
        }
        JObject response = new() { ["success"] = true, ["organization"] = organization };
        if (groupId is not null)
        {
            response["groupId"] = groupId;
        }
        return Task.FromResult(response);
    }
}
