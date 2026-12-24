using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Session restrictions must exist before a new session becomes visible.</summary>
[Collection("Schedule store isolation")]
public class SessionAtomicCreationTests
{
    [Fact]
    public void Nested_session_never_delegates_tools_outside_its_parent_ceiling()
    {
        JObject parent = new()
        {
            [SessionFields.Parent] = "root",
            [SessionFields.ToolIds] = new JArray("code_read", "session_start")
        };
        HashSet<string> assistantTools = ["code_read", "code_write", "session_start"];
        HashSet<string> parentTools = SessionManager.RestrictToStoredTools(assistantTools, parent);
        string[] childTools = SessionManager.NarrowToolIds(parentTools, null, ["code_read", "code_write"], false);
        Assert.Equal(new[] { "code_read" }, childTools);
        Assert.DoesNotContain("code_write", parentTools);
    }

    [Fact]
    public void Malformed_session_tool_ceiling_does_not_expand_tools()
    {
        JObject parent = new() { [SessionFields.Parent] = "root", [SessionFields.ToolIds] = "invalid" };
        HashSet<string> allowed = SessionManager.RestrictToStoredTools(["code_read", "code_write"], parent);
        Assert.Empty(allowed);
        Assert.Empty(SessionManager.NarrowTools([new JObject { ["id"] = "code_read" }], parent));
    }

    private static User MakeUser(SessionHandler handler, string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public async Task Initialized_thread_is_not_visible_while_its_metadata_is_being_prepared()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "atomic-session-" + Guid.NewGuid().ToString("N"));
        User other = MakeUser(handler, "other-session-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        string childId = null;
        Task<JObject> task = null;
        try
        {
            task = Task.Run(() => ThreadStorageService.CreateInitializedThread(user, "assistant", "Child", "code", "user:project", child =>
            {
                childId = child.Value<string>("id");
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Initializer was not released.");
                child[SessionFields.Parent] = "parent";
                child[SessionFields.Status] = SessionStatuses.Idle;
                child[SessionFields.ToolIds] = new JArray();
                child["approvalMode"] = "ask";
            }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.NotNull(childId);
            Assert.Null(ThreadStorageService.GetThread(user, childId));
            Assert.Empty(ThreadStorageService.GetThreadIndex(user));
            Assert.Null(ThreadStorageService.GetThread(other, childId));
            release.Set();
            JObject saved = await task;
            JObject read = ThreadStorageService.GetThread(user, childId);
            Assert.Equal("parent", read.Value<string>(SessionFields.Parent));
            Assert.Equal("ask", read.Value<string>("approvalMode"));
            Assert.Empty((JArray)read[SessionFields.ToolIds]);
            Assert.Equal("user:project", saved.Value<string>("workspace"));
            JObject row = Assert.Single(ThreadStorageService.GetThreadIndex(user).OfType<JObject>());
            Assert.Equal(childId, row.Value<string>("id"));
            Assert.Equal("parent", row.Value<string>(SessionFields.Parent));
            Assert.Equal(SessionStatuses.Idle, row.Value<string>(SessionFields.Status));
            Assert.Null(ThreadStorageService.GetThread(other, childId));
        }
        finally
        {
            release.Set();
            try { if (task is not null) await task; }
            finally { Program.NoPersist = previous; }
        }
    }

    [Fact]
    public void Session_creation_saves_inherited_restrictions_and_metadata_together()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "session-fields-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent", "code", "user:project");
            parent["toolsEnabled"] = false;
            parent["approvalMode"] = "ask";
            parent["autoEnhance"] = true;
            parent["projectId"] = "project-1";
            parent["projectRevision"] = 7;
            ThreadStorageService.SaveThread(user, parent);
            SessionManager.SpawnRequest request = new("Child", null, null, "auto", null, "call-1");
            (JObject child, string error) = SessionManager.CreateChild(user, parent, "model", request, SessionLimits.From(null), new JObject());
            Assert.Null(error);
            JObject read = ThreadStorageService.GetThread(user, child.Value<string>("id"));
            Assert.Equal(parent.Value<string>("id"), read.Value<string>(SessionFields.Parent));
            Assert.Equal(1, read.Value<int>(SessionFields.Depth));
            Assert.Equal(SessionStatuses.Idle, read.Value<string>(SessionFields.Status));
            Assert.Equal("model", read.Value<string>(SessionFields.Model));
            Assert.Equal("user:project", read.Value<string>("workspace"));
            Assert.Equal("project-1", read.Value<string>("projectId"));
            Assert.Equal(7, read.Value<int>("projectRevision"));
            Assert.Equal("call-1", read.Value<string>(SessionFields.SpawnedByCall));
            Assert.Equal("ask", read.Value<string>("approvalMode"));
            Assert.False(read.Value<bool>("toolsEnabled"));
            Assert.Empty((JArray)read[SessionFields.ToolIds]);
            Assert.True(read.Value<bool>("autoEnhance"));
            Assert.True(read.Value<bool>("titleAutoGenerated"));
            JObject row = ThreadStorageService.GetThreadIndex(user).OfType<JObject>().Single(item => item.Value<string>("id") == read.Value<string>("id"));
            Assert.Equal(parent.Value<string>("id"), row.Value<string>(SessionFields.Parent));
            Assert.Equal(SessionStatuses.Idle, row.Value<string>(SessionFields.Status));
            Assert.Equal("user:project", row.Value<string>("workspace"));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task Concurrent_spawns_obey_parent_limit()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "session-limit-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
            parent["toolsEnabled"] = false;
            ThreadStorageService.SaveThread(user, parent);
            SessionLimits limits = new() { MaxDepth = 1, MaxChildrenPerParent = 1 };
            SessionManager.SpawnRequest request = new("Child", null, null, "ask", null);
            using ManualResetEventSlim start = new(false);
            Task<(JObject Child, string Error)>[] tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                start.Wait();
                return SessionManager.CreateChild(user, parent, "model", request, limits, new JObject());
            })).ToArray();
            start.Set();
            (JObject Child, string Error)[] results = await Task.WhenAll(tasks);
            Assert.Single(results.Where(result => result.Child is not null));
            Assert.All(results.Where(result => result.Child is null), result => Assert.Contains("already has", result.Error));
            Assert.Single(SessionManager.ChildrenOf(user, parent.Value<string>("id")));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Deleting_subtree_blocks_spawning_and_starting_without_blocking_another_user()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "session-delete-" + Guid.NewGuid().ToString("N"));
        User other = MakeUser(handler, "session-other-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
            parent["toolsEnabled"] = false;
            ThreadStorageService.SaveThread(user, parent);
            SessionLimits limits = new() { MaxDepth = 2, MaxChildrenPerParent = 8 };
            SessionManager.SpawnRequest request = new("Child", null, null, "ask", null);
            (JObject child, string childError) = SessionManager.CreateChild(user, parent, "model", request, limits, new JObject());
            Assert.Null(childError);
            string parentId = parent.Value<string>("id"), childId = child.Value<string>("id");
            (SessionLifecycle.Deletion reservation, string error) = SessionLifecycle.BeginDeletion(user, parentId);
            Assert.Null(error);
            Assert.Contains(childId, reservation.Descendants);
            using (reservation)
            {
                Assert.Null(SessionLifecycle.BeginDeletion(user, childId).Reservation);
                JObject unrelated = ThreadStorageService.CreateThread(user, "default", "Unrelated");
                (SessionLifecycle.Deletion unrelatedReservation, string unrelatedError) = SessionLifecycle.BeginDeletion(user, unrelated.Value<string>("id"));
                Assert.Null(unrelatedError);
                Assert.NotNull(unrelatedReservation);
                unrelatedReservation.Dispose();
                Assert.Null(SessionManager.CreateChild(user, parent, "model", request, limits, new JObject()).Child);
                Assert.Null(SessionManager.CreateChild(user, child, "model", request, limits, new JObject()).Child);
                Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
                session.User = user;
                Assert.Null(BackgroundTurnService.Start(session, childId, "work", limits));
                Assert.False(BackgroundTurnService.TryEnqueue(user, childId, "work"));
                JObject otherParent = ThreadStorageService.CreateThread(other, "default", "Other");
                otherParent["toolsEnabled"] = false;
                ThreadStorageService.SaveThread(other, otherParent);
                Assert.NotNull(SessionManager.CreateChild(other, otherParent, "model", request, limits, new JObject()).Child);
                Assert.True(ThreadStorageService.DeleteThread(user, childId));
                Assert.True(ThreadStorageService.DeleteThread(user, parentId));
                Assert.Null(BackgroundTurnService.Start(session, childId, "work", limits));
            }
            Assert.Null(SessionManager.CreateChild(user, parent, "model", request, limits, new JObject()).Child);
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Schedule_cleanup_does_not_delete_a_finished_run_in_interactive_use()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "schedule-busy-" + Guid.NewGuid().ToString("N"));
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
            parent["toolsEnabled"] = false;
            ThreadStorageService.SaveThread(user, parent);
            (JObject child, string error) = SessionManager.CreateChild(user, parent, "model", new("Child", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 2 }, new JObject());
            Assert.Null(error);
            string parentId = parent.Value<string>("id"), childId = child.Value<string>("id");
            SessionManager.SetStatus(user, childId, SessionStatuses.Done);
            using (IDisposable operation = WorkspaceOperationCoordinator.TryBegin(user, childId, null, out _))
            {
                Assert.NotNull(operation);
                Assert.False(ScheduleService.MakeRoom(user, parentId, 1));
                Assert.NotNull(ThreadStorageService.GetThread(user, childId));
            }
            Assert.True(ScheduleService.MakeRoom(user, parentId, 1));
            Assert.Null(ThreadStorageService.GetThread(user, childId));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task Deleting_subtree_waits_for_interactive_work_and_preserves_all_chats_on_failure()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "session-busy-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent");
            parent["toolsEnabled"] = false;
            ThreadStorageService.SaveThread(user, parent);
            (JObject child, string error) = SessionManager.CreateChild(user, parent, "model", new("Child", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 2 }, new JObject());
            Assert.Null(error);
            string parentId = parent.Value<string>("id"), childId = child.Value<string>("id");
            using (IDisposable operation = WorkspaceOperationCoordinator.TryBegin(user, childId, null, out string operationError))
            {
                Assert.Null(operationError);
                Assert.NotNull(operation);
                JObject refused = await ThreadEndpoints.LLMAssistantDeleteThread(session, parentId);
                Assert.False(refused.Value<bool>("success"));
                Assert.NotNull(ThreadStorageService.GetThread(user, parentId));
                Assert.NotNull(ThreadStorageService.GetThread(user, childId));
            }
            JObject deleted = await ThreadEndpoints.LLMAssistantDeleteThread(session, parentId);
            Assert.True(deleted.Value<bool>("success"));
            Assert.Null(ThreadStorageService.GetThread(user, parentId));
            Assert.Null(ThreadStorageService.GetThread(user, childId));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Deleted_user_cannot_read_or_delete_recreated_accounts_chat()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        string userId = "session-recreated-" + Guid.NewGuid().ToString("N");
        User oldUser = MakeUser(handler, userId);
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject old = ThreadStorageService.CreateThread(oldUser, "default", "Old chat");
            string threadId = old.Value<string>("id");
            oldUser.MayCreateSessions = false;
            oldUser.DeleteGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + threadId);
            oldUser.DeleteGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey);
            User replacement = MakeUser(handler, userId);
            ThreadStorageService.SaveThread(replacement, new JObject { ["id"] = threadId, ["title"] = "Replacement", ["messages"] = new JArray() });
            Assert.Null(ThreadStorageService.GetThread(oldUser, threadId));
            Assert.False(ThreadStorageService.DeleteThread(oldUser, threadId));
            Assert.Equal("Replacement", ThreadStorageService.GetThread(replacement, threadId).Value<string>("title"));
            Assert.Null(SessionLifecycle.BeginDeletion(oldUser, threadId).Reservation);
        }
        finally { Program.NoPersist = previous; }
    }
}
