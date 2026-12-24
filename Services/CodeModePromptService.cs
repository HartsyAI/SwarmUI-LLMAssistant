using System.Text;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>What a chat in code mode is told about working as a coding agent, so a user does not have to write tool-use discipline into an assistant
/// and a small local model gets the habits it needs (read before edit, small steps, a task list, verify after changing code).
/// <para><b>Two channels, split by how often they change.</b> The <see cref="BuildPreamble">preamble</see> goes in the system prompt and holds only what
/// stays the same for the life of a chat (the habits, the workspace's name, the operating system and shell), so the prompt is byte-identical from turn to
/// turn and a local model's reused conversation prefix stays valid. What changes (the approval mode, and a reminder when the last changes were not verified)
/// goes in a <see cref="BuildTurnNote">turn note</see> added to the copy of the latest user message that is sent, never to the saved chat, so switching
/// between Ask, Auto and Plan does not invalidate that prefix.</para>
/// <para><b>Host paths stay on the host.</b> The workspace's absolute path is only written into the prompt for a model that runs in this server's own
/// process (<see cref="IsLocalModel"/>), unless an admin allows it for every model with <c>codeMode.sendWorkspacePath</c>. Other models see the workspace's
/// name and paths relative to it, which is all the code tools take.</para>
/// <para>Admins can replace either preamble text in the shared settings (<c>codeMode.preamble</c>, <c>codeMode.compactPreamble</c>); the workspace lines are
/// always added after it.</para></summary>
public static class CodeModePromptService
{
    /// <summary>The settings key of the code-mode block, read from the shared layer only (it holds admin choices).</summary>
    public const string SettingsKey = "codeMode";

    /// <summary>A window at or below this many tokens gets the compact preamble.</summary>
    public const int CompactWindowTokens = 16_384;

    /// <summary>The longest preamble an admin can set; a longer one is cut.</summary>
    public const int MaxPreambleChars = 8_000;

    /// <summary>The provider ids whose models run inside this server's own process.</summary>
    public static readonly string[] LocalProviders = ["hartsy-local"];

    /// <summary>The tools that change files; a turn that used one and then ran no command left its changes unverified.</summary>
    public static readonly string[] EditTools = [ToolConstants.CodeWrite, ToolConstants.CodeEdit];

    /// <summary>The tools that count as checking the changes.</summary>
    public static readonly string[] VerifyTools = [ToolConstants.CodeBash, ToolConstants.CodeCheck];

    /// <summary>The default code-mode settings block, as the shared layer stores it.</summary>
    public static JObject DefaultSettings() => new()
    {
        // Empty uses the built-in text.
        ["preamble"] = "",
        ["compactPreamble"] = "",
        // Write the workspace's absolute path into the prompt for every model, not only the ones running in this server.
        ["sendWorkspacePath"] = false,
        // Remind the model, on its next turn, when it changed files and ran no command afterwards.
        ["verifyNudge"] = true,
        // Replacement texts for the workspace instruction templates, by template id (empty uses the built-in text).
        ["templates"] = new JObject(),
    };

    /// <summary>The built-in preamble for most models.</summary>
    public const string DefaultPreamble =
        "# Working as a coding agent\n\n"
        + "You work in a code workspace through tools: you read and change files and run commands yourself, and the user reviews the result.\n\n"
        + "How to work:\n"
        + "- Look before you change anything. code_map shows the workspace's shape; find files with code_glob and code_grep, and read a file with code_read before editing it. Never guess a path or what a file contains.\n"
        + "- Change files with code_edit, copying oldText exactly from what code_read returned, with enough surrounding lines to match once. Use code_write only for a new file or a full rewrite.\n"
        + "- Work in small steps: one tool call at a time, and read each result before the next call.\n"
        + "- For a job with three or more steps, keep a task list with code_todo and update it as each task starts and finishes.\n"
        + "- After changing code, check it: run the project's declared checks with code_check, or its build, tests or linters with code_bash, and fix what fails, unless the project's instructions say not to.\n"
        + "- Tool arguments are one valid JSON object with the parameters the tool lists, and nothing else.\n"
        + "- Some calls wait for the user's approval, and some are refused; a refused call's result says why. Do not repeat a refused call: change course or ask.\n"
        + "- If the request is unclear, or a change could lose work, ask before acting.\n"
        + "- When you finish, reply briefly: what you changed, how you checked it, and what is still open.\n"
        + "- The project's own instructions, when given below, take precedence over these defaults.";

    /// <summary>The built-in preamble for models with a small window.</summary>
    public const string DefaultCompactPreamble =
        "# Working as a coding agent\n\n"
        + "You change files and run commands in a workspace through tools.\n"
        + "- code_map shows the shape; find with code_glob/code_grep, read with code_read before editing. Never guess.\n"
        + "- Edit with code_edit, oldText copied exactly. code_write only for new files.\n"
        + "- One tool call at a time; read each result.\n"
        + "- Three or more steps: keep a code_todo list.\n"
        + "- After changes, run the checks (code_check, else code_bash), unless the project says not to.\n"
        + "- Arguments: one valid JSON object. Do not repeat a refused call.\n"
        + "- Unclear or risky: ask first. Finish with a short summary.\n"
        + "- The project's instructions below take precedence.";

    /// <summary>What the preamble says when the workspace has no instructions file.</summary>
    public const string NoInstructionsHint =
        "This workspace has no AGENTS.md: before relying on a build or test command, find it (look for *.csproj, package.json, Makefile or a README), "
        + "and offer to record the commands in an AGENTS.md.";

    /// <summary>The canonical tools named in the built-in preambles.</summary>
    private static readonly string[] PreambleTools = [ToolConstants.CodeMap, ToolConstants.CodeGlob, ToolConstants.CodeGrep, ToolConstants.CodeRead,
        ToolConstants.CodeEdit, ToolConstants.CodeWrite, ToolConstants.CodeTodo, ToolConstants.CodeCheck, ToolConstants.CodeBash];

    /// <summary>The built-in instructions for the tools actually offered. Null keeps the all-tools defaults for existing callers.</summary>
    internal static string PreambleForTools(bool compact, IReadOnlySet<string> offered)
    {
        if (offered is null || PreambleTools.All(offered.Contains))
        {
            return compact ? DefaultCompactPreamble : DefaultPreamble;
        }
        List<string> lines = ["# Working as a coding agent", "", compact ? "Use the available workspace tools. Inspect before changing; do not guess."
            : "Work in the workspace with the tools available to this chat. Inspect before changing; do not guess file contents."];
        if (offered.Contains(ToolConstants.CodeMap))
        {
            lines.Add("- code_map shows the workspace's shape.");
        }
        List<string> search = new[] { ToolConstants.CodeGlob, ToolConstants.CodeGrep }.Where(offered.Contains).ToList();
        if (search.Count > 0)
        {
            lines.Add($"- Find files with {string.Join(" and ", search)}.");
        }
        if (offered.Contains(ToolConstants.CodeRead))
        {
            lines.Add("- Read files with code_read before editing.");
        }
        if (offered.Contains(ToolConstants.CodeEdit))
        {
            lines.Add("- Use code_edit for exact replacements; copy oldText from what you read.");
        }
        if (offered.Contains(ToolConstants.CodeWrite))
        {
            lines.Add("- Use code_write for a new file or a full rewrite.");
        }
        if (offered.Contains(ToolConstants.CodeTodo))
        {
            lines.Add("- For three or more steps, keep the task list with code_todo.");
        }
        List<string> checks = new[] { ToolConstants.CodeCheck, ToolConstants.CodeBash }.Where(offered.Contains).ToList();
        if (checks.Count > 0)
        {
            lines.Add($"- Check changes with {string.Join(" or ", checks)} unless project instructions say not to.");
        }
        lines.Add("- If a required capability is unavailable, explain what remains instead of claiming it was done.");
        lines.Add("- Make one tool call at a time and read its result; use one valid JSON object for arguments.");
        lines.Add("- Respect refused calls. Ask if the request is unclear or a change could lose work.");
        lines.Add("- Finish with what changed, how it was checked and what remains. Project instructions take precedence.");
        return string.Join('\n', lines);
    }

    // ===== The decisions (pure, so they are tested without a server) =====

    /// <summary>Whether <paramref name="model"/> runs in this server's own process, so a host path written into its prompt never leaves the machine.
    /// An unknown model is treated as remote.</summary>
    public static bool IsLocalModel(LLMModelInfo model) => model?.Provider is string provider && LocalProviders.Contains(provider, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a window of <paramref name="window"/> tokens gets the compact preamble. An unknown window (0) gets the full one.</summary>
    public static bool UseCompact(int window) => window is > 0 and <= CompactWindowTokens;

    /// <summary>The shell <c>code_bash</c> runs commands with on this server.</summary>
    public static string ShellName => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    /// <summary>The operating system's name, as the model is told it.</summary>
    public static string OsName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

    /// <summary>The preamble text: the admin's replacement when set, else the built-in text, then the workspace lines.
    /// <paramref name="absolutePath"/> is the workspace's full path when it may be shown to this model, else null.</summary>
    public static string BuildPreamble(JObject codeSettings, bool compact, string workspaceLabel, string absolutePath, bool hasInstructions, string os, string shell, IReadOnlySet<string> offered = null)
    {
        string custom = codeSettings?[compact ? "compactPreamble" : "preamble"]?.ToString()?.Replace("\r\n", "\n").Trim();
        string text = string.IsNullOrEmpty(custom) ? PreambleForTools(compact, offered) : custom;
        if (text.Length > MaxPreambleChars)
        {
            text = text[..MaxPreambleChars];
        }
        StringBuilder sb = new(text);
        sb.Append("\n\n");
        sb.Append("Workspace: ").Append(string.IsNullOrWhiteSpace(workspaceLabel) ? "(unnamed)" : workspaceLabel.Trim());
        if (!string.IsNullOrEmpty(absolutePath))
        {
            sb.Append(" (").Append(absolutePath).Append(')');
        }
        sb.Append(". Paths you give the tools are relative to it and use /.\n");
        sb.Append("System: ").Append(os);
        if (offered is null || offered.Contains(ToolConstants.CodeBash))
        {
            sb.Append("; code_bash runs commands with ").Append(shell).Append(", starting in the workspace");
        }
        sb.Append('.');
        if (!hasInstructions)
        {
            sb.Append('\n').Append(offered is null || offered.Contains(ToolConstants.CodeWrite) || offered.Contains(ToolConstants.CodeEdit)
                ? NoInstructionsHint
                : "This workspace has no AGENTS.md: before relying on a build or test command, find it (look for *.csproj, package.json, Makefile or a README).");
        }
        return sb.ToString();
    }

    /// <summary>What the approval mode means, in the words the model is given.</summary>
    public static string DescribeMode(string mode, bool unattended = false) => ApprovalPolicy.Normalize(mode) switch
    {
        ApprovalModes.Ask when unattended => "Ask, with nobody present to approve: reading runs freely; changing files and running commands are refused, so describe the changes instead",
        ApprovalModes.Ask => "Ask: reading runs freely; changing files and running commands wait for the user's approval. When the user already requested a clear change, call the appropriate tool; the approval interface will ask when required. Ask in chat first if the request is unclear or the change could lose work",
        ApprovalModes.Plan => "Plan: only reading is allowed; investigate, then describe the changes you would make as a plan for the user to accept, instead of making them",
        _ => "Auto: your tool calls run without asking",
    };

    /// <summary>The note added to the latest user message for this turn: the approval mode, and a reminder to check the last changes when
    /// <paramref name="unverified"/>. Marked as coming from the workspace, not the user. <paramref name="unattended"/>: nobody can answer an approval.</summary>
    public static string BuildTurnNote(string approvalMode, bool unverified, bool unattended = false, IReadOnlySet<string> offered = null)
    {
        StringBuilder sb = new("[Code workspace note, not written by the user. Approval mode is ");
        sb.Append(DescribeMode(approvalMode, unattended)).Append('.');
        if (unverified)
        {
            List<string> checks = new[] { ToolConstants.CodeCheck, ToolConstants.CodeBash }.Where(id => offered is null || offered.Contains(id)).ToList();
            bool mayRunChecks = ApprovalPolicy.Normalize(approvalMode) != ApprovalModes.Plan
                && !(unattended && ApprovalPolicy.Normalize(approvalMode) == ApprovalModes.Ask);
            sb.Append(checks.Count > 0 && mayRunChecks ? $" Your last changes were not checked: run the project's checks with {string.Join(" or ", checks)} before going on, unless the project's instructions say not to."
                : " Your last changes were not checked. Tell the user what remains unverified.");
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>Whether the most recent reply on <paramref name="path"/> changed files with a code tool and ran no command after its last change.
    /// The reply is the run of assistant messages just before the newest user message (or at the end of the path when no user message follows them).
    /// A change counts only when its call succeeded; any command run after it counts as a check, whatever its exit code, since the model saw the result.</summary>
    public static bool LastTurnUnverified(IReadOnlyList<JObject> path)
    {
        if (path is null || path.Count == 0)
        {
            return false;
        }
        int index = path.Count - 1;
        while (index >= 0 && path[index]["role"]?.ToString() == Roles.User)
        {
            index--;
        }
        List<JObject> reply = [];
        while (index >= 0 && path[index]["role"]?.ToString() == Roles.Assistant)
        {
            reply.Insert(0, path[index]);
            index--;
        }
        bool changed = false;
        foreach (JObject message in reply)
        {
            foreach (JObject call in (message["toolCalls"] as JArray)?.OfType<JObject>() ?? [])
            {
                string name = call["name"]?.ToString() ?? "";
                if (EditTools.Contains(name) && Succeeded(call["result"]))
                {
                    changed = true;
                }
                else if (VerifyTools.Contains(name) && changed && Ran(call["result"]))
                {
                    changed = false;
                }
            }
        }
        return changed;
    }

    /// <summary>Whether a saved tool result reports success: an object without <c>success: false</c> or an <c>error</c>.</summary>
    private static bool Succeeded(JToken result)
    {
        if (result is not JObject obj)
        {
            return false;
        }
        if (obj["success"] is { Type: JTokenType.Boolean } success && !success.Value<bool>())
        {
            return false;
        }
        return obj["error"] is null or { Type: JTokenType.Null };
    }

    /// <summary>Whether a command call ran at all (it was not refused or stopped before running). A command that ran and failed still counts.</summary>
    private static bool Ran(JToken result)
        => result is JObject obj && (obj["exitCode"] is not null || Succeeded(obj));

    /// <summary>Adds <paramref name="note"/> after the text of the newest user message in <paramref name="history"/>. The history is the copy built
    /// for one request, so the saved chat is never changed. Nothing happens when there is no user message.</summary>
    /// <summary>A copy of <paramref name="history"/> whose newest user message carries <paramref name="note"/>, as <see cref="AddTurnNote"/> would add it. The messages
    /// themselves are not changed: the copy replaces only that one message, so each compare lane can carry the note of its own model's effective mode.</summary>
    public static List<ChatMessageData> WithTurnNote(IReadOnlyList<ChatMessageData> history, string note)
    {
        List<ChatMessageData> copy = [.. history];
        if (string.IsNullOrEmpty(note))
        {
            return copy;
        }
        for (int i = copy.Count - 1; i >= 0; i--)
        {
            if (copy[i].Role == Roles.User)
            {
                ChatMessageData message = copy[i].Copy();
                string content = message.Content ?? "";
                message.Content = content.Length == 0 ? note : $"{content}\n\n{note}";
                copy[i] = message;
                return copy;
            }
        }
        return copy;
    }

    public static void AddTurnNote(List<ChatMessageData> history, string note)
    {
        if (history is null || string.IsNullOrEmpty(note))
        {
            return;
        }
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role == Roles.User)
            {
                string content = history[i].Content ?? "";
                history[i].Content = content.Length == 0 ? note : $"{content}\n\n{note}";
                return;
            }
        }
    }

    // ===== Wiring =====

    /// <summary>The shared layer's code-mode block (admin choices), or the defaults.</summary>
    public static JObject SharedCodeSettings() => SettingsService.GetSettings()[SettingsKey] as JObject ?? DefaultSettings();

    /// <summary>Whether this chat gets the code-mode prompt: it is in code mode, the user may use it, and a code tool is really offered.</summary>
    public static bool Applies(User user, JObject thread, IEnumerable<JObject> enabledTools)
        => CodeModeService.BringsCodeTools(thread, user) && ProjectInstructionsService.HasCodeTool(enabledTools);

    /// <summary>Canonical tool names whose offered definitions still use the matching built-in handlers.</summary>
    internal static HashSet<string> OfferedCanonicalTools(IEnumerable<JObject> enabledTools)
        => [.. enabledTools.Where(t => t["id"]?.ToString() == t["handlerId"]?.ToString())
            .Select(t => t["id"]?.ToString()).Where(id => !string.IsNullOrEmpty(id))];

    /// <summary>The system prompt with the preamble added after it, for a chat the code-mode prompt <see cref="Applies">applies</see> to; otherwise unchanged.</summary>
    public static string Append(string systemPrompt, User user, JObject thread, IEnumerable<JObject> enabledTools, LLMModelInfo model, int window)
    {
        if (!Applies(user, thread, enabledTools))
        {
            return systemPrompt;
        }
        JObject codeSettings = SharedCodeSettings();
        Workspace workspace = WorkspaceService.ResolveForThread(user, thread);
        bool showPath = IsLocalModel(model) || codeSettings["sendWorkspacePath"]?.Value<bool>() == true;
        bool hasInstructions = workspace is not null && ProjectInstructionsService.HasAny(workspace);
        HashSet<string> offered = OfferedCanonicalTools(enabledTools);
        string preamble = BuildPreamble(codeSettings, UseCompact(window), workspace?.Label, showPath ? workspace?.Root : null, hasInstructions, OsName, ShellName, offered);
        if (thread["projectId"]?.Type == JTokenType.String)
        {
            (JObject project, string error) = ProjectStore.Get(user, thread.Value<string>("projectId"));
            if (error is null && project.Value<long>("revision") == thread.Value<long?>("projectRevision"))
            {
                string members = string.Join(", ", ((JArray)project["members"]).OfType<JObject>().Select(m => $"{m.Value<string>("alias")}: {m.Value<string>("workspaceId")}"));
                preamble += "\nProject workspace IDs: " + members + ". For multiple workspaces, pass the exact workspaceId to every file, command, check, map and git tool; paths are relative to that workspace.";
                if (thread[ProjectWorktrees.Field] is JObject worktrees && worktrees.Count > 0)
                {
                    string isolated = string.Join(", ", worktrees.Properties().Select(p => p.Name));
                    preamble += "\nThis chat uses worktrees for these workspace IDs: " + isolated + ". Other project members remain shared checkouts. Child sessions inherit these worktrees unless started with explicit worktree isolation; coordinate shared edits.";
                }
            }
            else
            {
                preamble += "\nThe project has changed or is unavailable. Ask the user to refresh the project binding before using code tools.";
            }
        }
        return string.IsNullOrEmpty(systemPrompt) ? preamble : $"{systemPrompt}\n\n{preamble}";
    }

    /// <summary>The turn note for this request, or null when the code-mode prompt does not apply.</summary>
    public static string TurnNoteFor(User user, JObject thread, IEnumerable<JObject> enabledTools, string approvalMode, bool unattended = false)
    {
        if (!Applies(user, thread, enabledTools))
        {
            return null;
        }
        bool nudge = SharedCodeSettings()["verifyNudge"]?.Value<bool>() != false;
        HashSet<string> offered = OfferedCanonicalTools(enabledTools);
        return BuildTurnNote(approvalMode, nudge && LastTurnUnverified(ThreadStorageService.GetActivePath(thread)), unattended, offered);
    }
}
