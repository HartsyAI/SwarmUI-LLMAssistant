using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ScopeChangeDependencyTests
{
    private static User UserFor(SessionHandler handler)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "scope-dependency-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public void Scope_changes_reject_sessions_hosts_linked_and_chat_created_tasks()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = UserFor(handler);
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent", "code", "user:first");
            string parentId = parent.Value<string>("id");
            JObject child = ThreadStorageService.CreateInitializedThread(user, "default", "Child", "code", "user:first", t => t[SessionFields.Parent] = parentId);
            bool called = false;
            (JObject Thread, string Error) Change(string id) => SessionManager.ChangeScope(user, id, t => { called = true; return t; });
            Assert.Contains("sessions", Change(parentId).Error);
            Assert.Contains("sessions", Change(child.Value<string>("id")).Error);
            Assert.False(called);
            JObject host = ThreadStorageService.CreateInitializedThread(user, "default", "Host", "code", "user:first", t => t[ScheduleFields.HostMarker] = "task");
            Assert.Contains("scheduled run", Change(host.Value<string>("id")).Error);
            JObject ordinary = ThreadStorageService.CreateThread(user, "default", "Ordinary", "code", "user:first");
            string id = ordinary.Value<string>("id");
            user.SaveGenericData(ScheduleStore.DataName, "list", new JArray(new JObject { ["id"] = "linked", ["task"] = new JObject { ["threadId"] = id } }).ToString());
            Assert.Contains("linked", Change(id).Error);
            user.SaveGenericData(ScheduleStore.DataName, "list", new JArray(new JObject { ["id"] = "legacy", [ScheduleFields.CreatedBy] = id }).ToString());
            Assert.Contains("created a task", Change(id).Error);
            Assert.Contains("linked to a task", SessionManager.ChangeMode(user, id, "chat", "code").Error);
            user.SaveGenericData(ScheduleStore.DataName, "list", "{bad json");
            Assert.Contains("could not be checked", Change(id).Error);
            user.SaveGenericData(ScheduleStore.DataName, "list", "[]");
            Assert.NotNull(Change(id).Thread);
            Assert.True(called);
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task Scope_change_and_child_creation_cannot_leave_a_child_in_the_old_scope()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = UserFor(handler);
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            for (int i = 0; i < 20; i++)
            {
                JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent", "chat", "user:first");
                parent["toolsEnabled"] = false;
                ThreadStorageService.SaveThread(user, parent);
                string id = parent.Value<string>("id");
                using ManualResetEventSlim start = new(false);
                Task<(JObject Thread, string Error)> change = Task.Run(() => { start.Wait(); return SessionManager.ChangeScope(user, id, _ => ThreadStorageService.SetWorkspace(user, id, "user:second")); });
                Task<(JObject Child, string Error)> spawn = Task.Run(() => { start.Wait(); return SessionManager.CreateChild(user, parent, "model", new("Child", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 2 }, new JObject()); });
                start.Set();
                (JObject Thread, string Error) result = await change;
                (JObject Child, string Error) created = await spawn;
                Assert.NotNull(created.Child);
                Assert.Equal(result.Thread is null ? "user:first" : "user:second", created.Child.Value<string>("workspace"));
            }
        }
        finally { Program.NoPersist = previous; }
    }
}
