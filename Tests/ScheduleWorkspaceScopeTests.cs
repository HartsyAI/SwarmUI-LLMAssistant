using System.Runtime.CompilerServices;
using System.Diagnostics;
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
    private static void Git(string cwd, params string[] args)
    {
        ProcessStartInfo start = new("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start);
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
    }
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
        List<(string Repo, string Tree)> worktrees = [];
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            JObject invalidWorktreeChat = new() { ["mode"] = "code", ["workspace"] = "user:task", [ProjectWorktrees.Field] = "invalid" };
            Assert.NotNull(ScheduleWorkspaceScope.Capture(user, new JObject { ["task"] = new JObject { ["workspace"] = "user:task" } }, invalidWorktreeChat));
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
            Workspace projectWorkspace = WorkspaceService.Resolve(user, "user:task");
            Git(projectWorkspace.Root, "init");
            Git(projectWorkspace.Root, "config", "user.name", "Worktree Test");
            Git(projectWorkspace.Root, "config", "user.email", "worktree@example.invalid");
            Git(projectWorkspace.Root, "add", "task.txt");
            Git(projectWorkspace.Root, "commit", "-m", "base");
            JObject parentBinding = new() { ["mode"] = "code", ["workspace"] = projectWorkspace.Id,
                ["projectId"] = project["id"], ["projectRevision"] = project["revision"] };
            string parentScope = WorkspaceScope.Compute(user, parentBinding);
            JObject parent = ThreadStorageService.CreateThread(user, "default", "Parent", "code", projectWorkspace.Id,
                project.Value<string>("id"), project.Value<long>("revision"), parentScope);
            Program.NoPersist = true;
            Assert.Equal(ProjectWorktrees.NoPersistError, (await ProjectWorktrees.Create(user, projectWorkspace, CancellationToken.None)).Error);
            Assert.Equal(ProjectWorktrees.NoPersistError, SessionManager.CreateChild(user, parent, "model",
                new("Blocked", null, null, "ask", null, IsolatedWorkspaceId: projectWorkspace.Id),
                new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject()).Error);
            JObject blockedWorktree = await ProjectWorktreeEndpoints.LLMAssistantCreateProjectWorktree(session, parent.Value<string>("id"), projectWorkspace.Id, projectWorkspace.Id, parentScope);
            Assert.Equal(ProjectWorktrees.NoPersistError, blockedWorktree.Value<string>("error"));
            Program.NoPersist = false;
            List<JObject> isolatedChildren = [];
            for (int i = 0; i < 2; i++)
            {
                (JObject pending, string pendingError) = SessionManager.CreateChild(user, parent, "model",
                    new("Isolated", null, null, "ask", null, IsolatedWorkspaceId: projectWorkspace.Id),
                    new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject());
                Assert.Null(pendingError);
                Assert.Null(WorkspaceScope.Compute(user, pending));
                Assert.Null(pending["scopeToken"]);
                Assert.Null(WorkspaceService.ResolveForThread(user, pending));
                if (i == 0)
                {
                    (JObject overLimit, string limitError) = SessionManager.CreateChild(user, parent, "model",
                        new("Too many", null, null, "ask", null), new() { MaxDepth = 1, MaxChildrenPerParent = 1 }, new JObject());
                    Assert.Null(overLimit);
                    Assert.NotNull(limitError);
                }
                (JObject tree, string treeError) = await ProjectWorktrees.Create(user, projectWorkspace, CancellationToken.None);
                Assert.Null(treeError);
                JObject candidate = (JObject)pending.DeepClone();
                candidate[ProjectWorktrees.Field] = new JObject { [projectWorkspace.Id] = tree.DeepClone() };
                Workspace treeWorkspace = ProjectWorktrees.Resolve(user, candidate, projectWorkspace);
                Assert.NotNull(treeWorkspace);
                worktrees.Add((projectWorkspace.Root, treeWorkspace.Root));
                (JObject stale, string staleError) = SessionManager.CompleteIsolatedChild(user, parent.Value<string>("id"), pending.Value<string>("id"), "stale",
                    projectWorkspace.Id, pending["worktreePending"].Value<string>("nonce"), tree);
                Assert.Null(stale);
                Assert.NotNull(staleError);
                Assert.NotNull(ThreadStorageService.GetThread(user, pending.Value<string>("id"))["worktreePending"]);
                user.CalculatedRole.Data.PermissionFlags.Remove("*");
                try
                {
                    Assert.Null(SessionManager.CompleteIsolatedChild(user, parent.Value<string>("id"), pending.Value<string>("id"), parentScope,
                        projectWorkspace.Id, pending["worktreePending"].Value<string>("nonce"), tree).Child);
                }
                finally { user.CalculatedRole.Data.PermissionFlags.Add("*"); }
                (SessionLifecycle.Deletion deletion, string deletionError) = SessionLifecycle.BeginDeletion(user, pending.Value<string>("id"));
                Assert.Null(deletionError);
                using (deletion)
                {
                    Assert.Null(SessionManager.CompleteIsolatedChild(user, parent.Value<string>("id"), pending.Value<string>("id"), parentScope,
                        projectWorkspace.Id, pending["worktreePending"].Value<string>("nonce"), tree).Child);
                }
                Assert.True(File.Exists(Path.Combine(treeWorkspace.Root, "task.txt")));
                (JObject ready, string readyError) = SessionManager.CompleteIsolatedChild(user, parent.Value<string>("id"), pending.Value<string>("id"), parentScope,
                    projectWorkspace.Id, pending["worktreePending"].Value<string>("nonce"), tree);
                Assert.Null(readyError);
                Assert.NotNull(ready["scopeToken"]);
                Assert.Equal(ready.Value<string>("scopeToken"), WorkspaceScope.Compute(user, ready));
                Assert.Equal(treeWorkspace.Root, WorkspaceService.ResolveForThread(user, ready).Root);
                isolatedChildren.Add(ready);
            }
            Workspace firstIsolated = WorkspaceService.ResolveForThread(user, isolatedChildren[0]);
            Workspace secondIsolated = WorkspaceService.ResolveForThread(user, isolatedChildren[1]);
            Assert.NotEqual(firstIsolated.Root, secondIsolated.Root);
            File.WriteAllText(Path.Combine(firstIsolated.Root, "task.txt"), "first agent");
            Assert.Equal("approved workspace", File.ReadAllText(Path.Combine(secondIsolated.Root, "task.txt")));
            Assert.Equal("approved workspace", File.ReadAllText(Path.Combine(projectWorkspace.Root, "task.txt")));
            // A schedule stores its own immutable copy of the worktree binding, and recreating a host
            // or child must never substitute the original checkout.
            JObject worktreeBinding = isolatedChildren[0];
            JObject worktreeSchedule = new() { ["id"] = "worktree-schedule", ["title"] = "Worktree schedule", ["assistantId"] = "default", ["approvalMode"] = "ask",
                ["task"] = new JObject { ["workspace"] = projectWorkspace.Id, ["mode"] = "independent" } };
            Assert.Null(ScheduleWorkspaceScope.Capture(user, worktreeSchedule, worktreeBinding));
            Assert.Equal(worktreeBinding.Value<string>("scopeToken"), worktreeSchedule.Value<string>(ScheduleWorkspaceScope.Token));
            Assert.True(ScheduleStore.Save(user, worktreeSchedule));
            JObject restoredSchedule = ScheduleStore.Get(user, "worktree-schedule");
            Assert.Null(ScheduleWorkspaceScope.Error(user, restoredSchedule));
            Assert.Equal(firstIsolated.Root, ScheduleWorkspaceScope.Resolve(user, restoredSchedule).Root);
            Assert.Equal(1, (await TaskEvents.SnapshotAsync(ScheduleWorkspaceScope.Resolve(user, restoredSchedule), CancellationToken.None)).Count);
            Assert.Equal(0, (await TaskEvents.SnapshotAsync(projectWorkspace, CancellationToken.None)).Count);
            (JObject worktreeHost, string worktreeHostError) = ScheduleService.EnsureHost(user, restoredSchedule, new JObject());
            Assert.Null(worktreeHostError);
            Assert.True(JToken.DeepEquals(worktreeBinding[ProjectWorktrees.Field], worktreeHost[ProjectWorktrees.Field]));
            (JObject worktreeRun, string worktreeRunError) = SessionManager.CreateChild(user, worktreeHost, "model", new("Run", null, null, "ask", null),
                new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject());
            Assert.Null(worktreeRunError);
            Assert.Equal(firstIsolated.Root, WorkspaceService.ResolveForThread(user, worktreeRun).Root);
            JObject tampered = (JObject)restoredSchedule.DeepClone();
            tampered[ScheduleWorkspaceScope.Worktrees][projectWorkspace.Id]["id"] = Guid.NewGuid().ToString("N");
            Assert.NotNull(ScheduleWorkspaceScope.Error(user, tampered));
            JObject staleProject = (JObject)restoredSchedule.DeepClone();
            staleProject[ScheduleWorkspaceScope.Revision] = project.Value<long>("revision") + 1;
            Assert.NotNull(ScheduleWorkspaceScope.Error(user, staleProject));
            user.CalculatedRole.Data.PermissionFlags.Remove("*");
            try { Assert.NotNull(ScheduleWorkspaceScope.Error(user, restoredSchedule)); }
            finally { user.CalculatedRole.Data.PermissionFlags.Add("*"); }
            JObject legacyWorktree = new() { ["id"] = "legacy-worktree", ["title"] = "Legacy worktree", ["assistantId"] = "default",
                ["approvalMode"] = "ask", [ScheduleWorkspaceScope.LegacyWorkspace] = projectWorkspace.Id };
            Assert.Null(ScheduleWorkspaceScope.Capture(user, legacyWorktree, worktreeBinding));
            Assert.Equal(firstIsolated.Root, ScheduleWorkspaceScope.Resolve(user, legacyWorktree).Root);
            Assert.True(ScheduleStore.Save(user, legacyWorktree));
            (JObject legacyTreeHost, string legacyTreeError) = ScheduleService.EnsureHost(user, ScheduleStore.Get(user, "legacy-worktree"), new JObject());
            Assert.Null(legacyTreeError);
            Assert.Equal("chat", legacyTreeHost.Value<string>("mode"));
            Assert.True(WorkspaceScope.IsChatCodeScopeCurrent(user, legacyTreeHost));
            Assert.Equal(firstIsolated.Root, WorkspaceService.ResolveForThread(user, legacyTreeHost).Root);
            JObject otherMember = new() { ["task"] = new JObject { ["workspace"] = "user:docs" } };
            Assert.Null(ScheduleWorkspaceScope.Capture(user, otherMember, worktreeBinding));
            Assert.Null(otherMember[ScheduleWorkspaceScope.Token]);
            Assert.Contains("review", ScheduleWorkspaceScope.Error(user, otherMember), StringComparison.OrdinalIgnoreCase);
            Assert.Null(ScheduleWorkspaceScope.Bind(user, otherMember, true));
            Assert.Null(ScheduleWorkspaceScope.Error(user, otherMember));
            JObject discovered = await ProjectWorktreeEndpoints.LLMAssistantListProjectWorktrees(session, parent.Value<string>("id"), projectWorkspace.Id, projectWorkspace.Id, parentScope);
            Assert.True(discovered.Value<bool>("success"));
            Assert.Equal(2, ((JArray)discovered["worktrees"]).Count);
            JObject unauthorizedDiscovery = await ProjectWorktreeEndpoints.LLMAssistantListProjectWorktrees(session, parent.Value<string>("id"), "user:not-a-member", projectWorkspace.Id, parentScope);
            Assert.False(unauthorizedDiscovery.Value<bool>("success"));
            JObject staleDiscovery = await ProjectWorktreeEndpoints.LLMAssistantListProjectWorktrees(session, parent.Value<string>("id"), projectWorkspace.Id, projectWorkspace.Id, "stale");
            Assert.False(staleDiscovery.Value<bool>("success"));
            Workspace docsWorkspace = WorkspaceService.Resolve(user, "user:docs");
            Git(docsWorkspace.Root, "init");
            Git(docsWorkspace.Root, "config", "user.name", "Worktree Test");
            Git(docsWorkspace.Root, "config", "user.email", "worktree@example.invalid");
            File.WriteAllText(Path.Combine(docsWorkspace.Root, "docs.txt"), "docs base");
            Git(docsWorkspace.Root, "add", "docs.txt");
            Git(docsWorkspace.Root, "commit", "-m", "base");
            (string approvedHead, string headError) = await ProjectWorktrees.Head(docsWorkspace, CancellationToken.None);
            Assert.Null(headError);
            File.WriteAllText(Path.Combine(docsWorkspace.Root, "docs.txt"), "new head");
            Git(docsWorkspace.Root, "add", "docs.txt");
            Git(docsWorkspace.Root, "commit", "-m", "new head");
            (JObject changedHeadTree, string changedHeadError) = await ProjectWorktrees.Create(user, docsWorkspace, CancellationToken.None, expectedCommit: approvedHead);
            Assert.Null(changedHeadTree);
            Assert.Contains("changed after approval", changedHeadError);
            (JObject docsPending, string docsPendingError) = SessionManager.CreateChild(user, parent, "model",
                new("Docs", null, null, "ask", null, IsolatedWorkspaceId: docsWorkspace.Id), new() { MaxDepth = 1, MaxChildrenPerParent = 4 }, new JObject());
            Assert.Null(docsPendingError);
            (JObject docsTree, string docsTreeError) = await ProjectWorktrees.Create(user, docsWorkspace, CancellationToken.None);
            Assert.Null(docsTreeError);
            JObject docsCandidate = (JObject)docsPending.DeepClone();
            docsCandidate[ProjectWorktrees.Field] = new JObject { [docsWorkspace.Id] = docsTree.DeepClone() };
            Workspace docsTreeWorkspace = ProjectWorktrees.Resolve(user, docsCandidate, docsWorkspace);
            worktrees.Add((docsWorkspace.Root, docsTreeWorkspace.Root));
            (JObject docsReady, string docsReadyError) = SessionManager.CompleteIsolatedChild(user, parent.Value<string>("id"), docsPending.Value<string>("id"), parentScope,
                docsWorkspace.Id, docsPending["worktreePending"].Value<string>("nonce"), docsTree);
            Assert.Null(docsReadyError);
            Assert.Equal(docsWorkspace.Id, docsReady.Value<string>("workspace"));
            Assert.Equal(docsTreeWorkspace.Root, WorkspaceService.ResolveForThread(user, docsReady).Root);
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
            foreach ((string repo, string tree) in worktrees)
                if (Directory.Exists(repo) && Directory.Exists(tree)) Git(repo, "worktree", "remove", "--force", tree);
            Program.Sessions = previousSessions;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = append;
            Program.NoPersist = previousNoPersist;
            if (Directory.Exists(temp))
            {
                EnumerationOptions options = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.EnumerateFiles(temp, "*", options)) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Directory.Delete(temp, true);
            }
        }
    }
}
