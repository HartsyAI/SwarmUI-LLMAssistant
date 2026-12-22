using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>The Phase E project-awareness pieces: check discovery and diagnostic parsing, git against a real temporary repository,
/// the workspace map, and the read continuation hint.</summary>
public sealed class CodeProjectToolsTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "llma-proj-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Workspace _workspace;

    public CodeProjectToolsTests()
    {
        string root = Path.Combine(_base, "ws");
        Directory.CreateDirectory(root);
        _workspace = new Workspace("user:test", "test", root, true);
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

    private Task<JObject> Check(params (string, object)[] a) => CodeCheckTool.Run(_workspace, Args(a), CancellationToken.None);

    private Task<JObject> Git(params (string, object)[] a) => CodeGitTool.Run(_workspace, Args(a), CancellationToken.None);

    private Task<JObject> Map(params (string, object)[] a) => CodeMapTool.Run(_workspace, Args(a), CancellationToken.None);

    private static void Ok(JObject result) => Assert.True(result.Value<bool>("success"), result.ToString());

    private static string Failed(JObject result)
    {
        Assert.False(result.Value<bool>("success"), result.ToString());
        return result.Value<string>("error")!;
    }

    // ---- diagnostics parsing ----

    [Fact]
    public void TheParserKnowsTheUsualBuildAndLintShapes()
    {
        string output = string.Join('\n',
            "Build started 1/1",
            "C:\\repo\\src\\A.cs(12,5): error CS1002: ; expected [C:\\repo\\x.csproj]",
            "src/B.ts(3,10): error TS2322: Type 'x' is not assignable.",
            "src/C.js",
            "  7:2  warning  Unexpected console  no-console",
            "src/D.cpp:44:9: error: use of undeclared identifier 'x'",
            "src/E.cs:50: warning CS0168: variable declared but never used",
            "error MSB1003: Specify a project or solution file.");
        (List<Diagnostic> diagnostics, int total) = DiagnosticsParser.Parse(output);
        Assert.Equal(6, total);
        Assert.Equal(6, diagnostics.Count);

        Diagnostic dotnet = diagnostics[0];
        Assert.Equal("C:\\repo\\src\\A.cs", dotnet.File);
        Assert.Equal(12, dotnet.Line);
        Assert.Equal(5, dotnet.Column);
        Assert.Equal("error", dotnet.Severity);
        Assert.Contains("CS1002", dotnet.Message);

        Diagnostic tsc = diagnostics[1];
        Assert.Equal("src/B.ts", tsc.File);
        Assert.Equal(3, tsc.Line);
        Assert.Equal("error", tsc.Severity);

        Diagnostic eslint = diagnostics[2];
        Assert.Equal("src/C.js", eslint.File);
        Assert.Equal(7, eslint.Line);
        Assert.Equal("warning", eslint.Severity);
        Assert.Contains("Unexpected console", eslint.Message);

        Diagnostic gcc = diagnostics[3];
        Assert.Equal("src/D.cpp", gcc.File);
        Assert.Equal(44, gcc.Line);
        Assert.Equal(9, gcc.Column);

        Diagnostic bare = diagnostics[5];
        Assert.Null(bare.File);
        Assert.Equal("error", bare.Severity);
        Assert.Contains("MSB1003", bare.Message);
    }

    [Fact]
    public void TheParserSkipsNoiseAndCapsAndDeduplicates()
    {
        string output = string.Join('\n',
            "this is not a diagnostic",
            "src/A.cs(1,1): error CS1: one",
            "src/A.cs(1,1): error CS1: one",
            "src/A.cs(2,1): note CS2: just a note");
        (List<Diagnostic> diagnostics, int total) = DiagnosticsParser.Parse(output);
        Assert.Equal(2, total);
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal("note", diagnostics[1].Severity);

        // More diagnostics than the cap keeps are still counted.
        string many = string.Join('\n', Enumerable.Range(1, DiagnosticsParser.MaxDiagnostics + 20).Select(i => $"f{i}.cs({i},1): error CS{i}: m"));
        (List<Diagnostic> capped, int found) = DiagnosticsParser.Parse(many);
        Assert.Equal(DiagnosticsParser.MaxDiagnostics + 20, found);
        Assert.Equal(DiagnosticsParser.MaxDiagnostics, capped.Count);
    }

    // ---- check discovery ----

    [Fact]
    public void ChecksComeFromLlmaJsonInEitherShape()
    {
        Assert.Empty(CodeCheckTool.Discover(_workspace));
        Put(".llma.json", "{\"checks\": [\"dotnet build\", {\"name\": \"test\", \"command\": \"dotnet test\"}]}");
        List<CheckCommand> checks = CodeCheckTool.Discover(_workspace);
        Assert.Equal(2, checks.Count);
        Assert.Equal("dotnet build", checks[0].Command);
        Assert.Equal("test", checks[1].Name);
        Assert.Equal("dotnet test", checks[1].Command);

        Put(".llma.json", "{\"check\": \"npm test\"}");
        Assert.Single(CodeCheckTool.Discover(_workspace));
        Assert.Equal("npm test", CodeCheckTool.Discover(_workspace)[0].Command);
    }

    [Fact]
    public void LlmaJsonWinsOverAgentsMdAndBadJsonFallsThrough()
    {
        Put("AGENTS.md", "---\nchecks:\n  - echo from-agents\n---\n\n# Title\n");
        Assert.Equal("echo from-agents", CodeCheckTool.Discover(_workspace).Single().Command);
        Put(".llma.json", "{\"checks\": [\"echo from-json\"]}");
        Assert.Equal("echo from-json", CodeCheckTool.Discover(_workspace).Single().Command);
        Put(".llma.json", "not json at all");
        Assert.Equal("echo from-agents", CodeCheckTool.Discover(_workspace).Single().Command);
    }

    [Fact]
    public void AgentsMdFrontMatterReadsNamedAndPlainChecks()
    {
        Put("AGENTS.md", "---\ntitle: x\nchecks:\n  - name: build\n    command: dotnet build\n  - npm test\nother: y\n---\nbody\n");
        List<CheckCommand> checks = CodeCheckTool.Discover(_workspace);
        Assert.Equal(2, checks.Count);
        Assert.Equal("build", checks[0].Name);
        Assert.Equal("dotnet build", checks[0].Command);
        Assert.Equal("npm test", checks[1].Command);
    }

    [Fact]
    public async Task ACheckRunsItsCommandAndParsesWhatItPrints()
    {
        Put(".llma.json", "{\"checks\": [{\"name\": \"lint\", \"command\": \"echo src/a.cs:3:4: error: CS100: broken\"}]}");
        JObject result = await Check(("name", "lint"));
        Ok(result);
        JObject one = (JObject)((JArray)result["checks"]!).Single();
        Assert.Equal("lint", one.Value<string>("name"));
        Assert.Equal(0, one.Value<int>("exitCode"));
        JArray diagnostics = (JArray)one["diagnostics"]!;
        Assert.Single(diagnostics);
        Assert.Equal("error", diagnostics[0]!["severity"]!.ToString());
        Assert.Equal(3, diagnostics[0]!["line"]!.Value<int>());
        Assert.Contains("a.cs", diagnostics[0]!["file"]!.ToString());
    }

    [Fact]
    public async Task CheckDiagnosticsAreRelativeToTheCommandDirectory()
    {
        Put("frontend/src/a.cs", "");
        Put(".llma.json", "{\"checks\": [\"echo src/a.cs:3:4: error: CS100: broken\"]}");
        JObject result = await Check(("workingDirectory", "frontend"));
        Ok(result);
        Assert.Equal("frontend/src/a.cs", result["checks"][0]["diagnostics"][0]["file"].ToString());
    }

    [Fact]
    public async Task NoChecksIsAGuidedFailureAndAnUnknownNameListsTheChoices()
    {
        Assert.Contains(".llma.json", Failed(await Check()));
        Put(".llma.json", "{\"checks\": [{\"name\": \"one\", \"command\": \"echo 1\"}, {\"name\": \"two\", \"command\": \"echo 2\"}]}");
        Assert.Contains("one, two", Failed(await Check(("name", "three"))));
        // A 1-based position works too.
        JObject result = await Check(("name", "2"));
        Ok(result);
        Assert.Equal("two", ((JObject)((JArray)result["checks"]!).Single()).Value<string>("name"));
    }

    [Fact]
    public async Task ACheckThatFailsReportsItsExitCodeAndOutput()
    {
        // The shell itself runs (so the check ran), but the command inside it does not exist: a nonzero exit and the shell's own words.
        Put(".llma.json", "{\"checks\": [\"definitely-not-a-real-command-xyz\"]}");
        JObject result = await Check();
        Ok(result);
        JObject one = (JObject)((JArray)result["checks"]!).Single();
        Assert.NotEqual(0, one.Value<int>("exitCode"));
        Assert.Empty((JArray)one["diagnostics"]!);
        Assert.False(string.IsNullOrEmpty(one.Value<string>("output")));
    }

    // ---- git ----

    private static bool? _gitAvailable;

    /// <summary>Whether git runs on this machine; tests that need a repository return early without it.</summary>
    private static bool GitAvailable()
    {
        if (_gitAvailable is null)
        {
            ProcessResult result = ProcessRunner.RunAsync("git", ["--version"], null, null, TimeSpan.FromSeconds(10), 1_000, CancellationToken.None).GetAwaiter().GetResult();
            _gitAvailable = result.StartError is null && result.ExitCode == 0;
        }
        return _gitAvailable.Value;
    }

    /// <summary>A workspace that is a real git repository with one commit, made through git itself.</summary>
    private async Task InitRepoAsync()
    {
        if (!GitAvailable())
        {
            return;
        }
        ProcessResult init = await ProcessRunner.RunAsync("git", ["init", "-q"], _workspace.Root, null, TimeSpan.FromSeconds(30), 4_000, CancellationToken.None);
        Assert.Equal(0, init.ExitCode);
        await ProcessRunner.RunAsync("git", ["config", "user.email", "t@t"], _workspace.Root, null, TimeSpan.FromSeconds(10), 1_000, CancellationToken.None);
        await ProcessRunner.RunAsync("git", ["config", "user.name", "t"], _workspace.Root, null, TimeSpan.FromSeconds(10), 1_000, CancellationToken.None);
        Put("a.txt", "one\n");
        Put("dir/b.txt", "two\n");
        await ProcessRunner.RunAsync("git", ["add", "-A"], _workspace.Root, null, TimeSpan.FromSeconds(10), 1_000, CancellationToken.None);
        ProcessResult commit = await ProcessRunner.RunAsync("git", ["commit", "-qm", "first"], _workspace.Root, null, TimeSpan.FromSeconds(10), 4_000, CancellationToken.None);
        Assert.Equal(0, commit.ExitCode);
    }

    [Fact]
    public async Task GitStatusIdentifiesAnAncestorRepository()
    {
        await InitRepoAsync();
        if (!GitAvailable())
        {
            return;
        }
        JObject rootStatus = await Git(("action", "status"));
        Ok(rootStatus);
        Assert.Equal("", rootStatus.Value<string>("workspacePrefix"));
        Assert.Null(rootStatus.Value<string>("warning"));

        Workspace nested = new("user:nested", "nested", Full("dir"), true);
        File.AppendAllText(Full("dir/b.txt"), "changed\n");
        File.AppendAllText(Full("a.txt"), "outside\n");
        JObject status = await CodeGitTool.Run(nested, Args(("action", "status")), CancellationToken.None);
        Ok(status);
        Assert.Equal(Path.GetFullPath(_workspace.Root), Path.GetFullPath(status.Value<string>("repositoryRoot")!),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Assert.Equal("dir", status.Value<string>("workspacePrefix"));
        Assert.Contains("ancestor repository", status.Value<string>("warning"));
        Assert.Equal(rootStatus.Value<string>("branch"), status.Value<string>("branch"));
        JArray files = (JArray)status["files"]!;
        Assert.Single(files);
        Assert.Equal("b.txt", files[0]!.Value<string>("path"));
    }

    [Fact]
    public void GitRepositoryDiscoveryRejectsAnUnavailablePrefix()
    {
        ProcessResult top = new(0, "/repo\n", "", false, false, false);
        ProcessResult[] failures =
        [
            new(-1, "", "", false, false, false, "start failed"),
            new(-1, "", "", true, false, false),
            new(-1, "", "", false, true, false),
            new(1, "", "git error", false, false, false),
            new(0, "partial", "", false, false, true),
        ];
        foreach (ProcessResult failure in failures)
        {
            (string repo, string prefix, string error) = WorkspaceGit.ParseRepoInfo(top, failure);
            Assert.Null(repo);
            Assert.Null(prefix);
            Assert.Contains("Could not determine the workspace's repository prefix", error);
        }
    }

    [Fact]
    public void GitRepositoryDiscoveryPreservesWhitespaceInPaths()
    {
        ProcessResult top = new(0, "/repo with space \n", "", false, false, false);
        ProcessResult prefix = new(0, " /\n", "", false, false, false);
        (string repo, string path, string error) = WorkspaceGit.ParseRepoInfo(top, prefix);
        Assert.Null(error);
        Assert.Equal("/repo with space ", repo);
        Assert.Equal(" ", path);
    }

    [Fact]
    public async Task GitStatusDiffLogShowAgainstARealRepo()
    {
        await InitRepoAsync();
        if (!GitAvailable() || !Directory.Exists(Path.Combine(_workspace.Root, ".git")))
        {
            return;
        }
        File.AppendAllText(Full("a.txt"), "two\n");
        File.Delete(Full("dir/b.txt"));
        Put("new.txt", "fresh\n");

        JObject status = await Git(("action", "status"));
        Ok(status);
        JArray files = (JArray)status["files"]!;
        Assert.Equal(3, status.Value<int>("count"));
        Assert.Contains(files, f => f.Value<string>("path") == "a.txt" && f.Value<string>("status") == "modified");
        Assert.Contains(files, f => f.Value<string>("path") == "dir/b.txt" && f.Value<string>("status") == "deleted");
        Assert.Contains(files, f => f.Value<string>("path") == "new.txt" && f.Value<string>("status") == "created");

        JObject diff = await Git(("action", "diff"));
        Ok(diff);
        Assert.Contains("+two", diff.Value<string>("stdout"));
        JObject pathDiff = await Git(("action", "diff"), ("path", "a.txt"));
        Assert.DoesNotContain("b.txt", pathDiff.Value<string>("stdout"));

        JObject log = await Git(("action", "log"));
        Ok(log);
        JArray commits = (JArray)log["commits"]!;
        Assert.Single(commits);
        Assert.Equal("first", commits[0]!.Value<string>("subject"));

        JObject show = await Git(("action", "show"));
        Ok(show);
        Assert.Contains("first", show.Value<string>("stdout"));
        Assert.Contains("commit", Failed(await Git(("action", "show"), ("ref", "HEAD:a.txt"))));
        Assert.Contains("commit", Failed(await Git(("action", "show"), ("ref", "HEAD^{tree}"))));
        Ok(await Git(("action", "show"), ("ref", "HEAD"), ("path", "a.txt")));
    }

    [Fact]
    public async Task GitCommitAndBranchAreWritesThatAlwaysAsk()
    {
        await InitRepoAsync();
        if (!GitAvailable() || !Directory.Exists(Path.Combine(_workspace.Root, ".git")))
        {
            return;
        }
        // The risk escalation is what makes every mode ask: commit and a named branch are Write, the rest Read.
        Assert.Equal(ToolRisk.Write, new CodeGitTool().RiskForCall(null, Args(("action", "commit"), ("message", "x"))));
        Assert.Equal(ToolRisk.Write, new CodeGitTool().RiskForCall(null, Args(("action", "branch"), ("name", "feature"))));
        Assert.Equal(ToolRisk.Read, new CodeGitTool().RiskForCall(null, Args(("action", "status"))));
        Assert.Equal(ToolRisk.Read, new CodeGitTool().RiskForCall(null, Args(("action", "branch"))));
        Assert.Contains("message is required", Failed(await Git(("action", "commit"))));

        File.AppendAllText(Full("a.txt"), "three\n");
        JObject commit = await Git(("action", "commit"), ("message", "second commit"));
        Ok(commit);
        JObject status = await Git(("action", "status"));
        string main = status.Value<string>("branch")!;
        Assert.Equal(0, status.Value<int>("count"));
        JObject log = await Git(("action", "log"));
        Assert.Equal("second commit", ((JArray)log["commits"]!)[0]!.Value<string>("subject"));

        JObject branch = await Git(("action", "branch"), ("name", "feature"));
        Ok(branch);
        JObject list = await Git(("action", "branch"));
        Ok(list);
        Assert.Contains(((JArray)list["branches"]!).OfType<JObject>(), b => b.Value<string>("name") == "feature" && b.Value<bool>("current"));
        // git refuses to delete the branch that is checked out, so switch back first.
        Ok(await Git(("action", "branch"), ("name", main)));
        JObject del = await Git(("action", "branch"), ("name", "feature"), ("delete", true));
        Ok(del);
    }

    [Fact]
    public async Task GitRefusesWhatIsNotARepoAndRejectsBadActions()
    {
        if (!GitAvailable())
        {
            return;
        }
        Assert.Contains("not inside a git repository", Failed(await Git(("action", "status"))));
        Assert.Contains("action is required", Failed(await Git()));
        Assert.Contains("action is required", Failed(await Git(("action", "push"))));
        // The repository check runs before the per-action argument checks.
        Assert.Contains("not inside a git repository", Failed(await Git(("action", "commit"))));
    }

    [Fact]
    public async Task HeadChangesDescribeTheRepoAgainstHead()
    {
        await InitRepoAsync();
        if (!GitAvailable() || !Directory.Exists(Path.Combine(_workspace.Root, ".git")))
        {
            return;
        }
        File.AppendAllText(Full("a.txt"), "two\n");
        File.Delete(Full("dir/b.txt"));
        Put("new.txt", "fresh\n");

        WorkspaceGit.HeadChanges head = await WorkspaceGit.HeadChangesAsync(_workspace, CancellationToken.None, withDiff: true);
        Assert.Null(head.Error);
        Assert.Equal(3, head.Changes.Count);
        ChangeJournalService.FileChange modified = head.Changes.Single(c => c.Path == "a.txt");
        Assert.Equal("modified", modified.Status);
        Assert.False(modified.Revertable);
        Assert.Contains("+two", modified.Diff);
        Assert.Equal("deleted", head.Changes.Single(c => c.Path == "dir/b.txt").Status);
        ChangeJournalService.FileChange created = head.Changes.Single(c => c.Path == "new.txt");
        Assert.Equal("created", created.Status);
        Assert.Contains("+fresh", created.Diff);

        // One path only.
        WorkspaceGit.HeadChanges one = await WorkspaceGit.HeadChangesAsync(_workspace, CancellationToken.None, withDiff: true, onlyPath: "a.txt");
        Assert.Single(one.Changes);
        Assert.Equal("a.txt", one.Changes[0].Path);

        Put("binary.dat", "a\0b");
        Put("large.txt", new string('x', (int)ChangeJournalService.MaxDiffBytes + 1));
        WorkspaceGit.HeadChanges skipped = await WorkspaceGit.HeadChangesAsync(_workspace, CancellationToken.None, withDiff: true);
        Assert.Contains(skipped.Changes, c => c.Path == "binary.dat" && c.Binary && c.Diff is null);
        Assert.Contains(skipped.Changes, c => c.Path == "large.txt" && c.Large && c.Diff is null);
    }

    // ---- map and read caps ----

    [Fact]
    public async Task TheMapShowsFoldersWithCountsAndTypes()
    {
        Put("src/a.cs", "");
        Put("src/b.cs", "");
        Put("src/deep/c.ts", "");
        Put("docs/readme.md", "");
        Put("README.md", "");
        Put("bin.dat", "x");
        JObject result = await Map();
        Ok(result);
        string map = result.Value<string>("map")!;
        Assert.Contains("src/ — 3 files", map);
        Assert.Contains(".cs ×2", map);
        Assert.Contains(".ts ×1", map);
        Assert.Contains("docs/ — 1 file", map);
        Assert.Contains("README.md", map);
        Assert.Equal(6, result.Value<int>("files"));
        Assert.False(result.Value<bool>("truncated"));

        JObject sub = await Map(("path", "src"));
        Ok(sub);
        Assert.Contains("src/", sub.Value<string>("map"));
        Assert.Contains("deep/", sub.Value<string>("map"));
        Assert.Contains("not exist", Failed(await Map(("path", "nope"))));
    }

    [Fact]
    public async Task ReadTellsTheModelWhereToContinue()
    {
        Put("long.txt", string.Join('\n', Enumerable.Range(1, 50).Select(i => $"line {i}")));
        JObject result = await CodeReadTool.Run(_workspace, Args(("path", "long.txt"), ("limit", 10)), CancellationToken.None);
        Ok(result);
        Assert.True(result.Value<bool>("truncated"));
        Assert.Equal(11, result.Value<int>("nextOffset"));
        JObject whole = await CodeReadTool.Run(_workspace, Args(("path", "long.txt"), ("limit", 100)), CancellationToken.None);
        Assert.False(whole.ContainsKey("nextOffset"));
    }
}
