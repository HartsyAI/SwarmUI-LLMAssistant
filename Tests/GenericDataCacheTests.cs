using Hartsy.Extensions.LLMAssistant.Services;
using LiteDB;
using SwarmUI.Accounts;
using SwarmUI.Core;
using System.Runtime.CompilerServices;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class GenericDataCacheTests
{
    private static User MakeUser(SessionHandler handler, string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public void RecreatedUserDoesNotInheritTheOldUsersCachedIndex()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            User oldUser = MakeUser(handler, "recreated-user");
            GenericDataCache.Save(oldUser, "llmassistant", "thread_index", "old private chats");
            Assert.Equal("old private chats", GenericDataCache.Get(oldUser, "llmassistant", "thread_index"));
            oldUser.MayCreateSessions = false;
            oldUser.DeleteGenericData("llmassistant", "thread_index"); // Core account deletion clears GenericData.
            User newUser = MakeUser(handler, "recreated-user");
            Assert.Null(GenericDataCache.Get(newUser, "llmassistant", "thread_index"));
            GenericDataCache.Save(newUser, "llmassistant", "thread_index", "new chats");
            GenericDataCache.Save(newUser, "llmassistant", "another_key", "new private data");
            Assert.Null(GenericDataCache.Get(oldUser, "llmassistant", "thread_index")); // formerly cached
            Assert.Null(GenericDataCache.Get(oldUser, "llmassistant", "another_key")); // old cache miss
            GenericDataCache.Save(oldUser, "llmassistant", "thread_index", "old pending write");
            Assert.False(GenericDataCache.Delete(oldUser, "llmassistant", "thread_index"));
            Assert.Equal("new chats", GenericDataCache.Get(newUser, "llmassistant", "thread_index"));
            Assert.Equal("new chats", newUser.GetGenericData("llmassistant", "thread_index"));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task SameUserConcurrentWritesAndReadsRemainWriteThrough()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "cache-concurrency");
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            Assert.Null(GenericDataCache.Get(user, "llmassistant", "shared"));
            Task[] writers = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            {
                GenericDataCache.Save(user, "llmassistant", "shared", i.ToString());
                Assert.NotNull(GenericDataCache.Get(user, "llmassistant", "shared"));
            })).ToArray();
            await Task.WhenAll(writers);
            Assert.Equal(user.GetGenericData("llmassistant", "shared"), GenericDataCache.Get(user, "llmassistant", "SHARED"));
            Assert.True(GenericDataCache.Delete(user, "llmassistant", "shared"));
            Assert.Null(GenericDataCache.Get(user, "llmassistant", "shared"));
            Assert.Null(user.GetGenericData("llmassistant", "shared"));
        }
        finally { Program.NoPersist = previous; }
    }
}
