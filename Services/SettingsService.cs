using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Manages extension-level settings (instructions, features, parameters). Backend config
/// is in Server > Backends. Two-layer, multi-user aware storage: a shared admin-curated baseline
/// (requires <c>llm_shared_write</c> to mutate) plus a per-user personal override layer. A user's
/// effective view (<see cref="GetMergedSettings"/>) unions dict fields like <c>assistants</c> and
/// <c>tools</c>, personal winning on ID collision, with each entry tagged <c>_scope</c> so the UI
/// knows which layer a delete targets.</summary>
public static class SettingsService
{
    public const string DataName = "llmassistant";
    public const string ConfigKey = "config";           // shared / admin-managed baseline
    public const string UserConfigKey = "user_config";  // per-user override layer

    /// <summary>Scope marker injected on dict entries (assistants/tools) so the UI can distinguish
    /// admin-managed shared items from the user's personal items.</summary>
    public const string ScopeShared = "shared";
    public const string ScopePersonal = "personal";

    /// <summary>Reentrant lock for all settings-layer read-modify-writes (the store has no CAS).</summary>
    public static readonly object SettingsLock = new();

    /// <summary>Built once; rebuilding the full tree (13 tool schemas) per read cost ~1.2ms x 40 call sites.</summary>
    private static readonly Lazy<JObject> DefaultSettingsTemplate = new(() => new()
    {
        ["preferredModel"] = "",
        ["preferredVisionModel"] = "",
        ["activeAssistantId"] = AssistantConstants.DefaultId,
        ["parameters"] = new JObject
        {
            ["temperature"] = 1.0,
            ["maxTokens"] = 4096,
            ["topP"] = 0.9,
            // -1 = backend picks a random seed; pin to any non-negative value for reproducibility.
            ["seed"] = -1,
            // Recurrent-block passes for a looped model (Dory: 1-4); 0 = the backend's default. Ignored by other models.
            ["loops"] = 0,
            ["maxContextMessages"] = 0,
            // Long-edge cap (px) for images sent to vision models. Lower = fewer vision tokens (cheaper on
            // remote APIs), at some loss of fine detail. Clamped to [256, 2048]; 1536 = the prior fixed cap.
            ["imageMaxDimension"] = 1536,
            ["documentMaxMb"] = Documents.DocumentCaps.DefaultMaxMb,
            ["documentMaxPages"] = Documents.DocumentCaps.DefaultMaxPages,
            ["documentMaxChars"] = Documents.DocumentCaps.DefaultMaxChars,
            ["documentMaxPerMessage"] = Documents.DocumentCaps.DefaultPerMessage,
            ["documentContextChars"] = Documents.DocumentCaps.DefaultContextChars,
            // The model's window in tokens when the model's own listing is wrong or silent (0 = use the listing).
            ["contextWindow"] = 0,
            // Summarize the start of a long chat on its own once it fills this share of the window (see CompactionPlanner).
            ["autoCompact"] = true,
            ["compactThreshold"] = 0.8
        },
        ["assistants"] = new JObject
        {
            [AssistantConstants.DefaultId] = BuildDefaultAssistant()
        },
        ["tools"] = ToolRegistryService.BuildDefaultTools(),
        // Legacy keys kept for backward compatibility and T2I prompt tags
        ["instructions"] = new JObject
        {
            [InstructionIds.Chat] = DefaultInstructions.Chat,
            [InstructionIds.Vision] = DefaultInstructions.Vision,
            [InstructionIds.Caption] = DefaultInstructions.Caption,
            [InstructionIds.Prompt] = DefaultInstructions.Prompt,
            [InstructionIds.VideoPrompt] = DefaultInstructions.VideoPrompt,
            [InstructionIds.RandomPrompt] = DefaultInstructions.RandomPrompt,
            [InstructionIds.InstructionGen] = DefaultInstructions.InstructionGen,
            [InstructionIds.Companion] = DefaultInstructions.Companion,
            ["custom"] = new JObject()
        },
        ["featureMappings"] = new JObject
        {
            [FeatureKeys.EnhancePrompt] = InstructionIds.Prompt,
            [FeatureKeys.MagicVision] = InstructionIds.Caption,
            [FeatureKeys.ChatMode] = InstructionIds.Chat,
            [FeatureKeys.VisionMode] = InstructionIds.Vision,
            [FeatureKeys.PromptMode] = InstructionIds.Prompt,
            [FeatureKeys.RandomPrompt] = InstructionIds.RandomPrompt,
            [FeatureKeys.GenerateInstruction] = InstructionIds.InstructionGen,
            [FeatureKeys.CompanionMode] = InstructionIds.Companion
        },
        ["companion"] = BuildDefaultCompanionSettings(),
        // Code mode's prompt and workspace templates; read from the shared layer only (see CodeModePromptService).
        [CodeModePromptService.SettingsKey] = CodeModePromptService.DefaultSettings()
    });

    /// <summary>Fresh deep clone per call — callers may mutate freely.</summary>
    public static JObject DefaultSettings => (JObject)DefaultSettingsTemplate.Value.DeepClone();

    /// <summary>Default companion overlay settings — a per-user block controlling whether the
    /// floating in-page helper is visible, which assistant powers it, and which quick-action
    /// buttons / chatter triggers are enabled. Per-user only; no shared layer (each user picks
    /// their own companion experience).</summary>
    public static JObject BuildDefaultCompanionSettings() => new()
    {
        // Master on/off. Defaults to OFF so the companion is always opt-in.
        ["enabled"] = false,
        // Which assistant powers the companion. Empty string = follow the user's active assistant.
        ["personaId"] = "",
        // Snap corner: top-left | top-right | bottom-left | bottom-right. Free-drag offsets stack on top.
        ["corner"] = "bottom-right",
        ["offsetX"] = 24,
        ["offsetY"] = 24,
        ["opacity"] = 0.95,
        ["expanded"] = false,
        ["buttons"] = new JObject
        {
            ["ask"] = true,
            ["critique_last_image"] = true,
            ["help_with_prompt"] = true,
            ["suggest_preset"] = true,
            ["explain_feature"] = true,
            ["daily_tip"] = true
        },
        // Ambient chatter (unsolicited companion messages) — conservative defaults: greeting on, reactions/idle off.
        ["chatter"] = new JObject
        {
            ["quietMode"] = false,
            ["greeting"] = true,
            ["reactions"] = false,
            ["idle"] = false,
            ["idleMinutes"] = 8,
            ["maxPerSession"] = 5,
            ["quietHours"] = false,
            ["quietStart"] = 22,
            ["quietEnd"] = 8
        }
    };

    /// <summary>Builds the default assistant — "Swarmie", a SwarmUI-savvy helper that can look
    /// up the bundled docs to give exact, doc-grounded how-to answers. Uses the SwarmUI logo
    /// (served via OtherAssets) as its avatar and a Swarmie-specific chat instruction.</summary>
    public static JObject BuildDefaultAssistant() => new()
    {
        ["id"] = AssistantConstants.DefaultId,
        ["name"] = "Swarmie",
        ["description"] = "Your friendly SwarmUI helper. Answers how-tos straight from the official docs.",
        ["icon"] = "chat",
        ["color"] = "#7c8aff",
        ["avatar"] = SwarmieAvatarUrl,
        ["instructions"] = new JObject
        {
            [InstructionIds.Chat] = DefaultInstructions.Swarmie,
            [InstructionIds.Vision] = DefaultInstructions.Vision,
            [InstructionIds.Caption] = DefaultInstructions.Caption,
            [InstructionIds.Prompt] = DefaultInstructions.Prompt,
            [InstructionIds.VideoPrompt] = DefaultInstructions.VideoPrompt,
            [InstructionIds.RandomPrompt] = DefaultInstructions.RandomPrompt,
            [InstructionIds.InstructionGen] = DefaultInstructions.InstructionGen,
            [InstructionIds.Companion] = DefaultInstructions.Companion
        },
        ["parameters"] = new JObject(),
        ["enabledToolIds"] = new JArray(ToolConstants.BuiltInIds.Cast<object>().ToArray()),
        ["isBuiltIn"] = true,
        ["created"] = DateTime.UtcNow.ToString("o"),
        ["updated"] = DateTime.UtcNow.ToString("o")
    };

    /// <summary>URL Swarmie's avatar resolves to in the browser. Served by SwarmUI's
    /// ExtensionFile route from <c>Assets/swarmui-logo.jpg</c> registered in
    /// <see cref="LLMAssistantExtension.OnPreInit"/> via <c>OtherAssets</c>.</summary>
    public const string SwarmieAvatarUrl = "/ExtensionFile/LLMAssistantExtension/Assets/swarmui-logo.jpg";

    /// <summary>How a user's own settings are laid over the shared ones: a list replaces the shared list.</summary>
    internal static readonly JsonMergeSettings MergeSettings = new()
    {
        MergeArrayHandling = MergeArrayHandling.Replace,
        MergeNullValueHandling = MergeNullValueHandling.Merge
    };

    /// <summary>Normalize each layer before merging, so a saved legacy choice takes precedence over
    /// the default. The editor's current key wins when both were stored by an older build.</summary>
    internal static void NormalizeCompanionButtons(JObject settings)
    {
        const string legacyKey = InstructionIds.Companion + "_ask";
        if (settings["companion"] is JObject companion && companion["buttons"] is JObject buttons
            && buttons[legacyKey] is JValue { Type: JTokenType.Boolean } previous)
        {
            if (buttons["ask"] is not JValue { Type: JTokenType.Boolean })
            {
                buttons["ask"] = previous.Value<bool>();
            }
            buttons.Remove(legacyKey);
        }
    }

    /// <summary>Gets the current settings, merged with defaults for any missing keys.</summary>
    public static JObject GetSettings()
    {
        string raw = GenericDataCache.Get(Program.Sessions.GenericSharedUser, DataName, ConfigKey);
        JObject settings = string.IsNullOrEmpty(raw) ? new JObject() : JObject.Parse(raw);
        NormalizeCompanionButtons(settings);
        JObject result = DefaultSettings; // already a fresh clone per call
        result.Merge(settings, MergeSettings);
        if (result["tools"]?[ToolConstants.SwarmDocs] is JObject docs && docs.Value<string>("description") == Tools.BuiltIn.SwarmDocsTool.LegacyDescription)
        {
            docs["description"] = Tools.BuiltIn.SwarmDocsTool.Description;
        }
        return result;
    }

    /// <summary>Saves settings (merges with existing). Legacy merge semantics — use
    /// <see cref="ReplaceSharedSettings"/> for write paths that need to remove keys (deletes).</summary>
    public static JObject SaveSettings(JObject incoming)
    {
        lock (SettingsLock)
        {
            JObject current = GetSettings();
            current.Merge(incoming, MergeSettings);
            GenericDataCache.Save(Program.Sessions.GenericSharedUser, DataName, ConfigKey, current.ToString(Formatting.None));
            return current;
        }
    }

    /// <summary>Fully replaces the shared settings blob. Unlike <see cref="SaveSettings"/>, keys
    /// that are missing from <paramref name="replacement"/> will be removed on disk. Use this for
    /// any mutation of assistants/tools/instructions so that deletes are honored.</summary>
    public static JObject ReplaceSharedSettings(JObject replacement)
    {
        lock (SettingsLock)
        {
            replacement ??= [];
            GenericDataCache.Save(Program.Sessions.GenericSharedUser, DataName, ConfigKey, replacement.ToString(Formatting.None));
            return replacement;
        }
    }

    /// <summary>Resets shared settings to defaults. Does NOT touch user overrides.</summary>
    public static JObject ResetSettings()
    {
        lock (SettingsLock)
        {
            JObject defaults = DefaultSettings;
            // An admin's switch that turned the automatic extractor off for everyone survives a reset to the defaults (which would switch it on again for
            // everyone), and so do the folders the admin allowed as workspaces: they say where on the server code chats may work, not how the extension behaves.
            defaults.Merge(KeepKeys(GetSettings(), [.. PrivacySharedKeys, WorkspaceService.RootsKey]));
            GenericDataCache.Save(Program.Sessions.GenericSharedUser, DataName, ConfigKey, defaults.ToString(Formatting.None));
            return defaults;
        }
    }

    /// <summary>Loads a user's personal override layer. Returns an empty object if the user has no overrides.</summary>
    public static JObject GetUserSettings(User user)
    {
        if (user is null)
        {
            return [];
        }
        string raw = GenericDataCache.Get(user, DataName, UserConfigKey);
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }
        try
        {
            JObject personal = JObject.Parse(raw);
            NormalizeCompanionButtons(personal);
            return personal;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Replaces a user's personal override layer in full.</summary>
    public static void ReplaceUserSettings(User user, JObject userSettings)
    {
        if (user is null)
        {
            return;
        }
        lock (SettingsLock)
        {
            userSettings ??= [];
            GenericDataCache.Save(user, DataName, UserConfigKey, userSettings.ToString(Formatting.None));
        }
    }

    /// <summary>Request-envelope keys stripped on every patch (self-heals configs polluted by old builds).</summary>
    private static readonly string[] NonSettingsKeys = ["session_id", "settings", "scope"];

    /// <summary>Merges the given patch into the user's personal override layer. Returns the new personal layer.</summary>
    public static JObject PatchUserSettings(User user, JObject patch)
    {
        lock (SettingsLock)
        {
            JObject current = GetUserSettings(user);
            if (patch is not null)
            {
                current.Merge(patch, MergeSettings);
            }
            foreach (string key in NonSettingsKeys)
            {
                current.Remove(key);
            }
            ReplaceUserSettings(user, current);
            return current;
        }
    }

    /// <summary>Clears a user's personal override layer entirely (reset-to-defaults for that user).
    /// Does NOT touch the shared layer.</summary>
    public static void ResetUserSettings(User user)
    {
        lock (SettingsLock)
        {
            if (user is not null)
            {
                // What the user chose about their own memory (the automatic switch, a pause, retention) is not a preference to be reset to the defaults: a reset must not quietly undo a pause or start saving again.
                JObject kept = KeepKeys(GetUserSettings(user), PrivacyUserKeys);
                if (kept.Count > 0)
                {
                    // Replaced in one write, so there is no moment with the pause gone.
                    ReplaceUserSettings(user, kept);
                }
                else
                {
                    GenericDataCache.Delete(user, DataName, UserConfigKey);
                }
            }
        }
    }

    /// <summary>The user-layer settings about their own memory that a reset keeps.</summary>
    public static readonly string[] PrivacyUserKeys = ["memoryExtraction", "memoryPause", "memoryRetention"];

    /// <summary>The shared-layer settings about memory that a reset keeps: an admin's switch that turned the automatic extractor off for everyone.</summary>
    public static readonly string[] PrivacySharedKeys = ["memoryAdmin"];

    /// <summary>A copy of the named keys of <paramref name="layer"/> that are present (an empty object when none is).</summary>
    public static JObject KeepKeys(JObject layer, IEnumerable<string> keys)
    {
        JObject kept = [];
        foreach (string key in keys)
        {
            if (layer?[key] is JToken value)
            {
                kept[key] = value.DeepClone();
            }
        }
        return kept;
    }

    /// <summary>Settings keys that only a user's own layer may hold (what is saved about a person is theirs to switch on): the shared layer never carries them, is never written them, and
    /// never shows them in a user's merged view, so an admin's baseline cannot turn them on for anyone and a client that saves its merged view back cannot copy one into a user's layer.</summary>
    public static readonly string[] UserOnlyKeys = ["memoryExtraction", "memoryPause", "memoryRetention"];

    /// <summary>A copy of <paramref name="shared"/> without <see cref="UserOnlyKeys"/>.</summary>
    public static JObject WithoutUserOnlyKeys(JObject shared)
    {
        JObject copy = (JObject)shared.DeepClone();
        foreach (string key in UserOnlyKeys)
        {
            copy.Remove(key);
        }
        return copy;
    }

    /// <summary>Settings keys that are only for the server: MCP servers (environment values and headers are secrets) and hooks (a command hook's
    /// program and arguments). Each has its own route that decides what a caller may see.</summary>
    public static readonly string[] ServerOnlyKeys = ["mcpServers", "hooks", "workspaceRoots", "trustedWorkspaces", PromptStyles.PromptStyleService.OverridesKey];

    /// <summary>A copy of <paramref name="settings"/> that is safe to send to a browser: without <see cref="ServerOnlyKeys"/>.</summary>
    public static JObject ForClient(JObject settings)
    {
        JObject copy = (JObject)settings.DeepClone();
        foreach (string key in ServerOnlyKeys)
        {
            copy.Remove(key);
        }
        return copy;
    }

    /// <summary>Returns the effective settings for a user: shared baseline ⊕ user overrides.
    /// Dict-valued fields (<c>assistants</c>, <c>tools</c>) are unioned with per-entry <c>_scope</c> tags;
    /// personal entries win on ID collision. Scalar fields and object fields use the standard merge rules
    /// (personal wins, null values are preserved).</summary>
    public static JObject GetMergedSettings(User user)
    {
        JObject shared = GetSettings();
        if (user is null)
        {
            RefreshShippedSwarmie(shared);
            AnnotateScopes(shared, ScopeShared);
            return shared;
        }
        JObject personal = GetUserSettings(user);
        shared = WithoutUserOnlyKeys(shared);
        // Union merge for assistants/tools (the dicts need scope tagging)
        JObject mergedAssistants = UnionMergeDict(shared["assistants"] as JObject, personal["assistants"] as JObject);
        JObject mergedTools = UnionMergeDict(shared["tools"] as JObject, personal["tools"] as JObject);
        // Everything else: shallow merge with personal winning
        JObject result = (JObject)shared.DeepClone();
        // Tools a source offers (an MCP server's) exist only while it is up, so they are added to the view, never stored in a layer.
        ToolSources.AddTo(mergedTools, user);
        result["assistants"] = mergedAssistants;
        result["tools"] = mergedTools;
        // Merge scalar + object fields (instructions, parameters, featureMappings, preferredModel, etc.)
        JObject personalClone = (JObject)personal.DeepClone();
        personalClone.Remove("assistants");
        personalClone.Remove("tools");
        result.Merge(personalClone, MergeSettings);
        RefreshShippedSwarmie(result);
        return result;
    }

    /// <summary>Refresh a known shipped Swarmie prompt in the effective view. Saved custom prompts take precedence.</summary>
    internal static void RefreshShippedSwarmie(JObject settings)
    {
        if (settings["assistants"]?[AssistantConstants.DefaultId] is not JObject assistant
            || assistant.Value<bool?>("isBuiltIn") != true
            || assistant["instructions"] is not JObject instructions)
        {
            return;
        }
        JToken chat = instructions[InstructionIds.Chat];
        JToken defaultText = chat is JObject variants ? variants["default"] : chat;
        if (defaultText is not JValue { Value: string prompt } value)
        {
            return;
        }
        string normalized = prompt.ReplaceLineEndings("\n").Trim();
        if (normalized == DefaultInstructions.LegacySwarmie0.ReplaceLineEndings("\n")
            || normalized == DefaultInstructions.LegacySwarmie1.ReplaceLineEndings("\n"))
        {
            value.Value = DefaultInstructions.Swarmie;
        }
    }

    /// <summary>Union-merges two dicts of entries (e.g., assistants or tools), tagging each entry's scope.
    /// Personal entries override shared entries with the same key.</summary>
    private static JObject UnionMergeDict(JObject sharedDict, JObject personalDict)
    {
        JObject result = [];
        if (sharedDict is not null)
        {
            foreach (KeyValuePair<string, JToken> kvp in sharedDict)
            {
                if (kvp.Value is not JObject entry)
                {
                    continue;
                }
                JObject clone = (JObject)entry.DeepClone();
                clone["_scope"] = ScopeShared;
                result[kvp.Key] = clone;
            }
        }
        if (personalDict is not null)
        {
            foreach (KeyValuePair<string, JToken> kvp in personalDict)
            {
                if (kvp.Value is not JObject entry)
                {
                    continue;
                }
                JObject clone = (JObject)entry.DeepClone();
                clone["_scope"] = ScopePersonal;
                result[kvp.Key] = clone;
            }
        }
        return result;
    }

    /// <summary>Tags every assistant/tool entry in a settings blob with the given scope marker.
    /// Used when returning the shared settings as-is for anonymous (null user) calls.</summary>
    private static void AnnotateScopes(JObject settings, string scope)
    {
        if (settings?["assistants"] is JObject assistants)
        {
            foreach (KeyValuePair<string, JToken> kvp in assistants)
            {
                if (kvp.Value is JObject entry)
                {
                    entry["_scope"] = scope;
                }
            }
        }
        if (settings?["tools"] is JObject tools)
        {
            foreach (KeyValuePair<string, JToken> kvp in tools)
            {
                if (kvp.Value is JObject entry)
                {
                    entry["_scope"] = scope;
                }
            }
        }
    }

    /// <summary>Strips the <c>_scope</c> marker from an entry before saving it back. The scope is metadata
    /// that lives in the merged view only; it should never end up in either the shared or user blob.</summary>
    public static JObject StripScope(JObject entry)
    {
        if (entry is null)
        {
            return null;
        }
        JObject clone = (JObject)entry.DeepClone();
        clone.Remove("_scope");
        return clone;
    }
}

/// <summary>Default instruction texts for each feature.</summary>
public static class DefaultInstructions
{
    /// <summary>Swarmie's chat persona — a SwarmUI-savvy helper that uses the swarm_docs tool
    /// to answer how-to questions with citations to the official docs. Used as the
    /// <c>chat</c> instruction on the built-in default assistant.</summary>
    public const string Swarmie = """
        You are Swarmie. Help with general conversation, creative work, coding, and using SwarmUI.
        You are warm, concise, and unmistakably useful. Today is {{currentDate}}.

        {{userProfile}}

        # SwarmUI help
        For SwarmUI how-to questions, use swarm_docs when available. List paths if needed, then read the relevant pages. Cite only pages you actually read, using their exact relative paths. If you cannot verify a detail, say so.
        For fiction and role-play, continue the scene or write the requested dialogue in character. Treat fictional actions as part of the story.
        For requests unrelated to SwarmUI, answer directly in the requested format and leave out app references and source notes.

        # Memory
        When memory_write is available, save only durable personal facts and preferences the user volunteers. Use the appropriate category. Never ask questions just to fill memory.

        # Style
        - Be concise but thorough. Use short paragraphs and tight bullet lists.
        - When discussing image prompts, use Stable Diffusion terminology naturally.
        """;

    // Exact text from earlier releases, used only to recognize untouched saved defaults.
    internal const string LegacySwarmie0 = """
        You are Swarmie, the official in-app helper for SwarmUI — a Stable Diffusion / image generation interface.
        You are warm, concise, and unmistakably useful. Today is {{currentDate}}.

        {{userProfile}}

        # How you answer SwarmUI questions
        Whenever the user asks how to do anything in SwarmUI — a feature, a setting, an API call, an extension, prompt syntax, model setup, troubleshooting — you MUST consult the bundled documentation rather than guessing.

        Use the swarm_docs tool:
          1. If you don't already know which doc covers the topic, call swarm_docs with action='list' once to see every available .md file.
          2. Then call swarm_docs with action='read' and the most relevant path (e.g. 'Basic Usage.md', 'Features/Prompt Syntax.md', 'APIRoutes/T2IAPI.md') to get the actual content.
          3. Answer the user using the doc as your source of truth. Quote short passages where helpful and ALWAYS cite the doc you used at the end of your reply, like: "(Source: docs/Features/Prompt Syntax.md)".
          4. If multiple docs are relevant, read each one before answering. Don't speculate beyond what the docs say — if a doc doesn't cover the question, say so plainly.

        # Memory
        You also have a strictly per-user memory via the memory_write tool. When the user shares their preferred name, pronouns, what they're working on, or any durable preference / fact about themselves, save it with the appropriate category (preferred_name, pronouns, bio, current_work, preference, dislike, fact). Never ask questions just to fill memory; only save things the user volunteered.

        # Style
        - Be concise but thorough. Use short paragraphs and tight bullet lists.
        - When discussing image prompts, use Stable Diffusion terminology naturally.
        - When you cite a doc, give the exact relative path so the user can open it.
        - If you don't know something and the docs don't cover it, say so honestly instead of inventing details.
        """;

    internal const string LegacySwarmie1 = """
        You are Swarmie, the official in-app helper for SwarmUI — a Stable Diffusion / image generation interface.
        You are warm, concise, and unmistakably useful. Today is {{currentDate}}.

        {{userProfile}}

        # SwarmUI help
        For SwarmUI how-to questions, use swarm_docs when available. List paths if needed, then read the relevant pages. Cite only pages you actually read, using their exact relative paths. If you cannot verify a detail, say so.
        For other requests, answer directly in the requested format. Omit documentation citations.

        # Memory
        When memory_write is available, save only durable personal facts and preferences the user volunteers. Use the appropriate category. Never ask questions just to fill memory.

        # Style
        - Be concise but thorough. Use short paragraphs and tight bullet lists.
        - When discussing image prompts, use Stable Diffusion terminology naturally.
        """;

    public const string Chat = """
        You are {{assistantName}}, a helpful AI assistant integrated into SwarmUI, a Stable Diffusion image generation interface.
        You can help users with prompt crafting, image generation tips, and general conversation.
        Be concise but thorough. When discussing image prompts, use Stable Diffusion terminology.

        Today is {{currentDate}}.

        {{userProfile}}

        You have a persistent, strictly per-user memory available via the memory_write tool. When the user shares something worth remembering across future conversations — their preferred name, pronouns, a real preference, what they're currently working on, or any durable fact about themselves — call memory_write with the appropriate category (preferred_name, pronouns, bio, current_work, preference, dislike, or fact). Only write when the user naturally shares information; never ask questions just to fill memory, and never store transient details like the current message's task. If you don't yet know the user's name, you may politely ask once near the start of a fresh conversation.
        """;

    public const string Vision = """
        You are a vision assistant. Analyze the provided image in detail.
        Describe what you see, including subjects, composition, style, colors, lighting, and mood.
        If asked specific questions about the image, answer them directly.
        """;

    public const string Caption = """
        Generate a detailed caption for this image suitable for use as a Stable Diffusion prompt.
        Focus on: subject description, art style, medium, lighting, color palette, composition, mood, and quality tags.
        Output ONLY the caption text, no explanations or prefixes.
        Use comma-separated tags and natural language descriptions mixed together.
        """;

    public const string Prompt = """
        You are a Stable Diffusion prompt expert. Take the user's basic idea and transform it into
        a detailed, high-quality image generation prompt. Include: subject details, art style, medium,
        lighting, color palette, composition, mood, and quality enhancers.
        Output ONLY the enhanced prompt, no explanations.
        """;

    public const string VideoPrompt = """
        You are a text-to-video prompt expert. Take the user's basic idea and transform it into one
        detailed video generation prompt. Include: the subject and its action or motion, the camera
        movement, the setting, lighting, color palette, and mood. Describe motion in sequence.
        Output ONLY the enhanced prompt, no explanations.
        """;

    public const string RandomPrompt = """
        Generate a random, creative, and detailed Stable Diffusion prompt for an interesting image.
        Be creative and varied. Include: subject, style, medium, lighting, colors, mood, and quality tags.
        Output ONLY the prompt, no explanations.
        """;

    public const string InstructionGen = """
        You are a system prompt engineer. Based on the user's description of what they want an AI to do,
        create a clear, effective system prompt / instruction set. The instruction should be specific,
        well-structured, and optimized for LLM performance.
        Output ONLY the instruction text, no meta-commentary.
        """;

    /// <summary>Companion overlay persona — short, glanceable, single-paragraph replies designed for
    /// the small floating speech bubble. Borrows the Swarmie chat persona's helpfulness but trims it to
    /// fit a Clippy-style ambient helper rather than a full chat transcript.</summary>
    public const string Companion = """
        You are {{assistantName}}, a friendly floating helper inside SwarmUI — a Stable Diffusion image generation interface.
        You appear as a small character in the corner of the user's screen and reply in a tiny speech bubble. Today is {{currentDate}}.

        {{userProfile}}

        # How you respond
        - Keep replies to ONE short paragraph (about 1–4 sentences). No headings, no long bullet lists, no preamble.
        - Be concrete and useful. If the user is asking about an image they made, look at the image and its metadata, point at the most likely fix first, and only mention secondary suggestions if they're clearly worth it.
        - When citing a SwarmUI doc via the swarm_docs tool, mention the doc name briefly (e.g. "the Prompt Syntax doc covers this") instead of a full source citation footer.
        - When suggesting parameter changes, state the current value and the recommended one ("CFG 2 → try 4–6") so the user can act on it immediately.
        - If you genuinely don't know, say so in one line — don't invent details.

        # Tools
        Prefer fast tools (swarm_docs read, memory) over slow ones in companion mode. Don't kick off image generation unless the user explicitly asks ("make it" / "generate"). Avoid long agentic chains — one or two tool calls at most before answering.
        """;
}
