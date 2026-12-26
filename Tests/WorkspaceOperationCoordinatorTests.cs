using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class WorkspaceOperationCoordinatorTests
{
    [Fact]
    public void Blocker_details_are_only_visible_to_the_owner_and_disappear_on_release()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        using IDisposable owner = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([root], out _, "alice", "private-chat", "private-task");
        JObject mine = WorkspaceOperationCoordinator.PhysicalBlockerForRoots("alice", [Path.Combine(root, "nested")]);
        Assert.Equal("task", mine.Value<string>("kind"));
        Assert.Equal("private-task", mine.Value<string>("taskId"));
        JObject theirs = WorkspaceOperationCoordinator.PhysicalBlockerForRoots("bob", [root]);
        Assert.Equal("other", theirs.Value<string>("kind"));
        Assert.Null(theirs["threadId"]);
        Assert.Null(theirs["taskId"]);
        owner.Dispose();
        Assert.Null(WorkspaceOperationCoordinator.PhysicalBlockerForRoots("alice", [root]));
    }

    [Fact]
    public void Physical_roots_are_reserved_atomically_and_released_for_other_operations()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        string nested = Path.Combine(root, "nested");
        string independent = root + "-other";
        string third = root + "-third";
        using IDisposable first = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([root, independent], out string firstError);
        Assert.NotNull(first);
        Assert.Null(firstError);
        Assert.Null(WorkspaceOperationCoordinator.TryBeginPhysicalRoots([nested, third], out string busy));
        Assert.Equal(WorkspaceOperationCoordinator.PhysicalScopeBusy, busy);
        // The failed multi-root reservation must not have retained its otherwise free root.
        using (IDisposable free = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([third], out _)) Assert.NotNull(free);
        first.Dispose();
        first.Dispose();
        using IDisposable next = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([nested, independent], out _);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task Competing_physical_reservations_have_only_one_owner()
    {
        string path = Path.GetFullPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        using ManualResetEventSlim start = new(false);
        Task<IDisposable>[] attempts = Enumerable.Range(0, 12).Select(index => Task.Run(() =>
        {
            start.Wait();
            return WorkspaceOperationCoordinator.TryBeginPhysicalRoots([path], out _);
        })).ToArray();
        start.Set();
        IDisposable[] results = await Task.WhenAll(attempts);
        Assert.Single(results.Where(lease => lease is not null));
        foreach (IDisposable lease in results) lease?.Dispose();
        using IDisposable after = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([path], out _);
        Assert.NotNull(after);
    }

    [Fact]
    public void Canonical_aliases_share_the_same_reservation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "llm-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "child"));
        try
        {
            string first = ProjectWorktrees.Canonical(directory);
            string alias = ProjectWorktrees.Canonical(Path.Combine(directory, "child", ".."));
            using IDisposable owner = WorkspaceOperationCoordinator.TryBeginPhysicalRoots([first], out _);
            Assert.NotNull(owner);
            Assert.Null(WorkspaceOperationCoordinator.TryBeginPhysicalRoots([alias], out string busy));
            Assert.Equal(WorkspaceOperationCoordinator.PhysicalScopeBusy, busy);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void Operations_hold_workspace_stable_and_reject_stale_clients()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = "scope-" + Guid.NewGuid().ToString("N") };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        bool previous = Program.NoPersist;
        Program.NoPersist = false;
        try
        {
            JObject legacy = ThreadStorageService.CreateThread(user, "default", "legacy", "code", "user:first");
            Assert.Null(WorkspaceOperationCoordinator.TryBegin(user, legacy.Value<string>("id"), "user:first", out _, requireCodeExpectation: true));
            JObject thread = ThreadStorageService.CreateThread(user, "default", "test", "chat", "user:first");
            string id = thread.Value<string>("id");
            Assert.Null(WorkspaceOperationCoordinator.TryBeginChange(user, "missing", null, out _, requireCodeExpectation: false));
            using (IDisposable deletion = WorkspaceOperationCoordinator.TryBeginChange(user, "missing", null, out _, requireCodeExpectation: false, allowMissing: true))
            {
                Assert.NotNull(deletion);
                Assert.Null(WorkspaceOperationCoordinator.TryBegin(user, "missing", null, out _));
            }
            Assert.Null(WorkspaceOperationCoordinator.TryBegin(user, id, "user:other", out _, requireCodeExpectation: true));
            IDisposable first = WorkspaceOperationCoordinator.TryBegin(user, id, "user:first", out _, requireCodeExpectation: true);
            Assert.NotNull(first);
            using (IDisposable direct = WorkspaceOperationCoordinator.TryBeginExecution(user, id, direct: true))
            using (IDisposable otherDirect = WorkspaceOperationCoordinator.TryBeginExecution(user, id, direct: true))
            {
                Assert.NotNull(direct);
                Assert.NotNull(otherDirect);
                Assert.Null(WorkspaceOperationCoordinator.TryBeginExecution(user, id));
            }
            using (IDisposable turn = WorkspaceOperationCoordinator.TryBeginExecution(user, id))
            {
                Assert.NotNull(turn);
                Assert.Null(WorkspaceOperationCoordinator.TryBeginExecution(user, id));
                Assert.Null(WorkspaceOperationCoordinator.TryBeginExecution(user, id, direct: true));
            }
            using IDisposable second = WorkspaceOperationCoordinator.TryBegin(user, id, "user:first", out _);
            Assert.NotNull(second);
            Assert.Null(WorkspaceOperationCoordinator.TryBeginChange(user, id, "user:first", out _));
            Assert.Null(WorkspaceOperationCoordinator.TryBeginRootChange());
            first.Dispose();
            first.Dispose();
            Assert.Null(WorkspaceOperationCoordinator.TryBeginChange(user, id, "user:first", out _));
            second.Dispose();
            using (IDisposable roots = WorkspaceOperationCoordinator.TryBeginRootRead())
            {
                Assert.NotNull(roots);
                Assert.Null(WorkspaceOperationCoordinator.TryBeginRootChange());
            }
            using (IDisposable change = WorkspaceOperationCoordinator.TryBeginChange(user, id, "user:first", out _))
            {
                Assert.NotNull(change);
                Assert.Null(WorkspaceOperationCoordinator.TryBegin(user, id, "user:first", out _));
                Assert.Null(WorkspaceOperationCoordinator.TryBeginRootChange());
                ThreadStorageService.SetWorkspace(user, id, "user:second");
            }
            Assert.Null(WorkspaceOperationCoordinator.TryBegin(user, id, "user:first", out _));
            using IDisposable next = WorkspaceOperationCoordinator.TryBegin(user, id, "user:second", out _);
            Assert.NotNull(next);
        }
        finally { Program.NoPersist = previous; }
    }
}
