using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Schedules;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using SwarmUI.Core;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ProjectWorktreeTests
{
    [Fact]
    public void ReferencesIncludeUnindexedChatsAndDisabledSchedulesAndFailClosedOnDamage()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = User(handler, "refs-" + Guid.NewGuid().ToString("N"));
        string id = Guid.NewGuid().ToString("N");
        JObject map = new() { ["root:repo"] = new JObject { ["id"] = id } };
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.IndexKey, new JArray(new JObject { ["id"] = "current" }).ToString());
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "current", new JObject { ["id"] = "current" }.ToString());
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "orphan", new JObject { ["id"] = "orphan", ["worktrees"] = map.DeepClone() }.ToString());
        user.SaveGenericData(ScheduleStore.DataName, "list", new JArray(new JObject { ["enabled"] = false, ["workspaceWorktrees"] = map.DeepClone() }).ToString());
        WorktreeLifecycle.References refs = WorktreeLifecycle.ReadReferences(user, "current");
        Assert.Null(refs.Error);
        Assert.Equal(2, refs.Counts[id]);
        Assert.Empty(refs.Current);
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "orphan", "{");
        Assert.NotNull(WorktreeLifecycle.ReadReferences(user, "current").Error);
        user.DeleteGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "orphan");
        user.SaveGenericData(ScheduleStore.DataName, "list", new JArray(new JObject { ["workspaceWorktrees"] = "damaged" }).ToString());
        Assert.NotNull(WorktreeLifecycle.ReadReferences(user, "current").Error);
        user.SaveGenericData(ScheduleStore.DataName, "list", "[]");
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "current", new JObject { ["id"] = "current", ["worktreePending"] = new JObject() }.ToString());
        Assert.NotNull(WorktreeLifecycle.ReadReferences(user, "current").Error);
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "current", new JObject { ["id"] = "current" }.ToString());
        JObject pending = new() { ["id"] = "orphan", [SessionFields.Parent] = "current", [SessionFields.Status] = SessionStatuses.Idle, ["worktreePending"] = new JObject() };
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "orphan", pending.ToString());
        Assert.Contains("archived", WorktreeLifecycle.ReadReferences(user, "current").Error);
        pending[SessionFields.Status] = SessionStatuses.Archived;
        user.SaveGenericData(ThreadStorageService.DataName, ThreadStorageService.ThreadPrefix + "orphan", pending.ToString());
        Assert.Null(WorktreeLifecycle.ReadReferences(user, "current").Error);
    }
    private static User User(SessionHandler handler, string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
        user.SessionHandlerSource = handler;
        user.MayCreateSessions = true;
        return user;
    }

    private static void Git(string cwd, params string[] args)
    {
        ProcessStartInfo start = new("git") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start);
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
    }

    [Fact]
    public async Task Worktrees_keep_files_separate_and_saved_bindings_are_owned_and_verified()
    {
        string root = Path.Combine(Path.GetTempPath(), "llma-wt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        Workspace source = new("root:repo", "repo", root, false);
        User alice = User(handler, "alice-" + Guid.NewGuid().ToString("N"));
        User bob = User(handler, "bob-" + Guid.NewGuid().ToString("N"));
        alice.CalculatedRole = new Role("worktree-test");
        alice.CalculatedRole.Data.PermissionFlags.Add("*");
        Workspace resolved = null, second = null;
        string unmanaged = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            Git(root, "init");
            Git(root, "config", "user.name", "Worktree Test");
            Git(root, "config", "user.email", "worktree@example.invalid");
            File.WriteAllText(Path.Combine(root, "story.txt"), "committed");
            Git(root, "add", "story.txt");
            Git(root, "commit", "-m", "base");
            File.WriteAllText(Path.Combine(root, "story.txt"), "uncommitted source");
            // Caller-specific permissions can be revoked while the asynchronous HEAD check runs.
            // Refusal here must occur before an owner namespace or checkout is created.
            (JObject denied, string deniedError) = await ProjectWorktrees.Create(alice, source, CancellationToken.None, authorize: () => false);
            Assert.Null(denied);
            Assert.Contains("revoked", deniedError);
            Assert.Null(alice.GetGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey));
            (JObject record, string error) = await ProjectWorktrees.Create(alice, source, CancellationToken.None);
            Assert.Null(error);
            JObject thread = new() { [ProjectWorktrees.Field] = new JObject { [source.Id] = record } };
            // Serialization exercises the representation restored after a server restart.
            thread = JObject.Parse(thread.ToString());
            resolved = ProjectWorktrees.Resolve(alice, thread, source);
            Assert.NotNull(resolved);
            User restartedAlice = User(handler, alice.UserID);
            Assert.Equal(resolved.Root, ProjectWorktrees.Resolve(restartedAlice, thread, source)?.Root);
            (JObject secondRecord, string secondError) = await ProjectWorktrees.Create(alice, source, CancellationToken.None);
            Assert.Null(secondError);
            JObject secondThread = new() { [ProjectWorktrees.Field] = new JObject { [source.Id] = secondRecord } };
            second = ProjectWorktrees.Resolve(alice, secondThread, source);
            Assert.NotNull(second);
            Assert.NotEqual(resolved.Root, second.Root);
            Git(root, "worktree", "add", "-b", "external-test", unmanaged, "HEAD");
            (JArray listed, string listError) = await ProjectWorktrees.ListManaged(alice, source, CancellationToken.None);
            Assert.Null(listError);
            Assert.Equal(2, listed.Count);
            Assert.Contains(listed.OfType<JObject>(), item => item.Value<string>("path") == resolved.Root && item.Value<string>("branch") == record.Value<string>("branch"));
            Assert.DoesNotContain(listed.OfType<JObject>(), item => item.Value<string>("path") == unmanaged);
            JObject firstEntry = listed.OfType<JObject>().First(item => item.Value<string>("id") == record.Value<string>("id"));
            Assert.Equal<(bool?, bool)>((false, false), await WorktreeLifecycle.Inspect(source, firstEntry, CancellationToken.None));
            Assert.True(await WorktreeLifecycle.SameRepository(source, firstEntry, CancellationToken.None));
            Directory.CreateDirectory(Path.Combine(resolved.Root, "empty-user-folder"));
            Assert.True((await WorktreeLifecycle.Inspect(source, firstEntry, CancellationToken.None)).Dirty);
            Directory.Delete(Path.Combine(resolved.Root, "empty-user-folder"));
            string originalOutput = Program.ServerSettings.Paths.OutputPath;
            try
            {
                Program.ServerSettings.Paths.OutputPath = resolved.Root;
                Assert.True(WorktreeLifecycle.OverlapsProtected(alice, resolved.Root));
            }
            finally { Program.ServerSettings.Paths.OutputPath = originalOutput; }
            string originalModels = Program.ServerSettings.Paths.ModelRoot, originalModelFolder = Program.ServerSettings.Paths.SDModelFolder;
            try
            {
                Program.ServerSettings.Paths.ModelRoot = Path.Combine(Path.GetDirectoryName(resolved.Root), "other-model-root");
                Program.ServerSettings.Paths.SDModelFolder = Path.Combine("..", Path.GetFileName(resolved.Root));
                Assert.True(WorktreeLifecycle.OverlapsProtected(alice, resolved.Root));
            }
            finally { Program.ServerSettings.Paths.ModelRoot = originalModels; Program.ServerSettings.Paths.SDModelFolder = originalModelFolder; }
            File.WriteAllText(Path.Combine(resolved.Root, "untracked.txt"), "do not remove");
            Assert.True((await WorktreeLifecycle.Inspect(source, firstEntry, CancellationToken.None)).Dirty);
            File.Delete(Path.Combine(resolved.Root, "untracked.txt"));
            File.AppendAllText(Path.Combine(root, ".git", "info", "exclude"), "\nignored-worktree-test.txt\n");
            File.WriteAllText(Path.Combine(resolved.Root, "ignored-worktree-test.txt"), "do not remove");
            Assert.True((await WorktreeLifecycle.Inspect(source, firstEntry, CancellationToken.None)).Dirty);
            File.Delete(Path.Combine(resolved.Root, "ignored-worktree-test.txt"));
            Git(root, "worktree", "lock", resolved.Root);
            (JArray lockedTrees, _) = await ProjectWorktrees.ListManaged(alice, source, CancellationToken.None);
            Assert.True(lockedTrees.OfType<JObject>().First(item => item.Value<string>("id") == record.Value<string>("id")).Value<bool>("locked"));
            Git(root, "worktree", "unlock", resolved.Root);
            (JArray foreign, string foreignError) = await ProjectWorktrees.ListManaged(bob, source, CancellationToken.None);
            Assert.Null(foreignError);
            Assert.Empty(foreign);
            Assert.Equal("committed", File.ReadAllText(Path.Combine(resolved.Root, "story.txt")));
            File.WriteAllText(Path.Combine(resolved.Root, "story.txt"), "agent edit");
            Assert.Equal("committed", File.ReadAllText(Path.Combine(second.Root, "story.txt")));
            Assert.Equal("uncommitted source", File.ReadAllText(Path.Combine(root, "story.txt")));
            Assert.Null(ProjectWorktrees.Resolve(bob, thread, source));
            Assert.Null(ProjectWorktrees.Resolve(alice, thread, source with { Root = Path.GetTempPath() }));
            string firstNamespace = ProjectWorktrees.AccountNamespace(alice, false).Namespace;
            // Core deletes the account's generic data when it removes a user.
            Assert.True(alice.DeleteGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey));
            alice.MayCreateSessions = false;
            restartedAlice.MayCreateSessions = false;
            User recreatedAlice = User(handler, alice.UserID);
            (JArray recreatedList, string recreatedError) = await ProjectWorktrees.ListManaged(recreatedAlice, source, CancellationToken.None);
            Assert.Null(recreatedError);
            Assert.Empty(recreatedList);
            string newNamespace = ProjectWorktrees.AccountNamespace(recreatedAlice, true).Namespace;
            Assert.NotNull(newNamespace);
            Assert.NotEqual(firstNamespace, newNamespace);
            Assert.Empty((await ProjectWorktrees.ListManaged(recreatedAlice, source, CancellationToken.None)).Worktrees);
            Assert.Null(ProjectWorktrees.Resolve(recreatedAlice, thread, source));
            ((JObject)thread[ProjectWorktrees.Field][source.Id])["gitFileHash"] = "tampered";
            Assert.Null(ProjectWorktrees.Resolve(alice, thread, source));
            Assert.Equal("agent edit", File.ReadAllText(Path.Combine(resolved.Root, "story.txt")));
        }
        finally
        {
            // This test owns both paths and its test branch. Never remove a user's worktree.
            if (resolved is not null && Directory.Exists(resolved.Root)) Git(root, "worktree", "remove", "--force", resolved.Root);
            if (second is not null && Directory.Exists(second.Root)) Git(root, "worktree", "remove", "--force", second.Root);
            if (Directory.Exists(unmanaged)) Git(root, "worktree", "remove", "--force", unmanaged);
            if (Directory.Exists(root))
            {
                // Git marks object files read-only on Windows. Only clear attributes under this test's freshly created temp repository.
                EnumerationOptions options = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.EnumerateFiles(root, "*", options))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task MissingWorktreeCanBeReleasedOnlyAfterReviewingTheExactTarget()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = User(handler, "repair-" + Guid.NewGuid().ToString("N"));
        user.CalculatedRole = new Role("worktree-repair-test");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        handler.GenericSharedUser = User(handler, "shared-" + Guid.NewGuid().ToString("N"));
        Session session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
        session.User = user;
        SessionHandler oldSessions = Program.Sessions;
        string oldOutput = Program.ServerSettings.Paths.OutputPath;
        bool oldAppend = Program.ServerSettings.Paths.AppendUserNameToOutputPath, oldNoPersist = Program.NoPersist;
        string temp = Path.Combine(Path.GetTempPath(), "llma-repair-test-" + Guid.NewGuid().ToString("N"));
        string tree = null, repo = null;
        try
        {
            Program.Sessions = handler;
            Program.NoPersist = false;
            Program.ServerSettings.Paths.OutputPath = temp;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = true;
            Assert.Equal("user:repo", WorkspaceService.Create(user, "repo", out _));
            Workspace source = WorkspaceService.Resolve(user, "user:repo");
            repo = source.Root;
            Git(repo, "init");
            Git(repo, "config", "user.name", "Worktree Test");
            Git(repo, "config", "user.email", "worktree@example.invalid");
            File.WriteAllText(Path.Combine(repo, "source.txt"), "source");
            Git(repo, "add", "source.txt");
            Git(repo, "commit", "-m", "base");
            (JObject project, string projectError) = ProjectStore.Change(user, new JObject { ["action"] = "create", ["name"] = "Repair", ["members"] = new JArray(new JObject { ["alias"] = "app", ["workspaceId"] = source.Id }) });
            Assert.Null(projectError);
            JObject binding = new() { ["mode"] = "code", ["workspace"] = source.Id, ["projectId"] = project["id"], ["projectRevision"] = project["revision"] };
            string scope = WorkspaceScope.Compute(user, binding);
            JObject thread = ThreadStorageService.CreateThread(user, "default", "Repair", "code", source.Id, project.Value<string>("id"), project.Value<long>("revision"), scope);
            string threadId = thread.Value<string>("id");
            JObject created = await ProjectWorktreeEndpoints.LLMAssistantCreateProjectWorktree(session, threadId, source.Id, source.Id, scope);
            Assert.True(created.Value<bool>("success"), created.Value<string>("error"));
            JObject attached = (JObject)created["thread"];
            tree = WorkspaceService.ResolveForThread(user, attached).Root;
            string attachedScope = attached.Value<string>("scopeToken");
            File.Move(Path.Combine(tree, ".git"), Path.Combine(tree, ".git.saved"));
            user.CalculatedRole.Data.PermissionFlags.Remove("*");
            user.CalculatedRole.Data.PermissionFlags.Add(LLMAssistantAPI.PermCodeMode.ID);
            Assert.False(user.HasPermission(LLMAssistantAPI.PermToolShellExec));
            JObject preview = await ProjectWorktreeLifecycleEndpoints.LLMAssistantPreviewWorktreeDetach(session, threadId, source.Id, source.Id, attachedScope);
            Assert.True(preview.Value<bool>("success"), preview.Value<string>("error"));
            Assert.Contains(((JArray)preview["folders"]).OfType<JObject>(), folder => folder.Value<string>("workspaceId") == source.Id);
            JObject rejected = await ProjectWorktreeLifecycleEndpoints.LLMAssistantDetachProjectWorktree(session, threadId, source.Id, source.Id, attachedScope, "wrong");
            Assert.False(rejected.Value<bool>("success"));
            Assert.NotNull(ThreadStorageService.GetThread(user, threadId)[ProjectWorktrees.Field]);
            JObject released = await ProjectWorktreeLifecycleEndpoints.LLMAssistantDetachProjectWorktree(session, threadId, source.Id, source.Id, attachedScope, preview.Value<string>("scopeCandidate"));
            Assert.True(released.Value<bool>("success"), released.Value<string>("error"));
            Assert.Null(released["thread"]?[ProjectWorktrees.Field]);
            Assert.True(File.Exists(Path.Combine(tree, "source.txt")));
            user.CalculatedRole.Data.PermissionFlags.Add("*");
            File.Move(Path.Combine(tree, ".git.saved"), Path.Combine(tree, ".git"));
            (JArray trees, string listError) = await ProjectWorktrees.ListManaged(user, source, CancellationToken.None);
            Assert.Null(listError);
            JObject entry = Assert.Single(trees.OfType<JObject>());
            string sourceScope = released["thread"].Value<string>("scopeToken");
            JObject reattached = await ProjectWorktreeLifecycleEndpoints.LLMAssistantAttachProjectWorktree(session, threadId, source.Id,
                entry.Value<string>("id"), source.Id, sourceScope, entry.Value<string>("head"), entry.Value<string>("branch") ?? "");
            Assert.True(reattached.Value<bool>("success"), reattached.Value<string>("error"));
            string projectScope = reattached["thread"].Value<string>("scopeToken");
            (_, string deleteError) = ProjectStore.Change(user, new JObject { ["action"] = "delete", ["projectId"] = project["id"], ["expectedRevision"] = project["revision"] });
            Assert.Null(deleteError);
            JObject standalonePreview = await WorkspaceEndpoints.LLMAssistantPreviewWorkspaceBinding(session, threadId, source.Id,
                source.Id, projectScope, detachProject: true);
            Assert.True(standalonePreview.Value<bool>("success"), standalonePreview.Value<string>("error"));
            JObject detached = await ProjectEndpoints.LLMAssistantDetachThreadProject(session, threadId, project.Value<string>("id"), source.Id,
                source.Id, projectScope, standalonePreview.Value<string>("scopeCandidate"));
            Assert.True(detached.Value<bool>("success"), detached.Value<string>("error"));
            Assert.Null(detached["thread"]?[ProjectWorktrees.Field]);
            Assert.True(File.Exists(Path.Combine(tree, "source.txt")));
        }
        finally
        {
            if (tree is not null && File.Exists(Path.Combine(tree, ".git.saved"))) File.Move(Path.Combine(tree, ".git.saved"), Path.Combine(tree, ".git"));
            if (tree is not null && Directory.Exists(tree)) Git(repo, "worktree", "remove", "--force", tree);
            if (Directory.Exists(temp))
            {
                EnumerationOptions options = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.EnumerateFiles(temp, "*", options)) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Directory.Delete(temp, true);
            }
            Program.Sessions = oldSessions;
            Program.ServerSettings.Paths.OutputPath = oldOutput;
            Program.ServerSettings.Paths.AppendUserNameToOutputPath = oldAppend;
            Program.NoPersist = oldNoPersist;
        }
    }

    [Fact]
    public async Task AccountNamespaceIsPersistedAtomicallyAndInvalidDataFailsClosed()
    {
        using LiteDatabase db = new(new MemoryStream());
        SessionHandler handler = (SessionHandler)RuntimeHelpers.GetUninitializedObject(typeof(SessionHandler));
        handler.DBLock = new();
        handler.GenericData = db.GetCollection<SessionHandler.GenericDataStore>("generic");
        User user = User(handler, "namespace-" + Guid.NewGuid().ToString("N"));
        (string Namespace, string Error)[] values = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(_ => Task.Run(() => ProjectWorktrees.AccountNamespace(user, true))));
        Assert.All(values, value => Assert.Null(value.Error));
        Assert.Single(values.Select(value => value.Namespace).Distinct());
        Assert.Equal(values[0].Namespace, ProjectWorktrees.AccountNamespace(User(handler, user.UserID), false).Namespace);
        user.SaveGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey, "invalid");
        Assert.NotNull(ProjectWorktrees.AccountNamespace(user, true).Error);
        Assert.Equal("invalid", user.GetGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey));
        user.SaveGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey, "");
        Assert.Contains(ProjectWorktrees.NamespaceKey, user.ListAllGenericData(ThreadStorageService.DataName));
        Assert.NotNull(ProjectWorktrees.AccountNamespace(user, true).Error);
        User deleted = User(handler, "deleted-" + Guid.NewGuid().ToString("N"));
        deleted.MayCreateSessions = false;
        Assert.NotNull(ProjectWorktrees.AccountNamespace(deleted, true).Error);
        Assert.Null(deleted.GetGenericData(ThreadStorageService.DataName, ProjectWorktrees.NamespaceKey));
    }
}
