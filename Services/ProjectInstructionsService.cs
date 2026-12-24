using System.IO;
using System.Text;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Adds a workspace's own instructions file to the system prompt of a chat that can use the code tools, so the model follows the project's
/// conventions without being told each time. The file is <c>AGENTS.md</c>, or <c>CLAUDE.md</c> when there is none. The text is cut to a fixed size and
/// has its line endings normalized, so the prompt is the same text every turn until the file changes, which keeps a local model's prompt cache valid.
/// <para>Only workspaces a user may use are read (their own, or a folder an admin allowed), and only for a chat that has a code tool switched on, so an
/// ordinary chat never takes in a workspace file. The files that can speak here are the ones in the user's own workspaces and the admin's allowed folders. Skills and commands kept in a
/// workspace are held to a stricter rule (the user must trust the workspace first, see <see cref="PromptAssets.PromptAssetService"/>); this file's behaviour is unchanged.</para></summary>
public static class ProjectInstructionsService
{
    /// <summary>The file names tried, in order.</summary>
    public static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>The most characters taken from the file.</summary>
    public const int MaxChars = 16_000;

    /// <summary>Maximum additional prompt characters across every workspace in a project.</summary>
    public const int MaxProjectChars = 16_000;

    /// <summary>Maximum project guidance for a compact model context.</summary>
    public const int MaxCompactProjectChars = 6_000;

    /// <summary>Maximum instruction characters taken from one project workspace, before the shared project cap.</summary>
    public const int MaxProjectMemberChars = 3_000;

    /// <summary>The largest file looked at.</summary>
    public const long MaxFileBytes = 256 * 1024;

    /// <summary>A second instructions file the user keeps beside a project's own, read after it. It lets a workspace that is a real checkout (with an AGENTS.md
    /// that belongs to the project) carry extra guidance without editing the project's file. It follows the <c>.llma/</c> folder convention of workspace skills.</summary>
    public const string LocalFileName = ".llma/AGENTS.local.md";

    /// <summary>The text of the workspace's instructions, ready to add to a prompt, or null when it has none: the project's file (<c>AGENTS.md</c>, else
    /// <c>CLAUDE.md</c>), then <see cref="LocalFileName"/>. Each file is held to the same limits on its own (<see cref="MaxFileBytes"/>, <see cref="MaxChars"/>),
    /// so a long project file never crowds out the local one.</summary>
    public static string Read(Workspace workspace)
    {
        List<string> sections = [];
        foreach ((string name, string text) in ReadParts(workspace))
        {
            sections.Add(name == LocalFileName
                ? $"# Local project instructions ({name} in the workspace)\n\n{text}"
                : $"# Project instructions ({name} in the workspace)\n\n{text}");
        }
        return sections.Count == 0 ? null : string.Join("\n\n", sections);
    }

    /// <summary>Uses the same parser for single workspaces and member-scoped guidance.</summary>
    private static List<(string Name, string Text)> ReadParts(Workspace workspace)
    {
        List<(string Name, string Text)> sections = [];
        foreach (string name in FileNames)
        {
            string text = ReadOne(workspace, name);
            if (text is not null)
            {
                sections.Add((name, text));
                break;
            }
        }
        string local = ReadOne(workspace, LocalFileName);
        if (local is not null)
        {
            sections.Add((LocalFileName, local));
        }
        return sections;
    }

    /// <summary>Whether <see cref="Read"/> would find any instructions for the workspace, decided from the files alone (no text is read). A file that is
    /// only whitespace counts here, where <see cref="Read"/> would find none; that is the one difference.</summary>
    public static bool HasAny(Workspace workspace)
        => FileNames.Any(name => HasFile(workspace, name)) || HasFile(workspace, LocalFileName);

    /// <summary>Whether <paramref name="relativePath"/> is a file inside the workspace that <see cref="ReadOne"/> would open (not empty, not too large).</summary>
    private static bool HasFile(Workspace workspace, string relativePath)
    {
        if (!PathSandbox.TryResolve(workspace.Root, relativePath, out string full, out _) || !File.Exists(full))
        {
            return false;
        }
        long length = new FileInfo(full).Length;
        return length is > 0 and <= MaxFileBytes;
    }

    /// <summary>One instructions file's text, trimmed, with its line endings normalized and cut to <see cref="MaxChars"/>; null when it is missing, empty,
    /// too large or outside the workspace.</summary>
    private static string ReadOne(Workspace workspace, string relativePath)
    {
        if (!PathSandbox.TryResolve(workspace.Root, relativePath, out string full, out _) || !File.Exists(full))
        {
            return null;
        }
        FileInfo info = new(full);
        if (info.Length is 0 or > MaxFileBytes)
        {
            return null;
        }
        string text = File.ReadAllText(full, Encoding.UTF8).Replace("\r\n", "\n").Trim();
        if (text.Length == 0)
        {
            return null;
        }
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars] + "\n[The rest of the file was left out.]";
        }
        return text;
    }

    /// <summary>Whether any of the tools a chat is given is a code tool.</summary>
    public static bool HasCodeTool(IEnumerable<JObject> enabledTools)
        => enabledTools.Any(tool => ToolConstants.CodeIds.Contains(tool["handlerId"]?.ToString() ?? "")
            || ToolRegistryService.GetHandler(tool["handlerId"]?.ToString()) is CodeToolBase);

    /// <summary>The system prompt with the workspace's instructions added after it, when this chat has a code tool and the user holds <c>llm_code_mode</c>.
    /// Otherwise the prompt is returned as it is.</summary>
    public static string Append(string systemPrompt, User user, JObject thread, IEnumerable<JObject> enabledTools, int window = 0, string expectedScope = null)
    {
        if (user is null || !user.HasPermission(WebAPI.LLMAssistantAPI.PermCodeMode) || !HasCodeTool(enabledTools))
        {
            return systemPrompt;
        }
        if (thread?.Value<string>("mode") == "chat")
        {
            if (string.IsNullOrEmpty(expectedScope) || thread.Value<string>("scopeToken") != expectedScope || !WorkspaceScope.IsChatCodeScopeCurrent(user, thread)) return systemPrompt;
            if (thread["projectId"] is { Type: not JTokenType.Null })
            {
                JObject projectChat = (JObject)thread.DeepClone();
                projectChat["mode"] = "code";
                string scoped = ReadProject(user, projectChat, window);
                return scoped is null ? systemPrompt : $"{systemPrompt}\n\n{scoped}";
            }
        }
        if (thread?["projectId"] is { Type: not JTokenType.Null })
        {
            string projectInstructions = ReadProject(user, thread, window);
            return projectInstructions is null ? systemPrompt : $"{systemPrompt}\n\n{projectInstructions}";
        }
        Workspace workspace = WorkspaceService.Resolve(user, thread?["workspace"]?.ToString());
        string instructions = workspace is null ? null : Read(workspace);
        return instructions is null ? systemPrompt : $"{systemPrompt}\n\n{instructions}";
    }

    /// <summary>Reads each currently authorized member's own files, labeling each section with its exact workspace ID and bounding the total context.</summary>
    internal static string ReadProject(User user, JObject thread, int window = 0)
    {
        if (user is null || !user.MayCreateSessions || !user.HasPermission(WebAPI.LLMAssistantAPI.PermCodeMode)
            || thread?.Value<string>("mode") != "code" || thread["projectId"]?.Type != JTokenType.String
            || thread["projectRevision"]?.Type != JTokenType.Integer || !long.TryParse(thread["projectRevision"].ToString(), out long revision)
            || revision < 1 || string.IsNullOrEmpty(thread.Value<string>("scopeToken"))) return null;
        string threadId = thread.Value<string>("id");
        using IDisposable lease = string.IsNullOrEmpty(threadId) ? WorkspaceOperationCoordinator.TryBeginRootRead()
            : WorkspaceOperationCoordinator.TryBegin(user, threadId, thread.Value<string>("workspace") ?? "", out _, requireCodeExpectation: true, expectedScope: thread.Value<string>("scopeToken"));
        if (lease is null) return null;
        string scope = WorkspaceScope.Compute(user, thread);
        if (scope is null || scope != thread.Value<string>("scopeToken") || WorkspaceService.ResolveForThread(user, thread) is null) return null;
        string projectId = thread.Value<string>("projectId");
        (JObject project, string error) = ProjectStore.Get(user, projectId);
        if (error is not null || project.Value<long>("revision") != revision) return null;
        JArray members = (JArray)project["members"];
        if (members.Count == 0) return null;
        // Reserve room for every member's label and truncation notices, including 16 maximum-length IDs and aliases.
        int budget = CodeModePromptService.UseCompact(window) ? MaxCompactProjectChars : MaxProjectChars;
        int perMember = Math.Min(MaxProjectMemberChars, (budget - 4_000) / members.Count);
        StringBuilder result = new("Project instructions below apply only to the workspace ID named in each section. Follow the matching section when using that workspace; do not apply one member's instructions to another.\n");
        foreach (JObject member in members.OfType<JObject>())
        {
            string id = member.Value<string>("workspaceId"), alias = member.Value<string>("alias");
            (Workspace workspace, string memberError) = ProjectStore.ResolveMember(user, projectId, id, revision);
            if (workspace is null)
            {
                result.Append("\nWorkspace ").Append(alias).Append(" (").Append(id).Append("): unavailable; ask the user to repair access before working there.\n");
                continue;
            }
            List<(string Name, string Text)> sections;
            try { sections = ReadParts(workspace); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Append("\nWorkspace ").Append(alias).Append(" (").Append(id).Append("): instructions could not be read.\n");
                continue;
            }
            if (sections.Count == 0) continue;
            result.Append("\n## Instructions for workspace ").Append(alias).Append(" (workspaceId: ").Append(id).Append(")\n");
            // Keep room for both the project's own file and its local supplement: one long file cannot hide the other.
            int perFile = perMember / sections.Count;
            foreach ((string name, string text) in sections)
            {
                result.Append(name).Append(":\n");
                if (text.Length > perFile) result.Append(text.AsSpan(0, perFile)).Append("\n[truncated]\n");
                else result.Append(text).Append('\n');
            }
        }
        // Keep a hard bound even if a future schema expands the permitted identifiers.
        return result.Length <= budget ? result.ToString() : result.ToString(0, budget);
    }
}
