using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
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
}
