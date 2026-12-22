namespace Hartsy.Extensions.LLMAssistant;

/// <summary>Built-in instruction IDs used across the extension.</summary>
public static class InstructionIds
{
    /// <summary>Default chat instruction id.</summary>
    public const string Chat = "chat";
    /// <summary>Vision (image-analysis) instruction id.</summary>
    public const string Vision = "vision";
    /// <summary>Image-captioning instruction id.</summary>
    public const string Caption = "caption";
    /// <summary>Prompt-enhancement instruction id.</summary>
    public const string Prompt = "prompt";
    /// <summary>Random-prompt-generation instruction id.</summary>
    public const string RandomPrompt = "randomprompt";
    /// <summary>Video-prompt-enhancement instruction id. Like <see cref="Prompt"/>, but for text-to-video prompts (motion, camera, pacing).</summary>
    public const string VideoPrompt = "video-prompt";
    /// <summary>Instruction-generation (meta) instruction id.</summary>
    public const string InstructionGen = "instructiongen";
    /// <summary>Short, glanceable single-paragraph replies tuned for the floating Companion overlay
    /// (Clippy-style helper). Used when a Companion message is sent; falls back to <see cref="Chat"/>
    /// if an assistant has not defined its own companion text.</summary>
    public const string Companion = "companion";

    /// <summary>All built-in instruction IDs in display order.</summary>
    public static readonly string[] All = [Chat, Vision, Caption, Prompt, RandomPrompt, InstructionGen, Companion, VideoPrompt];
}

/// <summary>Feature mapping keys that bind UI features to instruction IDs.</summary>
public static class FeatureKeys
{
    /// <summary>Feature key for the "enhance prompt" T2I tag.</summary>
    public const string EnhancePrompt = "enhance-prompt";
    /// <summary>Feature key for the "magic vision" T2I tag.</summary>
    public const string MagicVision = "magic-vision";
    /// <summary>Feature key for chat mode.</summary>
    public const string ChatMode = "chat-mode";
    /// <summary>Feature key for vision mode.</summary>
    public const string VisionMode = "vision-mode";
    /// <summary>Feature key for prompt mode.</summary>
    public const string PromptMode = "prompt-mode";
    /// <summary>Feature key for random-prompt generation.</summary>
    public const string RandomPrompt = "random-prompt";
    /// <summary>Feature key for instruction generation.</summary>
    public const string GenerateInstruction = "generate-instruction";
    /// <summary>Feature key for the Companion overlay.</summary>
    public const string CompanionMode = "companion-mode";
}

/// <summary>Message role identifiers.</summary>
public static class Roles
{
    /// <summary>The end user's role.</summary>
    public const string User = "user";
    /// <summary>The LLM's role.</summary>
    public const string Assistant = "assistant";
    /// <summary>The system/instruction role.</summary>
    public const string System = "system";
}

/// <summary>Thread modes: an ordinary chat, or a coding session in a workspace. See HARNESS-ROADMAP.md.</summary>
public static class ThreadModes
{
    /// <summary>The ordinary chat workspace. Threads saved without a mode are this.</summary>
    public const string Chat = "chat";
    /// <summary>Coding sessions: the chat works in a workspace, brings the code tools and shows the workspace panel (see <see cref="Services.CodeModeService"/>).</summary>
    public const string Code = "code";

    /// <summary>Whether <paramref name="mode"/> is a known thread mode.</summary>
    public static bool IsValid(string mode) => mode is Chat or Code;
}

/// <summary>Reserved: how tool calls are gated in code mode. Not enforced yet. See HARNESS-ROADMAP.md.</summary>
public static class ApprovalModes
{
    /// <summary>Reads run freely; writes, edits and shell commands ask first.</summary>
    public const string Ask = "ask";
    /// <summary>Everything inside the workspace runs without asking.</summary>
    public const string Auto = "auto";
    /// <summary>Read-only tools only, until the user accepts a plan.</summary>
    public const string Plan = "plan";
}

/// <summary>Assistant-related constants.</summary>
public static class AssistantConstants
{
    /// <summary>ID of the built-in default assistant.</summary>
    public const string DefaultId = "default";
}

/// <summary>Tool-calling related constants.</summary>
public static class ToolConstants
{
    /// <summary>Longest tool result replayed to the model from saved history; a longer one is cut with a marker.</summary>
    public const int MaxReplayedToolResultChars = 4000;

    /// <summary>Longest exact result text (<see cref="Services.ToolTurnRunner.ToolResultTextKey"/>) replayed to the model from saved
    /// history. Bigger than <see cref="MaxReplayedToolResultChars"/> because the text is what the model already read and replaying it
    /// verbatim keeps the engine's held conversation a reusable prefix; the cap only bounds the worst case (a huge code_read or shell
    /// output replayed on every later turn), which truncation cuts with the same marker.</summary>
    public const int MaxReplayedResultTextChars = 32_000;

    /// <summary>Handler type: built-in C# ToolHandler implementation.</summary>
    public const string HandlerBuiltIn = "builtin";

    /// <summary>The handler id of every tool an MCP server offers (one handler serves them all; the tool's definition says which).</summary>
    public const string Mcp = "mcp";

    /// <summary>ID of the built-in image-generation tool.</summary>
    public const string GenerateImage = "generate_image";
    /// <summary>ID of the built-in T2I-preset-creation tool.</summary>
    public const string CreateImagePreset = "create_image_preset";
    /// <summary>ID of the built-in image-captioning tool.</summary>
    public const string CaptionImage = "caption_image";
    /// <summary>ID of the built-in tool that fuses multiple image descriptions.</summary>
    public const string FuseImageDescriptions = "fuse_image_descriptions";
    /// <summary>ID of the built-in batch folder-captioning tool.</summary>
    public const string BatchCaptionFolder = "batch_caption_folder";
    /// <summary>ID of the built-in web-search tool.</summary>
    public const string WebSearch = "web_search";
    /// <summary>ID of the built-in sandboxed file-read tool.</summary>
    public const string FileRead = "file_read";
    /// <summary>ID of the built-in tool that lists the folders the file-read tool can reach.</summary>
    public const string FileList = "file_list";
    /// <summary>ID of the built-in sandboxed file-write tool.</summary>
    public const string FileWrite = "file_write";
    /// <summary>ID of the built-in outbound HTTP request tool.</summary>
    public const string HttpRequest = "http_request";
    /// <summary>ID of the built-in shell-execution tool.</summary>
    public const string ShellExec = "shell_exec";
    /// <summary>ID of the built-in memory-write tool.</summary>
    public const string MemoryWrite = "memory_write";
    /// <summary>ID of the built-in memory-read tool.</summary>
    public const string MemoryRead = "memory_read";
    /// <summary>ID of the built-in SwarmUI docs lookup tool.</summary>
    public const string SwarmDocs = "swarm_docs";

    /// <summary>IDs of the read-only image catalog tools: they list the installed image models and LoRAs, the wildcards and the user's presets, so a model can choose what to give <c>generate_image</c>.</summary>
    public const string ListImageModels = "list_image_models", ListLoras = "list_loras", ListWildcards = "list_wildcards", ListPresets = "list_presets";

    /// <summary>All the image catalog tool IDs (each is its own handler id).</summary>
    public static readonly string[] ImageCatalogIds = [ListImageModels, ListLoras, ListWildcards, ListPresets];

    /// <summary>ID of the voice-satellite LED-show tool. Executed by the device, not the server.</summary>
    public const string SetLedProfile = "set_led_profile";
    /// <summary>ID of the voice-satellite volume tool. Executed by the device, not the server.</summary>
    public const string SetVolume = "set_volume";
    /// <summary>ID of the voice-satellite microphone-mute tool. Executed by the device, not the server.</summary>
    public const string MuteMic = "mute_mic";

    /// <summary>ID of the tool that loads a skill. Like the code tools it is not in <see cref="BuiltInIds"/>: a chat is given it whenever the user has a skill the model may
    /// load (see <see cref="Services.PromptAssets.PromptAssetService.WithSkillTool"/>), rather than each assistant listing it.</summary>
    public const string Skill = "skill";

    /// <summary>ID of the read-only tool that searches the part of a chat a summary stands in for (see <see cref="Services.Compaction.HistoryRecall"/>). Like the skill tool it is not
    /// in <see cref="BuiltInIds"/>: a chat is given it once it has a summary (see <see cref="Tools.BuiltIn.RecallHistoryTool.WithRecallTool"/>).</summary>
    public const string RecallHistory = "recall_history";

    /// <summary>IDs of the code tools: they work in a chat's workspace, are off by default and need <c>llm_code_mode</c>. They are not in
    /// <see cref="BuiltInIds"/>, so no assistant has them until someone switches them on.</summary>
    public const string CodeRead = "code_read", CodeWrite = "code_write", CodeEdit = "code_edit", CodeGlob = "code_glob", CodeGrep = "code_grep", CodeBash = "code_bash", CodeTodo = "code_todo",
        CodeCheck = "code_check", CodeGit = "code_git", CodeMap = "code_map";

    /// <summary>All the code tool IDs (each is its own handler id).</summary>
    public static readonly string[] CodeIds = [CodeRead, CodeWrite, CodeEdit, CodeGlob, CodeGrep, CodeBash, CodeTodo, CodeCheck, CodeGit, CodeMap];

    /// <summary>IDs of the session tools: they let an assistant start chats of its own and direct them (see <see cref="Services.Sessions.SessionManager"/>). Like the code tools they are
    /// not in <see cref="BuiltInIds"/> and are off by default; an assistant lists the ones it may use, and each needs <c>llm_tool_sessions</c>.</summary>
    public const string SessionStart = "session_start", SessionSend = "session_send", SessionList = "session_list", SessionRead = "session_read", SessionWait = "session_wait", SessionStop = "session_stop", SessionArchive = "session_archive";

    /// <summary>All the session tool IDs (each is its own handler id).</summary>
    public static readonly string[] SessionIds = [SessionStart, SessionSend, SessionList, SessionRead, SessionWait, SessionStop, SessionArchive];

    /// <summary>IDs of the schedule tools: they let an assistant make runs that happen later, on a timetable, with no one watching (see <see cref="Services.Schedules.ScheduleService"/>). Like the session
    /// tools they are off by default; a schedule the assistant makes starts switched off until the user turns it on. A scheduled run never has them.</summary>
    public const string ScheduleCreate = "schedule_create", ScheduleList = "schedule_list", ScheduleCancel = "schedule_cancel";

    /// <summary>All the schedule tool IDs (each is its own handler id).</summary>
    public static readonly string[] ScheduleIds = [ScheduleCreate, ScheduleList, ScheduleCancel];

    /// <summary>Opt-in chat tools for tasks. They share the schedule tools' permissions and never run in sessions.</summary>
    public const string TaskCreate = "task_create", TaskUpdate = "task_update", TaskList = "task_list", TaskGet = "task_get", TaskPause = "task_pause",
        TaskResume = "task_resume", TaskRun = "task_run", TaskCancel = "task_cancel", TaskHistory = "task_history", TaskState = "task_state";

    /// <summary>All task tool IDs, each its own handler ID.</summary>
    public static readonly string[] TaskIds = [TaskCreate, TaskUpdate, TaskList, TaskGet, TaskPause, TaskResume, TaskRun, TaskCancel, TaskHistory, TaskState];

    /// <summary>ID of the tool that searches the user's knowledge library (documents they added). Off by default; it needs <c>llm_tool_knowledge</c> and <c>llm_knowledge</c>.</summary>
    public const string SearchKnowledge = "search_knowledge";

    /// <summary>All built-in tool IDs.
    public static readonly string[] BuiltInIds = [GenerateImage, CreateImagePreset, CaptionImage, FuseImageDescriptions, BatchCaptionFolder, WebSearch, FileRead, FileList, FileWrite, HttpRequest, ShellExec, MemoryWrite, MemoryRead, SwarmDocs, ListImageModels, ListLoras, ListWildcards, ListPresets, SetLedProfile, SetVolume, MuteMic];
}
