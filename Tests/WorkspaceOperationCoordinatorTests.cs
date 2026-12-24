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
