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
public class LinkedTaskLifecycleTests
{
    [Fact]
    public async Task Stop_run_cancels_queued_occurrence_without_disabling_schedule_and_reconcile_clears_stale_wait()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "stop-test-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "stop-shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        bool previousNoPersist = Program.NoPersist;
        Program.Sessions = handler;
        Program.NoPersist = false;
        try
        {
            JObject schedule = new() { ["id"] = "stop", ["enabled"] = true, ["title"] = "Stop test", ["assistantId"] = "default",
                ["approvalMode"] = "ask", ["task"] = new JObject { ["mode"] = "independent", ["triggers"] = new JArray() } };
            Assert.True(ScheduleStore.Save(user, schedule));
            JObject run = ThreadStorageService.CreateThread(user, "default", "Queued");
            TaskRuntime runtime = new(user, schedule, new JObject { ["kind"] = "manual" }, new JObject());
            Assert.True(runtime.StartSession(session, run.Value<string>("id"), new() { MaxRunningPerUser = 0 }, [], "model").Started);
            JObject stopped = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "stop", ["stopRun"] = true });
            Assert.True(stopped.Value<bool>("success"));
            for (int i = 0; i < 100 && TaskRuntime.IsLive(user, "stop"); i++) await Task.Delay(20);
            Assert.False(TaskRuntime.IsLive(user, "stop"));
            Assert.True(ScheduleStore.Get(user, "stop").Value<bool>("enabled"));
            Assert.False((await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "stop", ["stopRun"] = true })).Value<bool>("success"));
            ScheduleStore.Mutate(user, "stop", s => { s["workspaceWait"] = true; return true; });
            TaskRuntime.Reconcile(user, ScheduleStore.List(user));
            Assert.Null(ScheduleStore.Get(user, "stop")["workspaceWait"]);
        }
        finally { Program.Sessions = previousSessions; Program.NoPersist = previousNoPersist; }
    }

    [Fact]
    public async Task Unlink_preserves_scope_and_history_pauses_and_rejects_chat_rules_or_stale_requests()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "unlink-test-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "unlink-shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        bool previousNoPersist = Program.NoPersist;
        Program.Sessions = handler;
        Program.NoPersist = false;
        try
        {
            JObject schedule = new() { ["id"] = "unlink", ["enabled"] = true, ["source"] = "assistant", ["createdBy"] = "chat-a",
                ["workspaceScopeToken"] = "approved", ["workspaceProjectId"] = "project", ["workspaceProjectRevision"] = 4,
                ["workspaceWorktrees"] = new JObject { ["member"] = "tree" }, ["history"] = new JArray(new JObject { ["result"] = "done" }),
                ["nextRunAt"] = "2030-01-01T00:00:00Z", ["task"] = new JObject { ["mode"] = "linked", ["threadId"] = "chat-a",
                    ["workspace"] = "user:repo", ["triggers"] = new JArray(new JObject { ["kind"] = "idle", ["minutes"] = 30 }) } };
            Assert.True(ScheduleStore.Save(user, schedule));
            JObject beforeBlockedUnlink = ScheduleStore.Get(user, "unlink");
            JObject request = new() { ["scheduleId"] = "unlink", ["unlinkChat"] = "chat-a" };
            JObject blocked = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, request);
            Assert.Contains("chat triggers", blocked.Value<string>("error"));
            Assert.True(JToken.DeepEquals(beforeBlockedUnlink, ScheduleStore.Get(user, "unlink")));
            schedule["task"]["triggers"] = new JArray(new JObject { ["kind"] = "event", ["event"] = "message" });
            Assert.True(ScheduleStore.Save(user, schedule));
            blocked = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, request);
            Assert.Contains("chat triggers", blocked.Value<string>("error"));
            schedule["task"]["triggers"] = new JArray(new JObject { ["kind"] = "manual" });
            schedule["task"]["branches"] = new JArray(new JObject { ["when"] = new JObject { ["field"] = "chat.example", ["op"] = "exists" }, ["actions"] = new JArray(new JObject { ["kind"] = "skip" }) });
            Assert.True(ScheduleStore.Save(user, schedule));
            blocked = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, request);
            Assert.Contains("chat conditions", blocked.Value<string>("error"));
            ((JObject)schedule["task"]).Remove("branches");
            Assert.True(ScheduleStore.Save(user, schedule));
            JObject busy = ScheduleService.WithoutOccurrence(user, "unlink", () => ScheduleEndpoints.LLMAssistantSaveSchedule(session, request).GetAwaiter().GetResult(), new JObject());
            Assert.Contains("starting or running", busy.Value<string>("error"));
            JObject stale = (JObject)schedule.DeepClone();
            schedule["title"] = "changed";
            Assert.True(ScheduleStore.Save(user, schedule));
            Assert.Contains("changed", ScheduleEndpoints.Unlink(user, stale, "chat-a").Value<string>("error"));
            JObject result = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, request);
            Assert.True(result.Value<bool>("success"));
            JObject saved = ScheduleStore.Get(user, "unlink");
            Assert.False(saved.Value<bool>("enabled"));
            Assert.Null(saved["createdBy"]);
            Assert.Null(saved["task"]["threadId"]);
            Assert.Equal("independent", saved["task"].Value<string>("mode"));
            Assert.Equal("approved", saved.Value<string>("workspaceScopeToken"));
            Assert.True(JToken.DeepEquals(schedule["workspaceWorktrees"], saved["workspaceWorktrees"]));
            Assert.True(JToken.DeepEquals(schedule["history"], saved["history"]));
            Assert.Equal("user:repo", saved["task"].Value<string>("workspace"));
            Assert.Null(saved["nextRunAt"]);
            JObject again = await ScheduleEndpoints.LLMAssistantSaveSchedule(session, request);
            Assert.Contains("no longer linked", again.Value<string>("error"));

            JObject distinct = new() { ["id"] = "distinct", ["createdBy"] = "chat-a", ["enabled"] = true,
                ["task"] = new JObject { ["mode"] = "linked", ["threadId"] = "chat-b" } };
            Assert.True(ScheduleStore.Save(user, distinct));
            Assert.True((await ScheduleEndpoints.LLMAssistantSaveSchedule(session, new JObject { ["scheduleId"] = "distinct", ["unlinkChat"] = "chat-a" })).Value<bool>("success"));
            Assert.Equal("chat-b", ScheduleStore.Get(user, "distinct")["task"].Value<string>("threadId"));
        }
        finally { Program.Sessions = previousSessions; Program.NoPersist = previousNoPersist; }
    }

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
            JObject unlinkWhileQueued = await ScheduleEndpoints.LLMAssistantSaveSchedule(session,
                new JObject { ["scheduleId"] = "linked-claim", ["unlinkChat"] = sourceId });
            Assert.Contains("starting or running", unlinkWhileQueued.Value<string>("error"));
            Assert.Equal(sourceId, ScheduleStore.Get(user, "linked-claim")["task"].Value<string>("threadId"));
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
