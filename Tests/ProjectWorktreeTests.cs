using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ProjectWorktreeTests
{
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
