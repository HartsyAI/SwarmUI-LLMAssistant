using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>New Code chats must be saved with their requested workspace on the first write.</summary>
[Collection("Schedule store isolation")]
public class ThreadWorkspaceCreationTests
{
    [Fact]
    public void Project_binding_is_saved_with_the_first_thread_and_index_and_cannot_be_switched_as_a_legacy_workspace()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "project-chat-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            string project = Guid.NewGuid().ToString("N");
            JObject thread = ThreadStorageService.CreateThread(user, "default", "Project", "code", "user:one", project, 3);
            string id = thread.Value<string>("id");
            JObject saved = ThreadStorageService.GetThread(user, id);
            JObject row = Assert.Single(ThreadStorageService.GetThreadIndex(user).OfType<JObject>());
            foreach (JObject value in new[] { thread, saved, row })
            {
                Assert.Equal(project, value.Value<string>("projectId"));
                Assert.Equal(3, value.Value<long>("projectRevision"));
                Assert.Equal("user:one", value.Value<string>("workspace"));
            }
            Assert.Null(ThreadStorageService.SetWorkspace(user, id, "user:other"));
            Assert.Equal("user:one", ThreadStorageService.GetThread(user, id).Value<string>("workspace"));
        }
        finally { Program.NoPersist = previous; }
    }
    [Fact]
    public void Create_saves_requested_workspace_on_thread_and_index_without_followup_mutation()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "workspace-create-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject created = ThreadStorageService.CreateThread(user, "default", "Project chat", "code", "user:project-one");
            string id = created.Value<string>("id");
            Assert.Equal("user:project-one", created.Value<string>("workspace"));
            Assert.Equal("user:project-one", ThreadStorageService.GetThread(user, id).Value<string>("workspace"));
            JObject row = Assert.Single(ThreadStorageService.GetThreadIndex(user).OfType<JObject>());
            Assert.Equal(id, row.Value<string>("id"));
            Assert.Equal("user:project-one", row.Value<string>("workspace"));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Existing_callers_without_workspace_keep_legacy_default_behavior()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "workspace-legacy-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject created = ThreadStorageService.CreateThread(user, "default", "Old client", "code");
            Assert.Null(created["workspace"]);
            Assert.Null(ThreadStorageService.GetThread(user, created.Value<string>("id"))["workspace"]);
            Assert.Null(Assert.Single(ThreadStorageService.GetThreadIndex(user).OfType<JObject>())["workspace"]);
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public void Child_session_inherits_its_parent_workspace_and_retains_session_metadata()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "workspace-child-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent", "code", "user:project-one");
            // A parent with tools disabled avoids loading assistant settings while exercising the actual session creation path.
            parent["toolsEnabled"] = false;
            ThreadStorageService.SaveThread(user, parent);
            SessionManager.SpawnRequest request = new("Child", null, null, "ask", null);
            (JObject child, string error) = SessionManager.CreateChild(user, parent, "model", request, SessionLimits.From(null), new JObject());
            Assert.Null(error);
            Assert.Equal("user:project-one", child.Value<string>("workspace"));
            Assert.Equal(parent.Value<string>("id"), child.Value<string>(SessionFields.Parent));
            JObject persisted = ThreadStorageService.GetThread(user, child.Value<string>("id"));
            Assert.Equal("user:project-one", persisted.Value<string>("workspace"));
            JObject row = ThreadStorageService.GetThreadIndex(user).OfType<JObject>().Single(item => item.Value<string>("id") == child.Value<string>("id"));
            Assert.Equal("user:project-one", row.Value<string>("workspace"));
            Assert.Equal(parent.Value<string>("id"), row.Value<string>(SessionFields.Parent));
        }
        finally { Program.NoPersist = previous; }
    }

    [Fact]
    public async Task Code_tool_for_missing_chat_fails_without_resolving_the_default_workspace()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "workspace-missing-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        ToolExecutionContext context = new() { Session = session, ThreadId = "deleted-or-foreign-chat", Args = new JObject { ["path"] = "example.txt" } };
        JObject result = await new CodeReadTool().Execute(context);
        Assert.False(result.Value<bool>("success"));
        Assert.Contains("chat is no longer available", result.Value<string>("error"));
        Assert.Null(user.GetGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey));
    }
}
