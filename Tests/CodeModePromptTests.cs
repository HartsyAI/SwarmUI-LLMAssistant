using System.IO;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>What a code-mode chat is told: the preamble in the system prompt, the turn note on the newest user message, the check for unchecked changes,
/// the second instructions file and the workspace starter instructions.</summary>
public sealed class CodeModePromptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llma-prompt-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Workspace _workspace;

    public CodeModePromptTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = new Workspace("user:test", "test", _root, true);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the temp folder cleanup.
        }
    }

    private void Put(string relative, string text)
    {
        string full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Get(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    private static string Preamble(JObject settings = null, bool compact = false, string path = null, bool hasInstructions = true)
        => CodeModePromptService.BuildPreamble(settings, compact, "my-app", path, hasInstructions, "Linux", "/bin/sh");

    // ---- the preamble ----

    [Fact]
    public void OnlyModelsRunningInThisServerAreLocal()
    {
        Assert.True(CodeModePromptService.IsLocalModel(new LLMModelInfo { Provider = "hartsy-local" }));
        Assert.True(CodeModePromptService.IsLocalModel(new LLMModelInfo { Provider = "HARTSY-LOCAL" }));
        Assert.False(CodeModePromptService.IsLocalModel(new LLMModelInfo { Provider = "openai" }));
        Assert.False(CodeModePromptService.IsLocalModel(new LLMModelInfo { Provider = "swarm-native" }));
        Assert.False(CodeModePromptService.IsLocalModel(new LLMModelInfo()));
        Assert.False(CodeModePromptService.IsLocalModel(null));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4096, true)]
    [InlineData(16384, true)]
    [InlineData(16385, false)]
    [InlineData(131072, false)]
    public void SmallWindowsGetTheCompactPreamble(int window, bool compact) => Assert.Equal(compact, CodeModePromptService.UseCompact(window));

    [Fact]
    public void ThePreambleTeachesTheHabitsAndNamesTheWorkspaceAndSystem()
    {
        string text = Preamble();
        Assert.StartsWith(CodeModePromptService.DefaultPreamble, text);
        Assert.Contains("code_read before editing", text);
        Assert.Contains("code_todo", text);
        Assert.Contains("code_bash", text);
        Assert.Contains("Workspace: my-app.", text);
        Assert.Contains("System: Linux; code_bash runs commands with /bin/sh", text);
        Assert.DoesNotContain(CodeModePromptService.NoInstructionsHint, text);
        Assert.StartsWith(CodeModePromptService.DefaultCompactPreamble, Preamble(compact: true));
        Assert.True(CodeModePromptService.DefaultCompactPreamble.Length < CodeModePromptService.DefaultPreamble.Length / 2);
    }

    [Fact]
    public void TheAbsolutePathIsOnlyWrittenWhenGiven()
    {
        Assert.DoesNotContain("/srv/", Preamble());
        Assert.Contains("Workspace: my-app (/srv/work/my-app).", Preamble(path: "/srv/work/my-app"));
    }

    [Fact]
    public void AWorkspaceWithNoInstructionsIsToldToFindItsCheckCommands()
        => Assert.EndsWith(CodeModePromptService.NoInstructionsHint, Preamble(hasInstructions: false));

    [Fact]
    public void ThePreambleIsTheSameEveryTurnAndNeverNamesTheApprovalMode()
    {
        // Byte-identical for the same chat, so a reused prompt prefix stays valid; the mode lives in the turn note instead.
        Assert.Equal(Preamble(), Preamble());
        foreach (string mode in new[] { "ask", "auto", "plan" })
        {
            Assert.DoesNotContain(CodeModePromptService.DescribeMode(mode), Preamble());
        }
        Assert.DoesNotContain("Approval mode", Preamble());
    }

    [Fact]
    public void AnAdminCanReplaceThePreambleTextButNotTheWorkspaceLines()
    {
        JObject settings = new() { ["preamble"] = "Custom rules\r\nline two", ["compactPreamble"] = "" };
        string text = Preamble(settings);
        Assert.StartsWith("Custom rules\nline two", text);
        Assert.Contains("Workspace: my-app.", text);
        // An empty compact replacement keeps the built-in compact text.
        Assert.StartsWith(CodeModePromptService.DefaultCompactPreamble, Preamble(settings, compact: true));
        string huge = Preamble(new JObject { ["preamble"] = new string('x', CodeModePromptService.MaxPreambleChars + 100) });
        Assert.True(huge.IndexOf("\n\nWorkspace:", StringComparison.Ordinal) == CodeModePromptService.MaxPreambleChars);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuiltInPreambleNamesOnlyOfferedTools(bool compact)
    {
        HashSet<string> offered = ["code_read", "code_glob"];
        string text = CodeModePromptService.BuildPreamble(null, compact, "my-app", null, true, "Linux", "/bin/sh", offered);
        Assert.Contains("code_read", text);
        Assert.Contains("code_glob", text);
        foreach (string absent in new[] { "code_map", "code_grep", "code_edit", "code_write", "code_todo", "code_check", "code_bash" })
        {
            Assert.DoesNotContain(absent, text);
        }
        Assert.Contains("required capability is unavailable", text);
    }

    [Fact]
    public void CustomPreambleIsNotRewrittenWhenToolAvailabilityChanges()
    {
        JObject settings = new() { ["preamble"] = "Custom instructions mention code_edit." };
        string text = CodeModePromptService.BuildPreamble(settings, false, "my-app", null, true, "Linux", "/bin/sh", new HashSet<string> { "code_read" });
        Assert.StartsWith("Custom instructions mention code_edit.\n\nWorkspace:", text);
        Assert.DoesNotContain("code_bash", text);
    }

    [Fact]
    public void VerificationNudgeNamesOnlyOfferedCheckTools()
    {
        string none = CodeModePromptService.BuildTurnNote("ask", true, offered: new HashSet<string> { "code_read" });
        Assert.Contains("Tell the user what remains unverified", none);
        Assert.DoesNotContain("code_check", none);
        Assert.DoesNotContain("code_bash", none);
        string one = CodeModePromptService.BuildTurnNote("ask", true, offered: new HashSet<string> { "code_check" });
        Assert.Contains("code_check", one);
        Assert.DoesNotContain("code_bash", one);
    }

    [Fact]
    public void CanonicalNamesRequireMatchingHandlers()
    {
        JObject[] tools = [new() { ["id"] = "code_bash", ["handlerId"] = "code_read" },
            new() { ["id"] = "run_checks", ["handlerId"] = "code_check" }, new() { ["id"] = "code_read", ["handlerId"] = "code_read" }];
        HashSet<string> offered = CodeModePromptService.OfferedCanonicalTools(tools);
        Assert.Contains("code_read", offered);
        Assert.DoesNotContain("code_bash", offered);
        string note = CodeModePromptService.BuildTurnNote("ask", true, offered: offered);
        Assert.Contains("Tell the user what remains unverified", note);
        Assert.DoesNotContain("code_check", note);
    }

    [Theory]
    [InlineData("plan", false)]
    [InlineData("ask", true)]
    public void VerificationNudgeDoesNotRequestCommandsWhenTheyAreRefused(string mode, bool unattended)
    {
        string note = CodeModePromptService.BuildTurnNote(mode, true, unattended, new HashSet<string> { "code_check" });
        Assert.DoesNotContain("run the project's checks", note);
        Assert.Contains("Tell the user what remains unverified", note);
    }

    [Fact]
    public void ReadOnlyWorkspaceDoesNotOfferToWriteInstructions()
    {
        string text = CodeModePromptService.BuildPreamble(null, false, "my-app", null, false, "Linux", "/bin/sh", new HashSet<string> { "code_read" });
        Assert.Contains("no AGENTS.md", text);
        Assert.DoesNotContain("offer to record", text);
    }

    // ---- the turn note ----

    [Fact]
    public void TheTurnNoteSaysWhatTheModeAllows()
    {
        Assert.Contains("wait for the user's approval", CodeModePromptService.BuildTurnNote("ask", false));
        Assert.Contains("call the appropriate tool; the approval interface will ask when required", CodeModePromptService.BuildTurnNote("ask", false));
        Assert.Contains("if the request is unclear or the change could lose work", CodeModePromptService.BuildTurnNote("ask", false));
        Assert.DoesNotContain("call the appropriate tool", CodeModePromptService.BuildTurnNote("ask", false, unattended: true));
        Assert.DoesNotContain("call the appropriate tool", CodeModePromptService.BuildTurnNote("plan", false));
        Assert.DoesNotContain("call the appropriate tool", CodeModePromptService.BuildTurnNote("auto", false));
        Assert.Contains("run without asking", CodeModePromptService.BuildTurnNote("auto", false));
        Assert.Contains("only reading is allowed", CodeModePromptService.BuildTurnNote("plan", false));
        // Unknown or missing is the default mode (auto).
        Assert.Equal(CodeModePromptService.BuildTurnNote("auto", false), CodeModePromptService.BuildTurnNote(null, false));
        // Nobody to approve: Ask refuses rather than waits.
        Assert.Contains("are refused", CodeModePromptService.BuildTurnNote("ask", false, unattended: true));
        Assert.Equal(CodeModePromptService.BuildTurnNote("plan", false), CodeModePromptService.BuildTurnNote("plan", false, unattended: true));
        string note = CodeModePromptService.BuildTurnNote("ask", true);
        Assert.StartsWith("[Code workspace note, not written by the user.", note);
        Assert.Contains("last changes were not checked", note);
        Assert.EndsWith("]", note);
        Assert.DoesNotContain("not checked", CodeModePromptService.BuildTurnNote("ask", false));
    }

    [Fact]
    public void TheTurnNoteGoesOnTheNewestUserMessageOnly()
    {
        List<ChatMessageData> history =
        [
            new() { Role = Roles.User, Content = "first" },
            new() { Role = Roles.Assistant, Content = "reply" },
            new() { Role = Roles.User, Content = "second" },
        ];
        CodeModePromptService.AddTurnNote(history, "[note]");
        Assert.Equal("first", history[0].Content);
        Assert.Equal("reply", history[1].Content);
        Assert.Equal("second\n\n[note]", history[2].Content);

        List<ChatMessageData> empty = [new() { Role = Roles.User, Content = "" }];
        CodeModePromptService.AddTurnNote(empty, "[note]");
        Assert.Equal("[note]", empty[0].Content);

        List<ChatMessageData> noUser = [new() { Role = Roles.Assistant, Content = "reply" }];
        CodeModePromptService.AddTurnNote(noUser, "[note]");
        Assert.Equal("reply", noUser[0].Content);
        // No note, or no history: nothing happens.
        CodeModePromptService.AddTurnNote(history, null);
        CodeModePromptService.AddTurnNote(null, "[note]");
        Assert.Equal("second\n\n[note]", history[2].Content);
    }

    // ---- unchecked changes ----

    private static JObject Call(string name, JObject result) => new() { ["name"] = name, ["arguments"] = new JObject(), ["result"] = result };

    private static readonly JObject Ok = new() { ["success"] = true };
    private static readonly JObject Failed = new() { ["success"] = false, ["error"] = "oldText was not found" };
    private static readonly JObject Denied = new() { ["success"] = false, ["denied"] = true, ["error"] = "The user denied this call." };
    private static readonly JObject ExitOne = new() { ["success"] = true, ["exitCode"] = 1 };

    private static JObject Reply(params JObject[] calls) => new() { ["role"] = Roles.Assistant, ["content"] = "done", ["toolCalls"] = new JArray(calls) };

    private static JObject UserSays(string text = "next") => new() { ["role"] = Roles.User, ["content"] = text };

    [Fact]
    public void AChangeWithNoCommandAfterItIsUnchecked()
    {
        Assert.True(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok)), UserSays()]));
        Assert.True(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_write", Ok))]));
    }

    [Fact]
    public void ACommandAfterTheLastChangeChecksIt()
    {
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok), Call("code_bash", ExitOne)), UserSays()]));
        // A command before the change does not check it.
        Assert.True(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_bash", Ok), Call("code_edit", Ok)), UserSays()]));
        Assert.True(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok), Call("code_bash", Ok), Call("code_edit", Ok)), UserSays()]));
        // A reply split over several saved messages is read as one.
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok)), Reply(Call("code_bash", Ok)), UserSays()]));
    }

    [Fact]
    public void FailedChangesAndRefusedCommandsDoNotCount()
    {
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Failed)), UserSays()]));
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Denied)), UserSays()]));
        // A refused command ran nothing, so the change is still unchecked.
        Assert.True(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok), Call("code_bash", Denied)), UserSays()]));
        // Reads and other tools change nothing.
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_read", Ok), Call("code_grep", Ok)), UserSays()]));
    }

    [Fact]
    public void OnlyTheMostRecentReplyIsLookedAt()
    {
        // An unchecked change two replies ago was already pointed out (or dealt with); the newest reply made none.
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), Reply(Call("code_edit", Ok)), UserSays(), Reply(), UserSays()]));
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays()]));
        Assert.False(CodeModePromptService.LastTurnUnverified([]));
        Assert.False(CodeModePromptService.LastTurnUnverified(null));
        Assert.False(CodeModePromptService.LastTurnUnverified([UserSays(), new JObject { ["role"] = Roles.Assistant, ["content"] = "no tools" }, UserSays()]));
    }

    // ---- the second instructions file ----

    [Fact]
    public void TheLocalInstructionsFileIsReadAfterTheProjectsOwn()
    {
        Put(ProjectInstructionsService.LocalFileName, "local rules");
        string alone = ProjectInstructionsService.Read(_workspace)!;
        Assert.Contains("local rules", alone);
        Assert.Contains(ProjectInstructionsService.LocalFileName, alone);
        Put("AGENTS.md", "project rules");
        string both = ProjectInstructionsService.Read(_workspace)!;
        Assert.True(both.IndexOf("project rules", StringComparison.Ordinal) < both.IndexOf("local rules", StringComparison.Ordinal));
        Assert.Equal(both, ProjectInstructionsService.Read(_workspace));
    }

    [Fact]
    public void ALongProjectFileDoesNotCrowdOutTheLocalOne()
    {
        Put("AGENTS.md", new string('p', ProjectInstructionsService.MaxChars + 1000));
        Put(ProjectInstructionsService.LocalFileName, "local rules");
        string text = ProjectInstructionsService.Read(_workspace)!;
        Assert.Contains("left out", text);
        Assert.Contains("local rules", text);
    }

    [Fact]
    public void HasAnyAgreesWithReadOnWhatInstructionsAreThere()
    {
        Assert.False(ProjectInstructionsService.HasAny(_workspace));
        Assert.Null(ProjectInstructionsService.Read(_workspace));
        Put("AGENTS.md", "");
        Assert.False(ProjectInstructionsService.HasAny(_workspace));
        Assert.Null(ProjectInstructionsService.Read(_workspace));
        Put("CLAUDE.md", "claude rules");
        Assert.True(ProjectInstructionsService.HasAny(_workspace));
        Assert.NotNull(ProjectInstructionsService.Read(_workspace));
    }

    [Fact]
    public void HasAnyFindsTheLocalFileAlone()
    {
        Put(ProjectInstructionsService.LocalFileName, "local rules");
        Assert.True(ProjectInstructionsService.HasAny(_workspace));
        Assert.Contains("local rules", ProjectInstructionsService.Read(_workspace)!);
    }

    // ---- starter instructions ----

    [Fact]
    public void OnlyTheSwarmUITemplateHasText()
    {
        Assert.Equal(ProjectInstructionsScaffold.SwarmUITemplate, ProjectInstructionsScaffold.TemplateText("swarmui", null));
        Assert.Equal(ProjectInstructionsScaffold.SwarmUITemplate, ProjectInstructionsScaffold.TemplateText(" SwarmUI ", new JObject()));
        Assert.Null(ProjectInstructionsScaffold.TemplateText("blank", null));
        Assert.Null(ProjectInstructionsScaffold.TemplateText("nope", null));
        Assert.Null(ProjectInstructionsScaffold.TemplateText(null, null));
        Assert.Equal("Admin text", ProjectInstructionsScaffold.TemplateText("swarmui", new JObject { ["templates"] = new JObject { ["swarmui"] = "Admin text\r\n" } }));
        // The built-in text keeps its paragraphs flush left, so the file reads as plain markdown.
        Assert.StartsWith("# Agent instructions: SwarmUI work", ProjectInstructionsScaffold.SwarmUITemplate);
        Assert.DoesNotContain("\n    ", ProjectInstructionsScaffold.SwarmUITemplate);
    }

    [Fact]
    public void AnEmptyWorkspaceGetsAnAgentsMd()
    {
        Assert.Equal("AGENTS.md", ProjectInstructionsScaffold.Write(_workspace, "swarmui", null, out string error));
        Assert.Null(error);
        Assert.StartsWith("# Agent instructions: SwarmUI work", Get("AGENTS.md"));
        Assert.Contains("Agent instructions: SwarmUI work", ProjectInstructionsService.Read(_workspace));
    }

    [Fact]
    public void AProjectsOwnFileIsNeverChangedAndTheLocalFileIsUsedInstead()
    {
        Put("CLAUDE.md", "the project's own rules");
        Assert.Equal(ProjectInstructionsService.LocalFileName, ProjectInstructionsScaffold.Write(_workspace, "swarmui", null, out _));
        Assert.Equal("the project's own rules", Get("CLAUDE.md"));
        Assert.False(File.Exists(Path.Combine(_root, "AGENTS.md")));
        string text = ProjectInstructionsService.Read(_workspace)!;
        Assert.Contains("the project's own rules", text);
        Assert.Contains("Agent instructions: SwarmUI work", text);
        // Both there: nothing is written, nothing is replaced.
        Put(ProjectInstructionsService.LocalFileName, "my own local notes");
        Assert.Null(ProjectInstructionsScaffold.TargetFor(_workspace));
        Assert.Null(ProjectInstructionsScaffold.Write(_workspace, "swarmui", null, out string error));
        Assert.Contains("already has", error);
        Assert.Equal("my own local notes", Get(ProjectInstructionsService.LocalFileName));
    }

    [Fact]
    public void AnUnknownTemplateWritesNothing()
    {
        Assert.Null(ProjectInstructionsScaffold.Write(_workspace, "blank", null, out string blank));
        Assert.Null(ProjectInstructionsScaffold.Write(_workspace, "nope", null, out string unknown));
        Assert.Contains("no instructions template", blank);
        Assert.Contains("'nope'", unknown);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void TheDefaultSettingsHoldEveryCodeModeKey()
    {
        JObject defaults = CodeModePromptService.DefaultSettings();
        Assert.Equal("", defaults.Value<string>("preamble"));
        Assert.Equal("", defaults.Value<string>("compactPreamble"));
        Assert.False(defaults.Value<bool>("sendWorkspacePath"));
        Assert.True(defaults.Value<bool>("verifyNudge"));
        Assert.IsType<JObject>(defaults["templates"]);
    }
}
