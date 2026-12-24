using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ScheduleWorkspaceScopeTests
{
    private static User MakeUser(SessionHandler handler, string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.CalculatedRole = new Role("task-scope-test");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public async Task Legacy_scope_requires_confirmation_and_recreated_hosts_inherit_it()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "task-scope-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "task-scope-shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        bool append = Program.ServerSettings.Paths.AppendUserNameToOutputPath, previousNoPersist = Program.NoPersist;
        string temp = Path.Combine(Path.GetTempPath(), "llma-task-scope-" + Guid.NewGuid().ToString("N"));
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            Assert.NotNull(WorkspaceService.Create(user, "task", out _));
            JObject legacyHost = ThreadStorageService.CreateThread(user, "default", "Legacy", "code", "user:task");
            JObject schedule = new() { ["id"] = "task-one", ["title"] = "Task", ["assistantId"] = "default", ["approvalMode"] = "ask", ["workspaceStamp"] = "previous-snapshot",
                [ScheduleFields.HostThreadId] = legacyHost["id"], ["task"] = new JObject { ["workspace"] = "user:task", ["mode"] = "independent" } };
            Assert.True(ScheduleStore.Save(user, schedule));
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, schedule), StringComparison.OrdinalIgnoreCase);
            JObject preview = (JObject)schedule.DeepClone();
            Assert.Null(ScheduleWorkspaceScope.Bind(user, preview, true));
            string token = preview.Value<string>(ScheduleWorkspaceScope.Token);
            JObject rejected = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "task-one", ["confirmWorkspaceScope"] = "stale" });
            Assert.False(rejected.Value<bool>("success"));
            Assert.Null(ScheduleStore.Get(user, "task-one")[ScheduleWorkspaceScope.Token]);
            JObject accepted = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "task-one", ["confirmWorkspaceScope"] = token });
            Assert.True(accepted.Value<bool>("success"));
            JObject saved = ScheduleStore.Get(user, "task-one");
            Assert.Equal("previous-snapshot", saved.Value<string>("workspaceStamp"));
            Assert.Null(ScheduleWorkspaceScope.Error(user, saved));
            (JObject host, string error) = ScheduleService.EnsureHost(user, saved, new JObject());
            Assert.Null(error);
            Assert.Equal(legacyHost.Value<string>("id"), host.Value<string>("id"));
            Assert.Equal(token, host.Value<string>("scopeToken"));
            Assert.Equal("code", host.Value<string>("mode"));
            (JObject child, string childError) = SessionManager.CreateChild(user, host, "model", new("Run", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject());
            Assert.Null(childError);
            Assert.Equal(token, child.Value<string>("scopeToken"));
            Assert.Null(child["projectId"]);
            Workspace workspace = WorkspaceService.ResolveForThread(user, child);
            Assert.NotNull(workspace);
            File.WriteAllText(Path.Combine(workspace.Root, "task.txt"), "approved workspace");
            JObject read = await WorkspaceEndpoints.LLMAssistantReadWorkspaceFile(session, child.Value<string>("id"), "task.txt", expectedWorkspace: "user:task", expectedScope: token);
            Assert.Contains("approved workspace", read.Value<string>("content"));
            Assert.True(ThreadStorageService.DeleteThread(user, host.Value<string>("id")));
            (JObject replacement, string replacementError) = ScheduleService.EnsureHost(user, ScheduleStore.Get(user, "task-one"), new JObject());
            Assert.Null(replacementError);
            Assert.Equal(token, replacement.Value<string>("scopeToken"));
            JObject ordinary = new() { ["id"] = "roleplay", ["toolIds"] = new JArray("memory_read") };
            Assert.Null(ScheduleWorkspaceScope.ForTask(user, ordinary));
            Assert.Null(ScheduleWorkspaceScope.Error(user, ordinary));
            ordinary["toolIds"] = new JArray(ToolConstants.CodeTodo);
            Assert.Null(ScheduleWorkspaceScope.ForTask(user, ordinary));
            Assert.Null(ScheduleWorkspaceScope.Error(user, ordinary));
            JObject legacyCode = new() { ["id"] = "legacy-code", ["title"] = "Legacy Code", ["assistantId"] = "default", ["approvalMode"] = "ask",
                ["toolIds"] = new JArray(ToolConstants.CodeRead), ["trigger"] = new JObject { ["kind"] = "every", ["everyMinutes"] = 60 } };
            Assert.Equal("user:default", ScheduleWorkspaceScope.ForTask(user, legacyCode));
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, legacyCode), StringComparison.OrdinalIgnoreCase);
            Assert.True(ScheduleStore.Save(user, legacyCode));
            JObject legacyPreview = (JObject)legacyCode.DeepClone();
            Assert.Null(ScheduleWorkspaceScope.Bind(user, legacyPreview, true));
            string legacyToken = legacyPreview.Value<string>(ScheduleWorkspaceScope.Token);
            JObject legacyConfirmed = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "legacy-code", ["confirmWorkspaceScope"] = legacyToken });
            Assert.True(legacyConfirmed.Value<bool>("success"));
            (JObject legacyRunHost, string legacyHostError) = ScheduleService.EnsureHost(user, ScheduleStore.Get(user, "legacy-code"), new JObject());
            Assert.Null(legacyHostError);
            Assert.Equal("chat", legacyRunHost.Value<string>("mode"));
            Assert.Equal(legacyToken, legacyRunHost.Value<string>("scopeToken"));
            (JObject legacyRun, string legacyRunError) = SessionManager.CreateChild(user, legacyRunHost, "model", new("Run", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject());
            Assert.Null(legacyRunError);
            Assert.Equal(legacyToken, legacyRun.Value<string>("scopeToken"));
            JObject advancedChat = new() { ["id"] = "advanced-chat", ["toolIds"] = new JArray(ToolConstants.CodeRead),
                ["task"] = new JObject { ["mode"] = "independent" } };
            Assert.Equal("user:default", ScheduleWorkspaceScope.ForTask(user, advancedChat));
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, advancedChat), StringComparison.OrdinalIgnoreCase);
            saved[ScheduleWorkspaceScope.Token] = "old";
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, saved), StringComparison.OrdinalIgnoreCase);

            Assert.NotNull(WorkspaceService.Create(user, "docs", out _));
            JArray members = new(new JObject { ["alias"] = "app", ["workspaceId"] = "user:task" },
                new JObject { ["alias"] = "docs", ["workspaceId"] = "user:docs" });
            (JObject project, string projectError) = ProjectStore.Change(user, new JObject { ["action"] = "create", ["name"] = "Project", ["members"] = members });
            Assert.Null(projectError);
            saved[ScheduleWorkspaceScope.Project] = project.Value<string>("id");
            saved[ScheduleWorkspaceScope.Revision] = project.Value<long>("revision");
            Assert.Null(ScheduleWorkspaceScope.Bind(user, saved, true));
            string projectToken = saved.Value<string>(ScheduleWorkspaceScope.Token);
            Assert.Null(ScheduleWorkspaceScope.Error(user, saved));
            (JObject changed, string changeError) = ProjectStore.Change(user, new JObject { ["action"] = "update", ["projectId"] = project["id"],
                ["expectedRevision"] = project["revision"], ["name"] = "Updated", ["members"] = members.DeepClone() });
            Assert.Null(changeError);
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, saved), StringComparison.OrdinalIgnoreCase);
            Assert.Null(ScheduleWorkspaceScope.Bind(user, saved, true));
            Assert.Equal(changed.Value<long>("revision"), saved.Value<long>(ScheduleWorkspaceScope.Revision));
            Assert.NotEqual(projectToken, saved.Value<string>(ScheduleWorkspaceScope.Token));
            string testPath = Program.ServerSettings.Paths.OutputPath;
            Program.ServerSettings.Paths.OutputPath = "\0";
            Assert.Equal(ScheduleWorkspaceScope.UnavailableMessage, ScheduleWorkspaceScope.Error(user, saved));
            Program.ServerSettings.Paths.OutputPath = testPath;
            saved[ScheduleWorkspaceScope.Revision] = "not-a-number";
            Assert.Equal(ScheduleWorkspaceScope.UnavailableMessage, ScheduleWorkspaceScope.Error(user, saved));
            Assert.True(ScheduleStore.Save(user, saved));
            Assert.True(ScheduleStore.Save(user, new JObject { ["id"] = "chat-task", ["title"] = "Chat task", ["prompt"] = "hello",
                ["trigger"] = new JObject { ["kind"] = "every", ["everyMinutes"] = 60 } }));
            JObject listed = await ScheduleEndpoints.LLMAssistantGetSchedules(session, new JObject());
            Assert.True(listed.Value<bool>("success"));
            Assert.Contains(listed["schedules"].OfType<JObject>(), item => item.Value<string>("id") == "chat-task");
            JObject unavailable = listed["schedules"].OfType<JObject>().Single(item => item.Value<string>("id") == "task-one");
            Assert.Equal(ScheduleWorkspaceScope.UnavailableMessage, unavailable.Value<string>("scopeReviewError"));
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = append;
            Program.NoPersist = previousNoPersist;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
