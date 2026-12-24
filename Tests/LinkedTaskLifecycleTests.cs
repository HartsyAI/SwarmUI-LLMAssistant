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
public class LinkedTaskLifecycleTests
{
    [Fact]
    public void Linked_turn_uses_source_messages_with_the_scheduled_projects_identity_and_member()
    {
        JObject source = new() { ["id"] = "source", ["mode"] = "code", ["workspace"] = "user:source",
            ["projectId"] = "source-project", ["projectRevision"] = 2, ["scopeToken"] = "source-scope",
            ["activeLeafId"] = "m1", ["messages"] = new JArray(new JObject { ["id"] = "m1", ["role"] = "user", ["content"] = "The source conversation" }) };
        JObject run = new() { ["id"] = "scheduled-run", ["mode"] = "code", ["workspace"] = "user:target-member",
            ["projectId"] = "target-project", ["projectRevision"] = 7, ["scopeToken"] = "target-scope",
            [SessionFields.ToolIds] = new JArray("code_read"), ["messages"] = new JArray() };
        JObject result = TaskRuntime.LinkedTurnContext(source, run, "chosen-assistant", true, "Scheduled instruction");
        Assert.Equal("scheduled-run", result.Value<string>("id"));
        Assert.Equal("target-project", result.Value<string>("projectId"));
        Assert.Equal(7, result.Value<int>("projectRevision"));
        Assert.Equal("user:target-member", result.Value<string>("workspace"));
        Assert.Equal("target-scope", result.Value<string>("scopeToken"));
        Assert.Equal("chosen-assistant", result.Value<string>("assistantId"));
        Assert.Equal("The source conversation", result["messages"][0].Value<string>("content"));
        Assert.Equal("Scheduled instruction", result["messages"][1].Value<string>("content"));
        Assert.Equal("source-project", source.Value<string>("projectId"));
        Assert.Empty((JArray)run["messages"]);
        run.Remove("projectId");
        run.Remove("projectRevision");
        JObject standalone = TaskRuntime.LinkedTurnContext(source, run, "assistant", false, "instruction");
        Assert.Null(standalone["projectId"]);
        Assert.Null(standalone["projectRevision"]);
    }

    private static User MakeUser(SessionHandler handler, string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.CalculatedRole = new Role("linked-task-test");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public async Task Deleted_claim_is_rejected_and_queued_cancellation_releases_source_only_after_finish()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "linked-test-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "linked-shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        bool previousNoPersist = Program.NoPersist;
        Program.Sessions = handler;
        Program.NoPersist = false;
        try
        {
            JObject source = ThreadStorageService.CreateThread(user, "default", "Source", "chat");
            string sourceId = source.Value<string>("id");
            JObject schedule = new() { ["id"] = "linked-claim", ["title"] = "Linked", ["assistantId"] = "default", ["approvalMode"] = "ask",
                ["task"] = new JObject { ["mode"] = "linked", ["threadId"] = sourceId, ["triggers"] = new JArray() } };
            Assert.True(ScheduleStore.Save(user, schedule));
            Assert.True(ScheduleStore.Delete(user, "linked-claim"));
            Assert.Null(ScheduleService.ReserveLinkedSource(user, schedule, out string staleError));
            Assert.Contains("changed", staleError);
            using (IDisposable available = WorkspaceOperationCoordinator.TryBeginChange(user, sourceId, null, out _, requireCodeExpectation: false))
                Assert.NotNull(available);

            Assert.True(ScheduleStore.Save(user, schedule));
            IDisposable sourceLease = ScheduleService.ReserveLinkedSource(user, schedule, out string error);
            Assert.Null(error);
            Assert.NotNull(sourceLease);
            TaskRuntime runtime = new(user, schedule, new JObject { ["kind"] = "manual" }, new JObject());
            runtime.AdoptSourceLease(sourceLease);
            JObject run = ThreadStorageService.CreateThread(user, "default", "Queued");
            ScheduleRunResult started = runtime.StartSession(session, run.Value<string>("id"), new() { MaxRunningPerUser = 0 }, [], "model");
            Assert.True(started.Started);
            Assert.Equal(SessionStatuses.Queued, started.Status);
            Assert.Null(WorkspaceOperationCoordinator.TryBeginChange(user, sourceId, null, out _, requireCodeExpectation: false));
            Assert.True(ScheduleStore.Delete(user, "linked-claim"));
            bool released = false;
            for (int i = 0; i < 100 && !released; i++)
            {
                using IDisposable probe = WorkspaceOperationCoordinator.TryBeginChange(user, sourceId, null, out _, requireCodeExpectation: false);
                released = probe is not null;
                if (!released) await Task.Delay(20);
            }
            Assert.True(released);
            Assert.False(TaskRuntime.IsLive(user, "linked-claim"));
        }
        finally { Program.Sessions = previousSessions; Program.NoPersist = previousNoPersist; }
    }

    [Fact]
    public async Task Workspace_watch_does_not_consume_a_changed_unconfirmed_scope()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "watch-test-" + Guid.NewGuid().ToString("N"));
        handler.Users = new();
        handler.Users[user.UserID] = user;
        handler.GenericSharedUser = MakeUser(handler, "watch-shared-" + Guid.NewGuid().ToString("N"));
        SessionHandler previousSessions = Program.Sessions;
        bool previousNoPersist = Program.NoPersist, append = Program.ServerSettings.Paths.AppendUserNameToOutputPath;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        string temp = Path.Combine(Path.GetTempPath(), "llma-watch-scope-" + Guid.NewGuid().ToString("N"));
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            Assert.NotNull(WorkspaceService.Create(user, "watched", out _));
            Workspace workspace = WorkspaceService.Resolve(user, "user:watched");
            Assert.NotNull(workspace);
            Assert.Equal(0, (await WorkspaceGit.Run(workspace, ["init"], CancellationToken.None)).ExitCode);
            File.WriteAllText(Path.Combine(workspace.Root, "change.txt"), "new change");
            JObject schedule = new() { ["id"] = "watch", ["title"] = "Watch", ["enabled"] = true, ["workspaceStamp"] = "old-stamp",
                ["task"] = new JObject { ["mode"] = "independent", ["workspace"] = workspace.Id,
                    ["triggers"] = new JArray(new JObject { ["kind"] = "event", ["event"] = "workspace" }) } };
            Assert.Null(ScheduleWorkspaceScope.Bind(user, schedule, true));
            string approved = schedule.Value<string>(ScheduleWorkspaceScope.Token);
            schedule[ScheduleWorkspaceScope.Token] = "stale";
            Assert.True(ScheduleStore.Save(user, schedule));
            static IGrouping<(string Workspace, string Token, string Project, string Revision), JObject> Group(JObject item)
                => new[] { item }.GroupBy(s => (Workspace: ScheduleWorkspaceScope.Workspace(s), Token: s.Value<string>(ScheduleWorkspaceScope.Token),
                    Project: s.Value<string>(ScheduleWorkspaceScope.Project), Revision: s[ScheduleWorkspaceScope.Revision]?.ToString())).Single();
            await TaskEvents.WatchAsync(user, Group(schedule));
            Assert.Equal("old-stamp", ScheduleStore.Get(user, "watch").Value<string>("workspaceStamp"));
            schedule[ScheduleWorkspaceScope.Token] = approved;
            Assert.True(ScheduleStore.Save(user, schedule));
            await TaskEvents.WatchAsync(user, Group(schedule));
            Assert.NotEqual("old-stamp", ScheduleStore.Get(user, "watch").Value<string>("workspaceStamp"));
            JObject observed = ScheduleStore.Get(user, "watch");
            JObject rebound = (JObject)observed.DeepClone();
            rebound[ScheduleWorkspaceScope.Token] = "a-different-scope";
            Assert.True(ScheduleStore.Save(user, rebound));
            ScheduleRunResult staleEvent = await TaskEvents.StartWatchedOccurrence(user, observed, workspace.Id, 1);
            Assert.False(staleEvent.Started);
            Assert.Contains("No matching", staleEvent.Reason);
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.NoPersist = previousNoPersist;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = append;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
