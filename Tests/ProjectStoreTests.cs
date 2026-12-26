using System.Runtime.CompilerServices;
using System.IO;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Project membership is per user, revisioned, and cannot itself grant a workspace.</summary>
[Collection("Schedule store isolation")]
public class ProjectStoreTests
{
    [Fact]
    public void SharedRootLabelEditPreservesLegacyRegistrationButReadditionGetsNewGeneration()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "root-generation-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "root-shared-" + Guid.NewGuid().ToString("N"));
        SessionHandler priorSessions = Program.Sessions;
        bool priorPersist = Program.NoPersist;
        string folder = Path.Combine(Path.GetTempPath(), "llma-root-generation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            SettingsService.ReplaceSharedSettings(new JObject { [WorkspaceService.RootsKey] = new JObject { ["legacy"] = new JObject { ["path"] = folder, ["label"] = "Before" } } });
            Assert.Null(WorkspaceService.Resolve(user, "root:legacy").Incarnation);
            Assert.Equal("legacy", WorkspaceService.SaveRoot("legacy", folder, "After", user, out string error));
            Assert.Null(error);
            Assert.Null(WorkspaceService.Resolve(user, "root:legacy").Incarnation);
            Assert.True(WorkspaceService.DeleteRoot("legacy", user));
            Assert.Equal("legacy", WorkspaceService.SaveRoot("legacy", folder, "Re-added", user, out error));
            Assert.Null(error);
            Assert.False(string.IsNullOrEmpty(WorkspaceService.Resolve(user, "root:legacy").Incarnation));
        }
        finally
        {
            Program.Sessions = priorSessions;
            Program.NoPersist = priorPersist;
            Directory.Delete(folder, recursive: true);
        }
    }
    private static JObject Empty() => new() { ["version"] = 1, ["projects"] = new JArray() };
    private static JArray Members(params (string Alias, string Id)[] values)
        => new(values.Select(value => new JObject { ["alias"] = value.Alias, ["workspaceId"] = value.Id }));
    private static JObject Create(string name, JArray members) => new() { ["action"] = "create", ["name"] = name, ["members"] = members };
    private static JObject Update(JObject project, long revision, JArray members) => new()
    {
        ["action"] = "update", ["projectId"] = project.Value<string>("id"), ["expectedRevision"] = revision,
        ["name"] = project.Value<string>("name"), ["members"] = members
    };

    private static User MakeUser(SessionHandler handler, string id, bool code = true)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.CalculatedRole = new Role("project-test");
        if (code) user.CalculatedRole.Data.PermissionFlags.Add("*");
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    [Fact]
    public void Creating_two_members_keeps_only_identifiers_and_rejects_invalid_or_unlisted_members()
    {
        JObject data = Empty();
        HashSet<string> available = new(StringComparer.Ordinal) { "user:alpha", "root:shared" };
        JArray members = Members(("app", "user:alpha"), ("api", "root:shared"));
        ((JObject)members[0])["path"] = "must not be stored";
        (JObject project, string error) = ProjectStore.Apply(data, Create("My project", members), available);
        Assert.Null(error);
        Assert.Equal(1L, project.Value<long>("revision"));
        Assert.Equal(2, ((JArray)project["members"]).Count);
        Assert.Null(project["members"][0]["path"]);
        string saved = data.ToString();
        Assert.NotNull(ProjectStore.Apply(data, Create("other", Members(("same", "user:alpha"), ("SAME", "root:shared"))), available).Error);
        Assert.NotNull(ProjectStore.Apply(data, Create("other", Members(("one", "user:alpha"), ("two", "user:alpha"))), available).Error);
        Assert.NotNull(ProjectStore.Apply(data, Create("other", Members(("bad/path", "user:alpha"))), available).Error);
        Assert.NotNull(ProjectStore.Apply(data, Create("other", Members(("private", "user:not-authorized"))), available).Error);
        Assert.NotNull(ProjectStore.Apply(data, Create("bad\nname", new JArray()), available).Error);
        Assert.Equal(saved, data.ToString());
    }

    [Fact]
    public void Revision_checks_prevent_stale_updates_and_existing_unavailable_members_can_be_removed()
    {
        JObject data = Empty();
        HashSet<string> available = new(StringComparer.Ordinal) { "user:alpha", "root:shared" };
        JObject project = ProjectStore.Apply(data, Create("Test", Members(("a", "user:alpha"), ("b", "root:shared"))), available).Project;
        available.Remove("root:shared");
        Assert.Null(ProjectStore.Apply(data, Update(project, 1, Members(("a", "user:alpha"), ("old", "root:shared"))), available).Error);
        Assert.Equal(2L, project.Value<long>("revision"));
        string saved = data.ToString();
        Assert.NotNull(ProjectStore.Apply(data, Update(project, 1, Members(("a", "user:alpha"))), available).Error);
        Assert.NotNull(ProjectStore.Apply(data, Update(project, 2, Members(("a", "user:alpha"), ("new", "root:foreign"))), available).Error);
        Assert.Equal(saved, data.ToString());
        Assert.Null(ProjectStore.Apply(data, Update(project, 2, Members(("a", "user:alpha"))), available).Error);
        Assert.Equal(3L, project.Value<long>("revision"));
        Assert.NotNull(ProjectStore.Apply(data, new JObject { ["action"] = "delete", ["projectId"] = project["id"], ["expectedRevision"] = 2 }, available).Error);
        Assert.Null(ProjectStore.Apply(data, new JObject { ["action"] = "delete", ["projectId"] = project["id"], ["expectedRevision"] = 3 }, available).Error);
        Assert.Empty((JArray)data["projects"]);
    }

    [Fact]
    public void Store_reads_only_the_current_authorized_account_and_fails_closed_on_corruption_or_recreation()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        string id = "project-user-" + Guid.NewGuid().ToString("N");
        User first = MakeUser(handler, id), other = MakeUser(handler, id + "-other"), denied = MakeUser(handler, id + "-denied", false);
        bool noPersist = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject data = Empty();
            JObject project = ProjectStore.Apply(data, Create("Private project", Members(("a", "user:alpha"))), ["user:alpha"]).Project;
            first.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, data.ToString());
            Assert.Single(ProjectStore.List(first).Projects);
            Assert.Empty(ProjectStore.List(other).Projects);
            Assert.NotNull(ProjectStore.Get(other, project.Value<string>("id")).Error);
            Assert.NotNull(ProjectStore.List(denied).Error);
            JArray detached = ProjectStore.List(first).Projects;
            detached.Clear();
            Assert.Single(ProjectStore.List(first).Projects);
            first.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, "{invalid private data");
            Assert.Equal("The saved projects could not be read.", ProjectStore.List(first).Error);
            Assert.Equal("{invalid private data", first.GetGenericData(ThreadStorageService.DataName, ProjectStore.DataKey));
            first.MayCreateSessions = false;
            User recreated = MakeUser(handler, id);
            recreated.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, Empty().ToString());
            Assert.NotNull(ProjectStore.List(first).Error);
            Assert.Empty(ProjectStore.List(recreated).Projects);
        }
        finally { Program.NoPersist = noPersist; }
    }

    [Fact]
    public void No_persist_and_unknown_operations_fail_without_touching_the_store()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "project-nopersist");
        bool noPersist = Program.NoPersist;
        try
        {
            Program.NoPersist = true;
            Assert.NotNull(ProjectStore.Change(user, Create("No save", new JArray())).Error);
            Assert.Null(user.GetGenericData(ThreadStorageService.DataName, ProjectStore.DataKey));
            Assert.NotNull(ProjectStore.Apply(Empty(), new JObject { ["action"] = "unknown" }, []).Error);
        }
        finally { Program.NoPersist = noPersist; }
    }

    [Fact]
    public async Task Routes_reject_users_without_code_permission_and_do_not_persist_when_disabled()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User denied = MakeUser(handler, "project-route-denied", false);
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = denied;
        JObject request = new() { ["command"] = Create("Example", new JArray()) };
        Assert.False((await ProjectEndpoints.LLMAssistantGetProjects(session)).Value<bool>("success"));
        Assert.False((await ProjectEndpoints.LLMAssistantChangeProject(session, request)).Value<bool>("success"));
        Assert.Null(denied.GetGenericData(ThreadStorageService.DataName, ProjectStore.DataKey));
        User allowed = MakeUser(handler, "project-route-nopersist");
        session.User = allowed;
        bool noPersist = Program.NoPersist;
        try
        {
            Program.NoPersist = true;
            Assert.False((await ProjectEndpoints.LLMAssistantChangeProject(session, request)).Value<bool>("success"));
            Assert.Null(allowed.GetGenericData(ThreadStorageService.DataName, ProjectStore.DataKey));
        }
        finally { Program.NoPersist = noPersist; }
    }

    [Fact]
    public async Task Project_tools_reject_ambiguous_foreign_and_stale_scope_before_accessing_any_workspace()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "project-scope-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        bool noPersist = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject data = Empty();
            JObject project = ProjectStore.Apply(data, Create("Test", Members(("one", "user:one"), ("two", "user:two"))), ["user:one", "user:two"]).Project;
            user.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, data.ToString());
            string id = project.Value<string>("id");
            JObject thread = ThreadStorageService.CreateThread(user, "default", "Scoped", "code", "user:one", id, 1);
            ToolExecutionContext context = new() { Session = session, ThreadId = thread.Value<string>("id"), Args = new JObject { ["path"] = "file.txt" } };
            JObject missing = await new CodeReadTool().Execute(context);
            Assert.Contains("Choose a workspace", missing.Value<string>("error"));
            context.Args["workspaceId"] = "user:foreign";
            JObject foreign = await new CodeReadTool().Execute(context);
            Assert.Contains("not part", foreign.Value<string>("error"));
            project["revision"] = 2;
            user.SaveGenericData(ThreadStorageService.DataName, ProjectStore.DataKey, data.ToString());
            context.Args["workspaceId"] = "user:one";
            JObject stale = await new CodeReadTool().Execute(context);
            Assert.Contains("project changed", stale.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
        }
        finally { Program.NoPersist = noPersist; }
    }

    [Fact]
    public async Task Project_changes_and_chat_refresh_are_revision_checked_and_excluded_during_active_work()
    {
        using LiteDatabase database = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = database.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = MakeUser(handler, "project-e2e-" + Guid.NewGuid().ToString("N"));
        handler.GenericSharedUser = MakeUser(handler, "project-shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler previousSessions = Program.Sessions;
        string previousPath = Program.ServerSettings.Paths.OutputPath;
        bool previousAppend = Program.ServerSettings.Paths.AppendUserNameToOutputPath, noPersist = Program.NoPersist;
        string temp = Path.Combine(Path.GetTempPath(), "llma-project-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            Assert.NotNull(WorkspaceService.Create(user, "one", out _));
            Assert.NotNull(WorkspaceService.Create(user, "two", out _));
            JObject project = ProjectStore.Change(user, Create("Demo", Members(("one", "user:one"), ("two", "user:two")))).Project;
            Assert.NotNull(project);
            string projectId = project.Value<string>("id");
            JObject chat = ThreadStorageService.CreateThread(user, "default", "Project", "code", "user:one", projectId, 1);
            chat["scopeToken"] = WorkspaceScope.Compute(user, chat);
            ThreadStorageService.SaveThread(user, chat);
            string scopeToken = chat.Value<string>("scopeToken");
            string threadId = chat.Value<string>("id");
            Workspace firstRoot = WorkspaceService.Resolve(user, "user:one"), secondRoot = WorkspaceService.Resolve(user, "user:two");
            File.WriteAllText(Path.Combine(firstRoot.Root, "same.txt"), "first workspace");
            File.WriteAllText(Path.Combine(secondRoot.Root, "same.txt"), "second workspace");
            JObject firstFile = await WorkspaceEndpoints.LLMAssistantReadWorkspaceFile(session, threadId, "same.txt", expectedWorkspace: "user:one", expectedScope: scopeToken, workspaceId: "user:one");
            JObject secondFile = await WorkspaceEndpoints.LLMAssistantReadWorkspaceFile(session, threadId, "same.txt", expectedWorkspace: "user:one", expectedScope: scopeToken, workspaceId: "user:two");
            Assert.Contains("first workspace", firstFile.Value<string>("content"));
            Assert.Contains("second workspace", secondFile.Value<string>("content"));
            Assert.Equal("user:two", secondFile.Value<string>("workspaceId"));
            JObject foreignFile = await WorkspaceEndpoints.LLMAssistantReadWorkspaceFile(session, threadId, "same.txt", expectedWorkspace: "user:one", expectedScope: scopeToken, workspaceId: "user:foreign");
            Assert.False(foreignFile.Value<bool>("success"));
            ToolExecutionContext tool = new() { Session = session, ThreadId = threadId,
                Args = new JObject { ["path"] = "created.txt", ["content"] = "second only", ["workspaceId"] = "user:two" } };
            JObject write = await new CodeWriteTool().Execute(tool);
            Assert.True(write.Value<bool>("success"), write.ToString());
            Assert.False(File.Exists(Path.Combine(firstRoot.Root, "created.txt")));
            Assert.Equal("second only", File.ReadAllText(Path.Combine(secondRoot.Root, "created.txt")));
            Assert.Single(ChangeJournalService.List(user, threadId, secondRoot));
            Assert.Empty(ChangeJournalService.List(user, threadId, firstRoot));
            // A different chat or scheduled run holding any member blocks workspace mutations in this project.
            using (IDisposable busyRoot = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([ProjectWorktrees.Canonical(secondRoot.Root)], out _))
            {
                Assert.NotNull(busyRoot);
                JObject revertBusy = await WorkspaceEndpoints.LLMAssistantRevertWorkspaceChange(session, threadId, "created.txt", expectedWorkspace: "user:one", expectedScope: scopeToken, workspaceId: "user:two");
                Assert.Equal(WorkspaceOperationCoordinator.PhysicalScopeBusy, revertBusy.Value<string>("error"));
                Assert.Equal("second only", File.ReadAllText(Path.Combine(secondRoot.Root, "created.txt")));
                JObject instructionsBusy = await WorkspaceEndpoints.LLMAssistantAddWorkspaceInstructions(session, threadId, expectedWorkspace: "user:one", expectedScope: scopeToken);
                Assert.Equal(WorkspaceOperationCoordinator.PhysicalScopeBusy, instructionsBusy.Value<string>("error"));
                Assert.False(File.Exists(Path.Combine(firstRoot.Root, "AGENTS.md")));
            }
            using (IDisposable lease = WorkspaceOperationCoordinator.TryBegin(user, threadId, "user:one", out string leaseError, true, expectedScope: scopeToken))
            {
                Assert.NotNull(lease);
                Assert.Null(leaseError);
                Assert.NotNull(ProjectStore.Change(user, Update(project, 1, Members(("two", "user:two")))).Error);
            }
            JObject updated = ProjectStore.Change(user, Update(project, 1, Members(("two", "user:two")))).Project;
            Assert.Equal(2, updated.Value<long>("revision"));
            Assert.Null(WorkspaceService.ResolveForThread(user, ThreadStorageService.GetThread(user, threadId)));
            JObject invalid = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 2, "user:one", "user:one", scopeToken);
            Assert.False(invalid.Value<bool>("success"));
            JObject stale = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 1, "user:two", "user:one", scopeToken);
            Assert.False(stale.Value<bool>("success"));
            JObject unconfirmed = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 2, "user:two", "user:one", scopeToken);
            Assert.False(unconfirmed.Value<bool>("success"));
            Assert.Contains("Confirm", unconfirmed.Value<string>("error"));
            JObject preview = await WorkspaceEndpoints.LLMAssistantPreviewWorkspaceBinding(session, threadId, "user:two", "user:one", scopeToken, expectedProjectRevision: 2);
            Assert.True(preview.Value<bool>("success"), preview.ToString());
            Assert.True(preview.Value<bool>("requiresConfirmation"));
            JObject wrongCandidate = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 2, "user:two", "user:one", scopeToken, "wrong");
            Assert.False(wrongCandidate.Value<bool>("success"));
            JObject refreshed = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 2, "user:two", "user:one", scopeToken, preview.Value<string>("scopeCandidate"));
            Assert.True(refreshed.Value<bool>("success"), refreshed.ToString());
            Assert.Equal("user:two", refreshed["thread"].Value<string>("workspace"));
            Assert.Equal(2, refreshed["thread"].Value<long>("projectRevision"));
            Assert.NotNull(WorkspaceService.ResolveForThread(user, ThreadStorageService.GetThread(user, threadId)));
            JObject crossTab = await ProjectEndpoints.LLMAssistantRefreshThreadProject(session, threadId, projectId, 2, "user:two", "user:one", scopeToken);
            Assert.False(crossTab.Value<bool>("success"));
        }
        finally
        {
            Program.Sessions = previousSessions;
            Program.NoPersist = noPersist;
            Program.ServerSettings.Paths.OutputPath = previousPath;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = previousAppend;
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
