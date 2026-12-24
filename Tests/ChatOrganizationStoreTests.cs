using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.ChatLibrary;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Exercise the real Swarm user store rather than a shared client-side layout.</summary>
[Collection("Schedule store isolation")]
public class ChatOrganizationStoreTests
{
    [Fact]
    public void Dropping_two_chats_creates_and_persists_one_group_atomically()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-pair-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey,
                "[{\"id\":\"source\",\"mode\":\"chat\"},{\"id\":\"target\",\"mode\":\"chat\"},{\"id\":\"third\",\"mode\":\"chat\"}]");
            JObject command = new() { ["action"] = "createGroupFromChats", ["mode"] = "chat", ["name"] = "Pair",
                ["threadId"] = "source", ["targetThreadId"] = "target", ["sourceGroupId"] = null, ["targetGroupId"] = null };
            (JObject result, string groupId, string error) = ChatOrganization.Change(user, command);
            Assert.Null(error);
            Assert.NotNull(groupId);
            Assert.Equal(new[] { "target", "source" }, ((JArray)result["groups"][0]["threads"]).Values<string>());
            Assert.Equal(result.ToString(), ChatOrganization.Get(user).Organization.ToString());
            string saved = user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey);
            Assert.NotNull(ChatOrganization.Change(user, command).Error);
            Assert.Equal(saved, user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey));
            JObject join = new() { ["action"] = "joinChatGroup", ["mode"] = "chat", ["threadId"] = "third", ["targetThreadId"] = "target",
                ["sourceGroupId"] = null, ["targetGroupId"] = groupId };
            Assert.Null(ChatOrganization.Change(user, join).Error);
            Assert.Equal(new[] { "target", "source", "third" }, ((JArray)ChatOrganization.Get(user).Organization["groups"][0]["threads"]).Values<string>());
            saved = user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey);
            Assert.NotNull(ChatOrganization.Change(user, join).Error);
            Assert.Equal(saved, user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Recreated_user_does_not_see_previous_users_cached_index()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        string id = "chat-org-recreated-" + Guid.NewGuid().ToString("N");
        User MakeUser()
        {
            User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
            user.Data = new User.DatabaseEntry { ID = id };
            user.SessionHandlerSource = handler;
            user.MayCreateSessions = true;
            return user;
        }
        User previousUser = MakeUser();
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            string oldIndex = "[{\"id\":\"old-chat\",\"mode\":\"chat\"}]";
            string newIndex = "[{\"id\":\"new-chat\",\"mode\":\"chat\"}]";
            GenericDataCache.Save(previousUser, ThreadStorageService.DataName, ThreadStorageService.IndexKey, oldIndex);
            Assert.Equal(oldIndex, GenericDataCache.Get(previousUser, ThreadStorageService.DataName, ThreadStorageService.IndexKey));
            Assert.True(previousUser.DeleteGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey));
            previousUser.MayCreateSessions = false;
            User newUser = MakeUser();
            newUser.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey, newIndex);
            Assert.Equal(newIndex, newUser.GetGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey));
            (JObject _, string groupId, string error) = ChatOrganization.Change(newUser,
                new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "New user" });
            Assert.Null(error);
            Assert.NotNull(ChatOrganization.Change(newUser, new JObject { ["action"] = "moveChat", ["mode"] = "chat", ["threadId"] = "old-chat", ["groupId"] = groupId }).Error);
            Assert.Null(ChatOrganization.Change(newUser, new JObject { ["action"] = "moveChat", ["mode"] = "chat", ["threadId"] = "new-chat", ["groupId"] = groupId }).Error);
            JArray threads = (JArray)ChatOrganization.Get(newUser).Organization["groups"][0]["threads"];
            Assert.Equal("new-chat", Assert.Single(threads).Value<string>());
            Assert.NotNull(ChatOrganization.Get(previousUser).Error);
            Assert.NotNull(ChatOrganization.Change(previousUser, new JObject { ["action"] = "renameGroup", ["groupId"] = groupId, ["name"] = "Old request" }).Error);
            Assert.Equal("New user", ChatOrganization.Get(newUser).Organization["groups"][0].Value<string>("name"));
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Fact]
    public void Unavailable_persistence_never_reports_a_saved_layout()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-org-no-save-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject create = new() { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Kept" };
            Assert.Null(ChatOrganization.Change(user, create).Error);
            string before = user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey);
            Program.NoPersist = true;
            Assert.NotNull(ChatOrganization.Change(user, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Not saved" }).Error);
            Program.NoPersist = false;
            user.MayCreateSessions = false;
            Assert.NotNull(ChatOrganization.Change(user, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Unavailable" }).Error);
            user.MayCreateSessions = true;
            Assert.Equal(before, user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey));
            Assert.Single((JArray)ChatOrganization.Get(user).Organization["groups"]);
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Theory]
    [InlineData("[{\"id\":\"chat\"")]
    [InlineData("{}")]
    [InlineData("[42]")]
    [InlineData("[{\"title\":\"missing id\"}]")]
    [InlineData("[{\"id\":\"chat\",\"mode\":42}]")]
    [InlineData("[{\"id\":\"chat\",\"mode\":\"unrecognized\"}]")]
    [InlineData("[{\"id\":\"chat\",\"mode\":\"chat\"},{\"id\":\"chat\",\"mode\":\"code\"}]")]
    [InlineData("[{\"id\":\"chat\"},{\"id\":\"chat\",\"parentThreadId\":\"other\"}]")]
    public void Unreadable_thread_index_cannot_prune_saved_placements(string brokenIndex)
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-org-index-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey, "[{\"id\":\"chat\"}]");
            string groupId = ChatOrganization.Change(user, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Group" }).GroupId;
            Assert.Null(ChatOrganization.Change(user, new JObject { ["action"] = "moveChat", ["mode"] = "chat", ["threadId"] = "chat", ["groupId"] = groupId }).Error);
            string before = user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey);
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey, brokenIndex);
            Assert.NotNull(ChatOrganization.Get(user).Error);
            Assert.NotNull(ChatOrganization.Change(user, new JObject { ["action"] = "renameGroup", ["groupId"] = groupId, ["name"] = "Renamed" }).Error);
            Assert.Equal(before, user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey));
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Fact]
    public void Duplicate_index_rows_with_equivalent_classification_remain_usable()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-org-duplicate-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey,
                "[{\"id\":\"chat\"},{\"id\":\"chat\",\"mode\":\"chat\",\"parentThreadId\":\"\"}]");
            (JObject organization, string groupId, string error) = ChatOrganization.Change(user,
                new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Still available" });
            Assert.Null(error);
            Assert.NotNull(groupId);
            Assert.Single((JArray)organization["groups"]);
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Fact]
    public async Task A_move_waiting_for_thread_changes_validates_the_new_index()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-org-race-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        using ManualResetEventSlim started = new(false);
        using ManualResetEventSlim finished = new(false);
        try
        {
            GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey, "[{\"id\":\"moving\",\"mode\":\"chat\"}]");
            string groupId = ChatOrganization.Change(user, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "Group" }).GroupId;
            Task<(JObject Organization, string GroupId, string Error)> pending = ThreadStorageService.WithIndexLock(user, (_, _) =>
            {
                Task<(JObject Organization, string GroupId, string Error)> task = Task.Run(() =>
                {
                    started.Set();
                    try
                    {
                        return ChatOrganization.Change(user, new JObject { ["action"] = "moveChat", ["threadId"] = "moving", ["mode"] = "chat", ["groupId"] = groupId });
                    }
                    finally
                    {
                        finished.Set();
                    }
                });
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(finished.Wait(TimeSpan.FromMilliseconds(250)));
                // A mode change or deletion has its index write under this same thread lock.
                GenericDataCache.Save(user, ThreadStorageService.DataName, ThreadStorageService.IndexKey, "[]");
                return task;
            });
            Assert.NotNull((await pending).Error);
            Assert.Empty((JArray)ChatOrganization.Get(user).Organization["groups"][0]["threads"]);
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Fact]
    public async Task Concurrent_intents_are_retained_and_users_are_isolated()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User MakeUser(string id)
        {
            User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
            user.Data = new User.DatabaseEntry { ID = id };
            user.SessionHandlerSource = handler;
            user.MayCreateSessions = true;
            return user;
        }
        User first = MakeUser("chat-org-a-" + Guid.NewGuid().ToString("N"));
        User second = MakeUser("chat-org-b-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            GenericDataCache.Save(first, ThreadStorageService.DataName, ThreadStorageService.IndexKey, "[{\"id\":\"first-chat\"}]");
            GenericDataCache.Save(second, ThreadStorageService.DataName, ThreadStorageService.IndexKey, "[{\"id\":\"second-chat\"}]");
            Task<(JObject Organization, string GroupId, string Error)>[] requests = Enumerable.Range(0, 24).Select(i => Task.Run(() =>
                ChatOrganization.Change(first, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = $"Group {i}" }))).ToArray();
            (JObject Organization, string GroupId, string Error)[] results = await Task.WhenAll(requests);
            Assert.All(results, result => Assert.Null(result.Error));
            (JObject own, string error) = ChatOrganization.Get(first);
            Assert.Null(error);
            Assert.Equal(24, ((JArray)own["groups"]).Count);
            Assert.Empty((JArray)ChatOrganization.Get(second).Organization["groups"]);
            string group = own["groups"][0].Value<string>("id");
            Assert.NotNull(ChatOrganization.Change(second, new JObject { ["action"] = "moveChat", ["mode"] = "chat", ["threadId"] = "first-chat", ["groupId"] = group }).Error);
            Assert.NotNull(ChatOrganization.Change(first, new JObject { ["action"] = "moveChat", ["mode"] = "chat", ["threadId"] = "second-chat", ["groupId"] = group }).Error);
            Assert.Empty((JArray)ChatOrganization.Get(first).Organization["groups"][0]["threads"]);
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }

    [Theory]
    [InlineData("{\"groups\":[")]
    [InlineData("{\"groups\":{}}")]
    [InlineData("{\"groups\":[],\"ungrouped\":{\"chat\":null,\"code\":[]}}")]
    [InlineData("{\"groups\":[{\"id\":\"g\",\"name\":\"X\",\"mode\":\"chat\",\"threads\":42}],\"ungrouped\":{\"chat\":[],\"code\":[]}}")]
    public void Invalid_stored_layout_is_not_silently_replaced(string raw)
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "chat-org-broken-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            GenericDataCache.Save(user, ThreadStorageService.DataName, ChatOrganization.DataKey, raw);
            Assert.NotNull(ChatOrganization.Get(user).Error);
            Assert.NotNull(ChatOrganization.Change(user, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "New" }).Error);
            Assert.Equal(raw, user.GetGenericData(ThreadStorageService.DataName, ChatOrganization.DataKey));
        }
        finally
        {
            Program.NoPersist = previous;
        }
    }
}
