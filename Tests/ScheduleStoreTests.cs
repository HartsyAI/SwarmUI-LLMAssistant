using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using LiteDB;
using SwarmUI.Accounts;
using SwarmUI.Core;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[CollectionDefinition("Schedule store isolation", DisableParallelization = true)]
public class ScheduleStoreIsolation { }

[Collection("Schedule store isolation")]
public class ScheduleStoreTests
{
    [Fact]
    public void AbsentAndValidLegacyListsRemainReadable()
    {
        Assert.Empty(ScheduleStore.ParseArray(null, "invalid"));
        Assert.Empty(ScheduleStore.ParseArray("", "invalid"));
        JArray list = ScheduleStore.ParseArray("[{\"id\":\"old\",\"trigger\":{\"kind\":\"every\",\"everyMinutes\":30}}]", "invalid");
        Assert.Equal("old", list[0]!.Value<string>("id"));
        Assert.Equal(30, list[0]!["trigger"]!.Value<int>("everyMinutes"));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("[{\"id\":\"secret\"")]
    [InlineData("{}")]
    [InlineData("null")]
    public void InvalidStoredListsFailClosedWithoutExposingContents(string raw)
    {
        ScheduleStoreException error = Assert.Throws<ScheduleStoreException>(() => ScheduleStore.ParseArray(raw, "Restore tasks from backup."));
        Assert.Equal("Restore tasks from backup.", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void CorruptListsAndIndexDoNotChangeStoredDataOrCancelAnActiveRun()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "task-test" };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        User shared = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        shared.Data = new User.DatabaseEntry { ID = "shared-test" };
        shared.SessionHandlerSource = handler;
        shared.MayCreateSessions = true;
        handler.GenericSharedUser = shared;
        SessionHandler previous = Program.Sessions;
        bool previousNoPersist = Program.NoPersist;
        Program.Sessions = handler;
        Program.NoPersist = false;
        const string broken = "[{\"broken\":";
        const string valid = "[{\"id\":\"one\",\"assistantId\":\"assistant\",\"task\":{\"mode\":\"silent\"}}]";
        try
        {
            shared.SaveGenericData(ScheduleStore.DataName, "users", "[]");
            user.SaveGenericData(ScheduleStore.DataName, "list", broken);
            user.SaveGenericData(ScheduleStore.DataName, "options", "{\"paused\":false}");
            Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            session.User = user;
            JObject read = ScheduleEndpoints.LLMAssistantGetSchedules(session, new JObject()).GetAwaiter().GetResult();
            Assert.False(read.Value<bool>("success"));
            Assert.Contains("restore", read.Value<string>("error"));
            JObject pause = ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["paused"] = true }).GetAwaiter().GetResult();
            Assert.False(pause.Value<bool>("success"));
            Assert.Equal("{\"paused\":false}", user.GetGenericData(ScheduleStore.DataName, "options"));
            Assert.Throws<ScheduleStoreException>(() => ScheduleStore.Save(user, new JObject { ["id"] = "new" }));
            Assert.Equal(broken, user.GetGenericData(ScheduleStore.DataName, "list"));

            user.SaveGenericData(ScheduleStore.DataName, "list", valid);
            shared.SaveGenericData(ScheduleStore.DataName, "users", broken);
            Assert.Throws<ScheduleStoreException>(() => ScheduleStore.Save(user, new JObject { ["id"] = "new" }));
            JObject original = ScheduleStore.Get(user, "one");
            TaskRuntime runtime = new(user, original, new JObject(), new JObject());
            FieldInfo field = typeof(TaskRuntime).GetField("Live", BindingFlags.NonPublic | BindingFlags.Static)!;
            ConcurrentDictionary<(string, string), TaskRuntime> live = (ConcurrentDictionary<(string, string), TaskRuntime>)field.GetValue(null)!;
            Assert.True(live.TryAdd((user.UserID, "one"), runtime));
            try
            {
                Assert.Throws<ScheduleStoreException>(() => ScheduleStore.TryUpdate(user, (JObject)original.DeepClone(), original));
                Assert.Throws<ScheduleStoreException>(() => ScheduleStore.Delete(user, "one"));
                Assert.False(runtime.StopToken.IsCancellationRequested);
                Assert.Equal(valid, user.GetGenericData(ScheduleStore.DataName, "list"));
                Assert.Equal(broken, shared.GetGenericData(ScheduleStore.DataName, "users"));
            }
            finally
            {
                live.TryRemove((user.UserID, "one"), out _);
            }
        }
        finally
        {
            Program.Sessions = previous;
            Program.NoPersist = previousNoPersist;
        }
    }
}
