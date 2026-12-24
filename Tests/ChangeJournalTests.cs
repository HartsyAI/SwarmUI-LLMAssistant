using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The line diff, and the journal of what the file tools changed: baselines, the net change, and putting files back.</summary>
public sealed class ChangeJournalTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "llma-journal-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _journalFolder;
    private readonly Workspace _workspace;
    private readonly ChangeRecorder _recorder;

    public ChangeJournalTests()
    {
        string root = Path.Combine(_base, "ws");
        Directory.CreateDirectory(root);
        _journalFolder = Path.Combine(_base, "journal");
        _workspace = new Workspace("user:test", "test", root, true);
        _recorder = new ChangeRecorder(_journalFolder, _workspace);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the temp folder cleanup.
        }
    }

    private string Full(string relative) => Path.Combine(_workspace.Root, relative.Replace('/', Path.DirectorySeparatorChar));

    private void Put(string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relative))!);
        File.WriteAllText(Full(relative), text, new UTF8Encoding(false));
    }

    private static JObject Args(params (string Name, object Value)[] pairs)
    {
        JObject args = [];
        foreach ((string name, object value) in pairs)
        {
            args[name] = JToken.FromObject(value);
        }
        return args;
    }

    private Task<JObject> Write(string path, string content, bool overwrite = false)
        => CodeWriteTool.Run(_workspace, Args(("path", path), ("content", content), ("overwrite", overwrite)), CancellationToken.None, _recorder);

    private Task<JObject> Edit(string path, string oldText, string newText)
        => CodeEditTool.Run(_workspace, Args(("path", path), ("oldText", oldText), ("newText", newText)), CancellationToken.None, _recorder);

    private List<ChangeJournalService.FileChange> Changes(bool withDiff = false) => ChangeJournalService.List(_journalFolder, _workspace, withDiff);

    [Fact]
    public void FileMutationLocksUseTheSameStripeForCaseVariantsOnEveryHost()
    {
        // macOS often uses a case-insensitive filesystem even though its OS is not Windows.
        // A collision between distinct paths on a case-sensitive disk is safe and only serializes writes.
        for (int i = 0; i < 32; i++)
        {
            Assert.Same(FileMutationLocks.ForPath(Full($"case-{i}.txt")), FileMutationLocks.ForPath(Full($"CASE-{i}.TXT")));
        }
    }

    [Fact]
    public async Task ConcurrentChatsEditTheSameFileWithoutLosingEitherChange()
    {
        for (int i = 0; i < 30; i++)
        {
            string name = $"edit-{i}.txt";
            Put(name, "first second");
            ChangeRecorder other = new(Path.Combine(_base, "other-" + i), _workspace);
            Task<JObject> a = Task.Run(() => CodeEditTool.Run(_workspace, Args(("path", name), ("oldText", "first"), ("newText", "FIRST")), CancellationToken.None, _recorder));
            Task<JObject> b = Task.Run(() => CodeEditTool.Run(_workspace, Args(("path", name), ("oldText", "second"), ("newText", "SECOND")), CancellationToken.None, other));
            JObject[] result = await Task.WhenAll(a, b);
            Assert.All(result, item => Assert.True(item.Value<bool>("success"), item.ToString()));
            Assert.Equal("FIRST SECOND", File.ReadAllText(Full(name)));
        }
    }

    [Fact]
    public async Task ConcurrentChatsCannotBothCreateTheSameFileWithoutOverwrite()
    {
        for (int i = 0; i < 30; i++)
        {
            string name = $"create-{i}.txt";
            ChangeRecorder other = new(Path.Combine(_base, "other-create-" + i), _workspace);
            Task<JObject> a = Task.Run(() => CodeWriteTool.Run(_workspace, Args(("path", name), ("content", "a")), CancellationToken.None, _recorder));
            Task<JObject> b = Task.Run(() => CodeWriteTool.Run(_workspace, Args(("path", name), ("content", "b")), CancellationToken.None, other));
            JObject[] result = await Task.WhenAll(a, b);
            Assert.Single(result.Where(item => item.Value<bool>("success")));
        }
    }

    [Fact]
    public void CanonicalPathAliasesShareTheSameMutationLock()
    {
        Assert.Same(FileMutationLocks.ForPath(Full("x.txt")), FileMutationLocks.ForPath(Path.Combine(_workspace.Root, ".", "x.txt")));
    }

    [Fact]
    public async Task CancelledWaitingEditDoesNotWrite()
    {
        Put("waiting.txt", "original");
        using ManualResetEventSlim held = new(false);
        using ManualResetEventSlim release = new(false);
        using ManualResetEventSlim started = new(false);
        Task holder = Task.Run(() =>
        {
            using (FileMutationLocks.Acquire(Full("waiting.txt"), CancellationToken.None))
            {
                held.Set();
                release.Wait();
            }
        });
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        using CancellationTokenSource cancel = new();
        Task<JObject> edit = Task.Run(() => { started.Set(); return CodeEditTool.Run(_workspace, Args(("path", "waiting.txt"), ("oldText", "original"), ("newText", "changed")), cancel.Token, _recorder); });
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        cancel.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await edit);
        }
        finally
        {
            release.Set();
            await holder;
        }
        Assert.Equal("original", File.ReadAllText(Full("waiting.txt")));
    }

    [Fact]
    public async Task ConcurrentRevertCannotEraseAnotherChatsSuccessfulEdit()
    {
        for (int i = 0; i < 30; i++)
        {
            string name = $"revert-race-{i}.txt";
            Put(name, "original");
            Assert.True((await Write(name, "assistant", true)).Value<bool>("success"));
            Workspace alias = new("user:other", "other", _workspace.Root, true);
            ChangeRecorder other = new(Path.Combine(_base, "other-revert-" + i), alias);
            Task<JObject> edit = Task.Run(() => CodeEditTool.Run(alias, Args(("path", name), ("oldText", "assistant"), ("newText", "other chat")), CancellationToken.None, other));
            Task<ChangeJournalService.RevertResult> revert = Task.Run(() => ChangeJournalService.Revert(_journalFolder, _workspace, name, false));
            await Task.WhenAll(edit, revert);
            if ((await edit).Value<bool>("success"))
            {
                Assert.Equal("other chat", File.ReadAllText(Full(name)));
                Assert.Contains(name, (await revert).Conflicts);
            }
            else
            {
                Assert.Equal("original", File.ReadAllText(Full(name)));
                Assert.Contains(name, (await revert).Reverted);
            }
        }
    }

    [Fact]
    public async Task CancelledRevertLockWaitReleasesAllAcquiredStripes()
    {
        string[] paths = Enumerable.Range(0, 5000).Select(i => Full($"stripe-{i}.txt")).ToArray();
        StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        int Stripe(string path) => (int)((uint)comparer.GetHashCode(PathSandbox.RealPath(Path.GetFullPath(path))) % 128);
        string early = paths.First(p => Stripe(p) == 0);
        string busy = paths.First(p => Stripe(p) == 127);
        using CancellationTokenSource cancel = new();
        IDisposable held = FileMutationLocks.Acquire(busy, CancellationToken.None);
        Task waiter = Task.Run(() => { using IDisposable all = FileMutationLocks.AcquireAll(cancel.Token); });
        try
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                SemaphoreSlim stripe = FileMutationLocks.ForPath(early);
                if (!stripe.Wait(0)) return true;
                stripe.Release();
                return false;
            }, TimeSpan.FromSeconds(5)), "Waiter did not acquire the first stripe.");
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiter);
        }
        finally { cancel.Cancel(); held.Dispose(); }
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        using IDisposable acquired = FileMutationLocks.AcquireAll(timeout.Token);
    }

    // ---- the diff -----------------------------------------------------------------------------------------

    [Fact]
    public void EqualTextsHaveNoDiff()
    {
        TextDiff.Result result = TextDiff.Compare("a\nb\n", "a\nb\n");

        Assert.Equal("", result.Text);
        Assert.Equal(0, result.Added + result.Removed);
    }

    [Fact]
    public void AnEndingDifferenceAloneIsNotAChange()
    {
        Assert.Equal("", TextDiff.Compare("a\r\nb\r\n", "a\nb\n").Text);
    }

    [Fact]
    public void ADiffShowsEachChangeInItsOwnHunkWithContext()
    {
        string before = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"line {i}")) + "\n";
        string after = before.Replace("line 3\n", "line three\n").Replace("line 27\n", "line twenty-seven\n");

        TextDiff.Result result = TextDiff.Compare(before, after);

        Assert.Equal(2, result.Added);
        Assert.Equal(2, result.Removed);
        string[] hunks = result.Text.Split('\n').Where(l => l.StartsWith("@@")).ToArray();
        Assert.Equal(2, hunks.Length);
        Assert.Contains("-line 3", result.Text);
        Assert.Contains("+line three", result.Text);
        // Three lines of context around a change, and nothing from the long unchanged stretch between them.
        Assert.Contains(" line 6", result.Text);
        Assert.DoesNotContain(" line 15", result.Text);
    }

    [Fact]
    public void AddedAndRemovedLinesAreCountedAndMarked()
    {
        TextDiff.Result result = TextDiff.Compare("one\ntwo\nthree\n", "one\nthree\nfour\n");

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Removed);
        Assert.Contains("-two", result.Text);
        Assert.Contains("+four", result.Text);
        Assert.StartsWith("@@ -1,3 +1,3 @@", result.Text);
    }

    [Fact]
    public void ANewFileIsAllAdditions()
    {
        TextDiff.Result result = TextDiff.Compare("", "a\nb\n");

        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.StartsWith("@@ -0,0 +1,2 @@", result.Text);
    }

    [Fact]
    public void AHugeChangeIsCutButStillCounted()
    {
        string after = string.Join("\n", Enumerable.Range(0, TextDiff.MaxDiffLines + 500).Select(i => $"row {i}"));

        TextDiff.Result result = TextDiff.Compare("", after);

        Assert.True(result.Truncated);
        Assert.Equal(TextDiff.MaxDiffLines + 500, result.Added);
        Assert.True(result.Text.Split('\n').Length <= TextDiff.MaxDiffLines);
    }

    // ---- a journal someone else wrote ---------------------------------------------------------------------

    [Theory]
    [InlineData("a.txt", "{outside}")]
    [InlineData("a.txt", "../outside.txt")]
    [InlineData("a.txt", "journal.json")]
    [InlineData("{outside}", null)]
    [InlineData("../outside.txt", null)]
    [InlineData(".git/hooks/pre-commit", null)]
    public void AForgedEntryIsNeitherShownNorActedOn(string path, string baseline)
    {
        string outside = Path.Combine(_base, "outside.txt");
        File.WriteAllText(outside, "SECRET");
        File.WriteAllText(Full("a.txt"), "mine");
        Newtonsoft.Json.Linq.JObject entry = new()
        {
            ["path"] = path.Replace("{outside}", outside),
            ["existed"] = true,
            ["baseline"] = baseline?.Replace("{outside}", outside),
            ["lastHash"] = null
        };
        Directory.CreateDirectory(_journalFolder);
        File.WriteAllText(Path.Combine(_journalFolder, "journal.json"),
            new Newtonsoft.Json.Linq.JObject { ["workspace"] = _workspace.Id, ["total"] = 0, ["files"] = new Newtonsoft.Json.Linq.JObject { ["x"] = entry } }.ToString());
        Assert.DoesNotContain("SECRET", string.Join("\n", Changes(withDiff: true).Select(c => c.Diff)));
        Assert.Empty(ChangeJournalService.Revert(_journalFolder, _workspace, onlyPath: null, force: true).Reverted);
        Assert.Equal("SECRET", File.ReadAllText(outside));
        Assert.Equal("mine", File.ReadAllText(Full("a.txt")));
        Assert.False(File.Exists(Full(".git/hooks/pre-commit")));
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("{\"path\":7}")]
    public void AJournalOfAnotherShapeIsLeftUntouched(string entry)
    {
        Directory.CreateDirectory(_journalFolder);
        string path = Path.Combine(_journalFolder, "journal.json");
        string raw = $"{{\"workspace\":\"{_workspace.Id}\",\"total\":0,\"files\":{{\"x\":{entry}}}}}";
        File.WriteAllText(path, raw);
        Assert.Empty(Changes(withDiff: true));
        Assert.Empty(ChangeJournalService.Revert(_journalFolder, _workspace, onlyPath: null, force: true).Reverted);
        Assert.Equal(raw, File.ReadAllText(path));
    }

    // ---- the journal --------------------------------------------------------------------------------------

    [Fact]
    public async Task ANewFileIsListedAsCreatedAndRevertingDeletesIt()
    {
        Assert.True((await Write("src/new.txt", "hello\n")).Value<bool>("success"));

        ChangeJournalService.FileChange change = Assert.Single(Changes(withDiff: true));
        Assert.Equal("src/new.txt", change.Path);
        Assert.Equal("created", change.Status);
        Assert.Equal(1, change.Added);
        Assert.True(change.Revertable);
        Assert.Contains("+hello", change.Diff);

        ChangeJournalService.RevertResult result = ChangeJournalService.Revert(_journalFolder, _workspace, "src/new.txt", force: false);

        Assert.Equal(["src/new.txt"], result.Reverted);
        Assert.False(File.Exists(Full("src/new.txt")));
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task SeveralEditsToOneFileAreOneChangeAgainstTheOriginal()
    {
        Put("a.txt", "alpha\nbeta\ngamma\n");

        await Edit("a.txt", "beta", "BETA");
        await Edit("a.txt", "gamma", "GAMMA");

        ChangeJournalService.FileChange change = Assert.Single(Changes(withDiff: true));
        Assert.Equal("modified", change.Status);
        Assert.Equal(2, change.Added);
        Assert.Equal(2, change.Removed);
        Assert.Contains("-beta", change.Diff);
        Assert.Contains("+GAMMA", change.Diff);

        ChangeJournalService.Revert(_journalFolder, _workspace, "a.txt", force: false);

        Assert.Equal("alpha\nbeta\ngamma\n", File.ReadAllText(Full("a.txt")));
    }

    [Fact]
    public async Task AFileEditedBackToItsOriginalIsNoChange()
    {
        Put("a.txt", "one\ntwo\n");

        await Edit("a.txt", "two", "2");
        await Edit("a.txt", "2", "two");

        Assert.Empty(Changes());
    }

    [Fact]
    public async Task ARevertKeepsTheOriginalBytesIncludingAByteOrderMark()
    {
        byte[] original = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("keep\r\nme\r\n")];
        Directory.CreateDirectory(_workspace.Root);
        File.WriteAllBytes(Full("bom.txt"), original);

        await Write("bom.txt", "replaced\n", overwrite: true);
        ChangeJournalService.Revert(_journalFolder, _workspace, "bom.txt", force: false);

        Assert.Equal(original, File.ReadAllBytes(Full("bom.txt")));
    }

    [Fact]
    public async Task AFileChangedSinceTheAssistantWroteItIsLeftAloneUnlessForced()
    {
        Put("a.txt", "start\n");
        await Edit("a.txt", "start", "assistant");
        // Someone else edits it afterwards.
        File.WriteAllText(Full("a.txt"), "assistant\nplus the user's own line\n");

        ChangeJournalService.FileChange change = Assert.Single(Changes());
        Assert.True(change.Conflict);

        ChangeJournalService.RevertResult held = ChangeJournalService.Revert(_journalFolder, _workspace, "a.txt", force: false);
        Assert.Equal(["a.txt"], held.Conflicts);
        Assert.Empty(held.Reverted);
        Assert.Contains("user's own line", File.ReadAllText(Full("a.txt")));

        ChangeJournalService.RevertResult forced = ChangeJournalService.Revert(_journalFolder, _workspace, "a.txt", force: true);
        Assert.Equal(["a.txt"], forced.Reverted);
        Assert.Equal("start\n", File.ReadAllText(Full("a.txt")));
    }

    [Fact]
    public async Task RevertingAllPutsEveryFileBackAndLeavesConflictsForTheUser()
    {
        Put("a.txt", "a1\n");
        Put("b.txt", "b1\n");
        await Edit("a.txt", "a1", "a2");
        await Edit("b.txt", "b1", "b2");
        await Write("c.txt", "new\n");
        File.WriteAllText(Full("b.txt"), "b2 and more\n");

        ChangeJournalService.RevertResult result = ChangeJournalService.Revert(_journalFolder, _workspace, onlyPath: null, force: false);

        Assert.Equal(["a.txt", "c.txt"], result.Reverted.Order().ToArray());
        Assert.Equal(["b.txt"], result.Conflicts);
        Assert.Equal("a1\n", File.ReadAllText(Full("a.txt")));
        Assert.False(File.Exists(Full("c.txt")));
        Assert.Single(Changes());
    }

    [Fact]
    public async Task OnlyTheFirstVersionOfAFileIsKept()
    {
        Put("a.txt", "original\n");

        await Write("a.txt", "second\n", overwrite: true);
        await Write("a.txt", "third\n", overwrite: true);
        ChangeJournalService.Revert(_journalFolder, _workspace, "a.txt", force: false);

        Assert.Equal("original\n", File.ReadAllText(Full("a.txt")));
    }

    [Fact]
    public async Task AFileTooLargeToKeepIsListedButCannotBeReverted()
    {
        File.WriteAllText(Full("big.txt"), new string('x', (int)ChangeJournalService.MaxBaselineBytes + 10));

        await Write("big.txt", "small now\n", overwrite: true);

        ChangeJournalService.FileChange change = Assert.Single(Changes());
        Assert.False(change.Revertable);
        ChangeJournalService.RevertResult result = ChangeJournalService.Revert(_journalFolder, _workspace, "big.txt", force: false);
        Assert.Single(result.Failed);
        Assert.Equal("small now\n", File.ReadAllText(Full("big.txt")));
    }

    [Fact]
    public async Task ADiffIsNotDrawnForALargeFile()
    {
        await Write("huge.txt", new string('y', (int)ChangeJournalService.MaxDiffBytes + 100));

        ChangeJournalService.FileChange change = Assert.Single(Changes(withDiff: true));

        Assert.True(change.Large);
        Assert.Null(change.Diff);
        Assert.True(change.Revertable);
    }

    [Fact]
    public async Task AJournalForAnotherWorkspaceIsPreserved()
    {
        await Write("a.txt", "x\n");
        Workspace other = new("user:other", "other", Path.Combine(_base, "other"), true);
        Directory.CreateDirectory(other.Root);

        Assert.Empty(ChangeJournalService.List(_journalFolder, other));
        Assert.True(File.Exists(Path.Combine(_journalFolder, "journal.json")));
        Assert.Single(Changes());
    }

    [Fact]
    public async Task TwoWorkspacesKeepIndependentBaselinesForTheSameRelativePath()
    {
        Workspace first = _workspace;
        Workspace second = new("user:second", "second", Path.Combine(_base, "second"), true);
        Directory.CreateDirectory(second.Root);
        string firstFile = Path.Combine(first.Root, "same.txt"), secondFile = Path.Combine(second.Root, "same.txt");
        File.WriteAllText(firstFile, "first before\n");
        File.WriteAllText(secondFile, "second before\n");
        string firstJournal = ChangeJournalService.WorkspaceFolder(_journalFolder, first);
        string secondJournal = ChangeJournalService.WorkspaceFolder(_journalFolder, second);
        Assert.NotEqual(firstJournal, secondJournal);
        Assert.True((await CodeWriteTool.Run(first, Args(("path", "same.txt"), ("content", "first after\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(firstJournal, first))).Value<bool>("success"));
        Assert.True((await CodeWriteTool.Run(second, Args(("path", "same.txt"), ("content", "second after\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(secondJournal, second))).Value<bool>("success"));
        Assert.Single(ChangeJournalService.List(firstJournal, first));
        Assert.Single(ChangeJournalService.List(secondJournal, second));
        Assert.Equal(["same.txt"], ChangeJournalService.Revert(firstJournal, first, null, false).Reverted);
        Assert.Equal("first before\n", File.ReadAllText(firstFile));
        Assert.Equal("second after\n", File.ReadAllText(secondFile));
        Assert.Single(ChangeJournalService.List(secondJournal, second));
        Assert.Equal(["same.txt"], ChangeJournalService.Revert(secondJournal, second, null, false).Reverted);
        Assert.Equal("second before\n", File.ReadAllText(secondFile));
    }

    [Fact]
    public async Task LegacyJournalIsPreservedButCannotRestoreIntoAnUnverifiedWorkspace()
    {
        Put("a.txt", "before\n");
        Assert.True((await Write("a.txt", "after\n", overwrite: true)).Value<bool>("success"));
        // Simulate an older release which did not store a root identity.
        string legacy = Path.Combine(_journalFolder, "journal.json");
        JObject old = JObject.Parse(File.ReadAllText(legacy));
        old.Remove("workspaceRoot");
        File.WriteAllText(legacy, old.ToString());
        string original = File.ReadAllText(legacy);
        Workspace second = new("user:second", "second", Path.Combine(_base, "second"), true);
        Directory.CreateDirectory(second.Root);
        Assert.Equal(_journalFolder, ChangeJournalService.WorkspaceFolder(_journalFolder, _workspace));
        string other = ChangeJournalService.WorkspaceFolder(_journalFolder, second);
        Assert.NotEqual(_journalFolder, other);
        Assert.True((await CodeWriteTool.Run(second, Args(("path", "x.txt"), ("content", "x")), CancellationToken.None, new ChangeRecorder(other, second))).Value<bool>("success"));
        Assert.Equal(original, File.ReadAllText(legacy));
        Assert.NotNull(ChangeJournalService.Availability(_journalFolder, _workspace));
        Assert.Empty(Changes());
        ChangeJournalService.RevertResult result = ChangeJournalService.Revert(_journalFolder, _workspace, null, true);
        Assert.Empty(result.Reverted);
        Assert.Single(result.Failed);
        Assert.Equal("after\n", File.ReadAllText(Full("a.txt")));
        Assert.Equal(original, File.ReadAllText(legacy));
        Assert.Single(ChangeJournalService.List(other, second));
    }

    [Fact]
    public async Task ExplicitLegacyRecoveryPreservesOriginalBytesAndDoesNotRestoreFiles()
    {
        Put("a.txt", "before\n");
        Assert.True((await Write("a.txt", "after\n", overwrite: true)).Value<bool>("success"));
        string path = Path.Combine(_journalFolder, "journal.json");
        JObject old = JObject.Parse(File.ReadAllText(path));
        old.Remove("workspaceRoot");
        File.WriteAllText(path, old.ToString());
        byte[] original = File.ReadAllBytes(path);
        string[] baselineNames = Directory.GetFiles(_journalFolder, "*.bin");
        JObject candidate = ChangeJournalService.InspectLegacy(_journalFolder, _workspace, "scope-a");
        Assert.Equal(_workspace.Root, candidate.Value<string>("workspacePath"));
        Assert.Equal("a.txt", candidate["paths"][0].ToString());
        string token = candidate.Value<string>("candidate");
        Assert.NotNull(ChangeJournalService.RecoverLegacy(_journalFolder, _workspace, "scope-b", token));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Null(ChangeJournalService.RecoverLegacy(_journalFolder, _workspace, "scope-a", token));
        Assert.Equal("after\n", File.ReadAllText(Full("a.txt")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"))));
        Assert.All(baselineNames, name => Assert.True(File.Exists(name)));
        Assert.Null(ChangeJournalService.Availability(_journalFolder, _workspace));
        Assert.Single(Changes());
        Assert.Single(ChangeJournalService.Revert(_journalFolder, _workspace, null, false).Reverted);
        Assert.Equal("before\n", File.ReadAllText(Full("a.txt")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"))));
    }

    [Fact]
    public async Task RecoveryRejectsChangedJournalOrDifferentRootBeforeWriting()
    {
        Put("a.txt", "before");
        Assert.True((await Write("a.txt", "after", overwrite: true)).Value<bool>("success"));
        string path = Path.Combine(_journalFolder, "journal.json");
        JObject old = JObject.Parse(File.ReadAllText(path));
        old.Remove("workspaceRoot");
        File.WriteAllText(path, old.ToString());
        string token = ChangeJournalService.InspectLegacy(_journalFolder, _workspace, "scope").Value<string>("candidate");
        Workspace other = new(_workspace.Id, "other", Path.Combine(_base, "other"), true);
        Directory.CreateDirectory(other.Root);
        Assert.NotNull(ChangeJournalService.RecoverLegacy(_journalFolder, other, "scope", token));
        File.AppendAllText(path, " ");
        string changed = File.ReadAllText(path);
        Assert.NotNull(ChangeJournalService.RecoverLegacy(_journalFolder, _workspace, "scope", token));
        Assert.Equal(changed, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"));
        Assert.Equal("after", File.ReadAllText(Full("a.txt")));
    }

    [Fact]
    public async Task ReusingAWorkspaceIdForAnotherRootDoesNotApplyItsBaseline()
    {
        string folder = ChangeJournalService.WorkspaceFolder(_journalFolder, _workspace);
        Put("a.txt", "original\n");
        Assert.True((await CodeWriteTool.Run(_workspace, Args(("path", "a.txt"), ("content", "changed\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(folder, _workspace))).Value<bool>("success"));
        Workspace moved = new(_workspace.Id, "moved", Path.Combine(_base, "moved"), true);
        Directory.CreateDirectory(moved.Root);
        string target = Path.Combine(moved.Root, "a.txt");
        File.WriteAllText(target, "other project\n");
        Assert.Empty(ChangeJournalService.Revert(folder, moved, null, true).Reverted);
        Assert.Equal("other project\n", File.ReadAllText(target));
        Assert.Single(ChangeJournalService.List(folder, _workspace));
    }

    [Fact]
    public async Task RecreatedSharedRootAtSamePathCannotUsePreviousIncarnationsJournal()
    {
        Workspace original = new("root:repo", "repo", _workspace.Root, false, "generation-one");
        Workspace replacement = new("root:repo", "repo", _workspace.Root, false, "generation-two");
        Put("same.txt", "old baseline\n");
        Assert.True((await CodeWriteTool.Run(original, Args(("path", "same.txt"), ("content", "old change\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(_journalFolder, original))).Value<bool>("success"));
        string path = Path.Combine(_journalFolder, "journal.json");
        byte[] bytes = File.ReadAllBytes(path);
        File.WriteAllText(Full("same.txt"), "replacement checkout\n");
        Assert.NotNull(ChangeJournalService.Availability(_journalFolder, replacement));
        Assert.Empty(ChangeJournalService.Revert(_journalFolder, replacement, null, true).Reverted);
        JObject candidate = ChangeJournalService.InspectLegacy(_journalFolder, replacement, "current-scope");
        Assert.Equal("startFresh", candidate.Value<string>("action"));
        Assert.Equal("replacement checkout\n", File.ReadAllText(Full("same.txt")));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Null(ChangeJournalService.RecoverLegacy(_journalFolder, replacement, "current-scope", candidate.Value<string>("candidate")));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"))));
        Assert.Equal("replacement checkout\n", File.ReadAllText(Full("same.txt")));
        Assert.Null(ChangeJournalService.Availability(_journalFolder, replacement));
        Assert.Empty(ChangeJournalService.List(_journalFolder, replacement));
        Assert.Empty(ChangeJournalService.Revert(_journalFolder, replacement, null, true).Reverted);
        Assert.True((await CodeWriteTool.Run(replacement, Args(("path", "same.txt"), ("content", "new change\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(_journalFolder, replacement))).Value<bool>("success"));
        Assert.Single(ChangeJournalService.Revert(_journalFolder, replacement, null, false).Reverted);
        Assert.Equal("replacement checkout\n", File.ReadAllText(Full("same.txt")));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"))));
    }

    [Fact]
    public async Task PathOnlySharedRootJournalRequiresExplicitRecoveryAndKeepsExactBackup()
    {
        Workspace root = new("root:repo", "repo", _workspace.Root, false, "generation-one");
        Put("same.txt", "baseline\n");
        Assert.True((await CodeWriteTool.Run(root, Args(("path", "same.txt"), ("content", "change\n"), ("overwrite", true)), CancellationToken.None, new ChangeRecorder(_journalFolder, root))).Value<bool>("success"));
        string path = Path.Combine(_journalFolder, "journal.json");
        JObject old = JObject.Parse(File.ReadAllText(path));
        old.Remove("workspaceIncarnation");
        File.WriteAllText(path, old.ToString());
        byte[] bytes = File.ReadAllBytes(path);
        Assert.NotNull(ChangeJournalService.Availability(_journalFolder, root));
        JObject candidate = ChangeJournalService.InspectLegacy(_journalFolder, root, "scope-a");
        Assert.NotNull(candidate);
        Workspace replacement = root with { Incarnation = "generation-two" };
        Assert.NotNull(ChangeJournalService.RecoverLegacy(_journalFolder, replacement, "scope-a", candidate.Value<string>("candidate")));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Null(ChangeJournalService.RecoverLegacy(_journalFolder, root, "scope-a", candidate.Value<string>("candidate")));
        Assert.Equal("change\n", File.ReadAllText(Full("same.txt")));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_journalFolder, "journal.legacy-*.json"))));
        Assert.Equal("generation-one", JObject.Parse(File.ReadAllText(path)).Value<string>("workspaceIncarnation"));
        Assert.Null(ChangeJournalService.Availability(_journalFolder, root));
        Assert.Single(ChangeJournalService.Revert(_journalFolder, root, null, false).Reverted);
        Assert.Equal("baseline\n", File.ReadAllText(Full("same.txt")));
    }

    [Fact]
    public async Task AFailingJournalNeverStopsTheEdit()
    {
        // A file where the journal's folder should be makes every journal write fail.
        string blocked = Path.Combine(_base, "blocked");
        File.WriteAllText(blocked, "not a folder");
        ChangeRecorder broken = new(blocked, _workspace);

        JObject result = await CodeWriteTool.Run(_workspace, Args(("path", "ok.txt"), ("content", "still written\n")), CancellationToken.None, broken);

        Assert.True(result.Value<bool>("success"), result.ToString());
        Assert.Equal("still written\n", File.ReadAllText(Full("ok.txt")));
    }

    [Fact]
    public void AThreadIdThatIsNotASafeFolderNameHasNoJournal()
    {
        Assert.Null(ChangeJournalService.FolderFor(null, "abc"));
    }
}
