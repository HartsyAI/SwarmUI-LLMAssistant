using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Search mode filters agree with the sidebar for legacy chats that did not save a mode.</summary>
[Collection("Schedule store isolation")]
public class ChatModeSearchTests
{
    [Fact]
    public async Task Missing_null_and_empty_modes_are_searched_as_chat()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-search-mode-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JArray index = new()
            {
                new JObject { ["id"] = "missing", ["title"] = "needle missing" },
                new JObject { ["id"] = "null", ["title"] = "needle null", ["mode"] = JValue.CreateNull() },
                new JObject { ["id"] = "empty", ["title"] = "needle empty", ["mode"] = "" },
                new JObject { ["id"] = "chat", ["title"] = "needle chat", ["mode"] = "chat" },
                new JObject { ["id"] = "code", ["title"] = "needle code", ["mode"] = "code" }
            };
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey, index.ToString());
            JObject chat = await ThreadEndpoints.LLMAssistantSearchThreads(session, new JObject { ["query"] = "needle", ["mode"] = "chat" });
            JObject code = await ThreadEndpoints.LLMAssistantSearchThreads(session, new JObject { ["query"] = "needle", ["mode"] = "code" });
            Assert.True(chat.Value<bool>("success"));
            Assert.True(code.Value<bool>("success"));
            Assert.Equal(new[] { "chat", "empty", "missing", "null" }, ((JArray)chat["results"]).Select(t => t.Value<string>("threadId")).Order());
            Assert.Equal(new[] { "code" }, ((JArray)code["results"]).Select(t => t.Value<string>("threadId")));
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }
}
