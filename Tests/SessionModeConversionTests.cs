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
public class SessionModeConversionTests
{
    private static User MakeUser(SessionHandler handler)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "mode-guard-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public void Conversion_rejects_sessions_hosts_tasks_and_corrupt_task_store()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler);
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
            string parentId = parent.Value<string>("id");
            JObject child = ThreadStorageService.CreateInitializedThread(user, "default", "Child", "chat", null, t => t[SessionFields.Parent] = parentId);
            Assert.Null(SessionManager.ChangeMode(user, parentId, "code", "chat").Thread);
            ThreadStorageService.Mutate(user, parentId, t => { t["scopeToken"] = "old-chat-scope"; return true; });
            using (IDisposable lease = WorkspaceOperationCoordinator.TryBeginChange(user, parentId, "user:default", out _, expectedScope: "old-chat-scope", allowStaleScope: true))
            {
                Assert.NotNull(lease);
                Assert.Null(SessionManager.ChangeMode(user, parentId, "code", "chat").Thread);
            }
            Assert.Null(WorkspaceOperationCoordinator.TryBeginChange(user, parentId, "user:default", out _, expectedScope: "wrong-scope", allowStaleScope: true));
            Assert.Null(SessionManager.ChangeMode(user, child.Value<string>("id"), "code", "chat").Thread);
            JObject host = ThreadStorageService.CreateInitializedThread(user, "default", "Schedule", "chat", null, t => t[ScheduleFields.HostMarker] = "schedule");
            Assert.Null(SessionManager.ChangeMode(user, host.Value<string>("id"), "code", "chat").Thread);
            JObject run = ThreadStorageService.CreateInitializedThread(user, "default", "Run", "chat", null, t => t["taskRunId"] = "task");
            Assert.Null(SessionManager.ChangeMode(user, run.Value<string>("id"), "code", "chat").Thread);
            JObject linked = ThreadStorageService.CreateThread(user, "default", "Linked");
            string linkedId = linked.Value<string>("id");
            user.SaveGenericData(ScheduleStore.DataName, "list", new JArray(new JObject { ["id"] = "task", ["task"] = new JObject { ["threadId"] = linkedId } }).ToString());
            Assert.Contains("linked to a task", SessionManager.ChangeMode(user, linkedId, "code", "chat").Error);
            user.SaveGenericData(ScheduleStore.DataName, "list", "{bad json");
            Assert.Contains("could not be checked", SessionManager.ChangeMode(user, linkedId, "code", "chat").Error);
            user.SaveGenericData(ScheduleStore.DataName, "list", "[{\"id\":\"legacy\",\"task\":null}]");
            Assert.NotNull(SessionManager.ChangeMode(user, linkedId, "code", "chat").Thread);
            Assert.Null(SessionManager.ChangeMode(user, linkedId, "chat", "chat").Thread);
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task Simultaneous_child_creation_and_conversion_never_leave_inconsistent_modes()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler);
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            for (int i = 0; i < 20; i++)
            {
                JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
                parent["toolsEnabled"] = false;
                ThreadStorageService.SaveThread(user, parent);
                string id = parent.Value<string>("id");
                using ManualResetEventSlim start = new(false);
                Task<(JObject Thread, string Error)> convert = Task.Run(() => { start.Wait(); return SessionManager.ChangeMode(user, id, "code", "chat"); });
                Task<(JObject Child, string Error)> spawn = Task.Run(() => { start.Wait(); return SessionManager.CreateChild(user, parent, "model", new SessionManager.SpawnRequest("Child", null, null, "ask", null), new SessionLimits { MaxDepth = 2, MaxChildrenPerParent = 8 }, new JObject()); });
                start.Set();
                (JObject Thread, string Error) changed = await convert;
                (JObject Child, string Error) created = await spawn;
                Assert.NotNull(created.Child);
                if (changed.Thread is not null) Assert.Equal("code", created.Child.Value<string>("mode"));
                else Assert.Equal("chat", ThreadStorageService.GetThread(user, id).Value<string>("mode"));
            }
        }
        finally { Program.NoPersist = previous; }
    }
}
