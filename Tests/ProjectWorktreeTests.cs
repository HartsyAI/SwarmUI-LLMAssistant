using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

[Collection("Schedule store isolation")]
public class ProjectWorktreeTests
{
    private static User User(string id)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new User.DatabaseEntry { ID = id };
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
        Workspace source = new("root:repo", "repo", root, false);
        User alice = User("alice-" + Guid.NewGuid().ToString("N"));
        User bob = User("bob-" + Guid.NewGuid().ToString("N"));
        Workspace resolved = null, second = null;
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
            (JObject secondRecord, string secondError) = await ProjectWorktrees.Create(alice, source, CancellationToken.None);
            Assert.Null(secondError);
            JObject secondThread = new() { [ProjectWorktrees.Field] = new JObject { [source.Id] = secondRecord } };
            second = ProjectWorktrees.Resolve(alice, secondThread, source);
            Assert.NotNull(second);
            Assert.NotEqual(resolved.Root, second.Root);
            Assert.Equal("committed", File.ReadAllText(Path.Combine(resolved.Root, "story.txt")));
            File.WriteAllText(Path.Combine(resolved.Root, "story.txt"), "agent edit");
            Assert.Equal("committed", File.ReadAllText(Path.Combine(second.Root, "story.txt")));
            Assert.Equal("uncommitted source", File.ReadAllText(Path.Combine(root, "story.txt")));
            Assert.Null(ProjectWorktrees.Resolve(bob, thread, source));
            Assert.Null(ProjectWorktrees.Resolve(alice, thread, source with { Root = Path.GetTempPath() }));
            ((JObject)thread[ProjectWorktrees.Field][source.Id])["gitFileHash"] = "tampered";
            Assert.Null(ProjectWorktrees.Resolve(alice, thread, source));
            Assert.Equal("agent edit", File.ReadAllText(Path.Combine(resolved.Root, "story.txt")));
        }
        finally
        {
            // This test owns both paths and its test branch. Never remove a user's worktree.
            if (resolved is not null && Directory.Exists(resolved.Root)) Git(root, "worktree", "remove", "--force", resolved.Root);
            if (second is not null && Directory.Exists(second.Root)) Git(root, "worktree", "remove", "--force", second.Root);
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
}
