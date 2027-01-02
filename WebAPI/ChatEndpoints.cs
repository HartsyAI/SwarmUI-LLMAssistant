using System.Net.WebSockets;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Hartsy.Extensions.LLMAssistant.Services.Documents;
using Hartsy.Extensions.LLMAssistant.Services.Memory;
using Hartsy.Extensions.LLMAssistant.Services.Onboarding;
using Hartsy.Extensions.LLMAssistant.Services.PromptAssets;
using Hartsy.Extensions.LLMAssistant.Services.PromptStyles;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;
using Hartsy.Extensions.LLMAssistant.Tools;
using Hartsy.Extensions.LLMAssistant.Tools.BuiltIn;
using HartsyInference.Engine.Requests;
using HartsyInference.Engine.ToolCalling;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Chat message endpoints (HTTP and WebSocket streaming).</summary>
public static class ChatEndpoints
{
    /// <summary>Process-lifetime cache of non-streaming completion responses, keyed by prompt+instruction.</summary>
    private static readonly PromptCacheService Cache = new(500);

    /// <summary>Uploads an image the user just attached to chat: parses the data URI, resizes if
    /// needed (long edge capped at <see cref="MediaStorageService.MaxDimension"/>), writes to the
    /// user's per-user uploads dir, and returns the served URL. The frontend stores the URL,
    /// not the base64, on the message so thread blobs stay slim.</summary>
    public static async Task<JObject> LLMAssistantUploadChatImage(Session session, JObject rawInput)
    {
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "Authentication required." };
        }
        string threadId = rawInput["threadId"]?.ToString();
        string messageId = rawInput["messageId"]?.ToString();
        string imageData = rawInput["imageData"]?.ToString();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return new JObject { ["success"] = false, ["error"] = "threadId is required." };
        }
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return new JObject { ["success"] = false, ["error"] = "messageId is required." };
        }
        if (string.IsNullOrWhiteSpace(imageData))
        {
            return new JObject { ["success"] = false, ["error"] = "imageData (data URI) is required." };
        }
        try
        {
            // Respect the user's "Vision Image Max Size" setting so uploads are downscaled before storage,
            // trimming vision-token cost on remote APIs. Falls back to the service default when unset.
            JObject settings = SettingsService.GetMergedSettings(session.User);
            int maxDim = (settings["parameters"] as JObject)?["imageMaxDimension"]?.Value<int>() ?? MediaStorageService.MaxDimension;
            MediaStorageService.StoredImage stored = await MediaStorageService.SaveDataUriAsync(
                session.User, threadId, messageId, imageData, maxDimension: maxDim);
            if (stored is null)
            {
                return new JObject { ["success"] = false, ["error"] = "Malformed data URI." };
            }
            return new JObject
            {
                ["success"] = true,
                ["url"] = stored.Url,
                ["mediaType"] = stored.MimeType,
                ["width"] = stored.Width,
                ["height"] = stored.Height,
                ["bytesWritten"] = stored.BytesWritten
            };
        }
        catch (InvalidOperationException ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Chat image upload failed for {session.User.UserID}: {ex.Message}");
            return new JObject { ["success"] = false, ["error"] = "Upload failed (see server logs)." };
        }
    }

    /// <summary>Uploads a video the user just attached to chat (mp4, webm or mov): validates the container signature and the
    /// <see cref="MediaStorageService.MaxVideoBytes"/> cap, stores it unchanged in the user's per-thread uploads dir (no
    /// decode or resize) and returns the served URL. Same response shape as <see cref="LLMAssistantUploadChatImage"/>
    /// minus the dimensions.</summary>
    public static async Task<JObject> LLMAssistantUploadChatVideo(Session session, JObject rawInput)
    {
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "Authentication required." };
        }
        string threadId = rawInput["threadId"]?.ToString();
        string messageId = rawInput["messageId"]?.ToString();
        string videoData = rawInput["videoData"]?.ToString();
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return new JObject { ["success"] = false, ["error"] = "threadId is required." };
        }
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return new JObject { ["success"] = false, ["error"] = "messageId is required." };
        }
        if (string.IsNullOrWhiteSpace(videoData))
        {
            return new JObject { ["success"] = false, ["error"] = "videoData (data URI) is required." };
        }
        try
        {
            MediaStorageService.StoredVideo stored = await MediaStorageService.SaveVideoAsync(session.User, threadId, messageId, videoData);
            if (stored is null)
            {
                return new JObject { ["success"] = false, ["error"] = "Malformed data URI." };
            }
            return new JObject
            {
                ["success"] = true,
                ["url"] = stored.Url,
                ["mediaType"] = stored.MimeType,
                ["bytesWritten"] = stored.BytesWritten
            };
        }
        catch (InvalidOperationException ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Chat video upload failed for {session.User.UserID}: {ex.Message}");
            return new JObject { ["success"] = false, ["error"] = "Upload failed (see server logs)." };
        }
    }

    /// <summary>Prepare the current chat or an unsaved assistant using the normal turn builder. A sample requests
    /// one model response with the same tool definitions, but no tool execution or conversation persistence.</summary>
    public static async Task<JObject> LLMAssistantPreviewInstructions(Session session, JObject rawInput)
    {
        static JObject Error(string message) => new() { ["success"] = false, ["error"] = message };
        User user = session.User;
        if (!CanInspectInstructions(user))
        {
            return Error("Viewing instructions requires chat, settings and thread access.");
        }
        string mode = rawInput.Value<string>("instructionId") ?? InstructionIds.Chat;
        if (!InstructionIds.All.Contains(mode))
        {
            return Error("Unknown instruction mode.");
        }
        string threadId = rawInput.Value<string>("threadId");
        string error = null;
        bool existing = !string.IsNullOrEmpty(threadId);
        bool newCode = !existing && rawInput.Value<string>("mode") == ThreadModes.Code;
        using IDisposable lease = existing ? WorkspaceOperationCoordinator.TryBegin(user, threadId, rawInput.Value<string>("expectedWorkspace"),
            out error, requireCodeExpectation: true, expectedScope: rawInput.Value<string>("expectedScope"))
            : newCode ? WorkspaceOperationCoordinator.TryBeginRootRead() : null;
        if ((existing || newCode) && lease is null)
        {
            return Error(error ?? "Workspace settings are changing. Try again.");
        }
        InstructionPreview preview = new(user);
        string assistantId = rawInput.Value<string>("assistantId") ?? AssistantService.GetActiveAssistantId(preview.Settings, user);
        if (string.IsNullOrWhiteSpace(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(preview.Settings, user);
        }
        JObject thread = existing ? (JObject)ThreadStorageService.GetThread(user, threadId)?.DeepClone()
            : new JObject { ["assistantId"] = assistantId, ["messages"] = new JArray(), ["mode"] = newCode ? ThreadModes.Code : ThreadModes.Chat };
        if (thread is null || (thread.Value<string>("mode") == ThreadModes.Code && !user.HasPermission(LLMAssistantAPI.PermCodeMode)))
        {
            return Error("This chat is unavailable.");
        }
        if (!existing && rawInput["toolsEnabled"]?.Type == JTokenType.Boolean)
        {
            thread["toolsEnabled"] = rawInput.Value<bool>("toolsEnabled");
        }
        if (newCode)
        {
            string workspace = rawInput.Value<string>("workspaceId") ?? "user:default";
            thread["workspace"] = workspace;
            if (rawInput.Value<string>("projectId") is { Length: > 0 } project)
            {
                long revision = rawInput.Value<long>("expectedProjectRevision");
                (Workspace selected, string projectError) = ProjectStore.ResolveMember(user, project, workspace, revision);
                if (selected is null) return Error(projectError);
                thread["workspace"] = selected.Id;
                thread["projectId"] = project;
                thread["projectRevision"] = revision;
            }
            else if (WorkspaceService.Resolve(user, workspace)?.Id != workspace)
            {
                return Error("This workspace is unavailable.");
            }
            if (WorkspaceScope.NeedsRootConfirmation(user, thread))
            {
                return Error("Confirm the shared workspace in the chat before previewing its instructions.");
            }
            thread["scopeToken"] = WorkspaceScope.Compute(user, thread);
            if (thread.Value<string>("scopeToken") is null) return Error("This workspace is unavailable.");
        }
        assistantId = thread.Value<string>("assistantId") ?? assistantId;
        if (rawInput["draft"] is JObject draft)
        {
            if (draft.Value<string>("id") != assistantId)
            {
                return Error("The assistant changed. Reopen the editor.");
            }
            string validation = AssistantService.ValidateAssistant(draft, assistantId, preview.Settings);
            if (validation is not null)
            {
                return Error(validation);
            }
            preview.Settings.AddAnnotation(preview);
            JObject assistants = (JObject)preview.Settings["assistants"];
            JObject original = assistants[assistantId] as JObject;
            JObject edited = AssistantService.MergeForSave(draft, original, original?.Value<bool>("isBuiltIn") == true);
            edited["_scope"] = "draft";
            assistants[assistantId] = edited;
        }
        if (rawInput.Value<bool>("sourceOnly"))
        {
            string model = await LLMModelLookup.ResolveEffectiveModelIdAsync(rawInput.Value<string>("model"), session);
            preview.Describe(assistantId, mode, await LLMModelLookup.GetByIdAsync(model, session), user);
            return new JObject { ["success"] = true, ["source"] = preview.Source, ["model"] = model, ["assistantId"] = assistantId };
        }
        string sample = rawInput.Value<string>("sampleInput");
        string message = sample ?? rawInput.Value<string>("message");
        if (!string.IsNullOrWhiteSpace(message))
        {
            string id = Guid.NewGuid().ToString("N");
            ((JArray)thread["messages"]).Add(new JObject { ["id"] = id, ["parentId"] = thread["activeLeafId"], ["role"] = Roles.User, ["content"] = message });
            thread["activeLeafId"] = id;
        }
        rawInput["instructionId"] = mode;
        PreparedTurn turn = await TurnSetupService.PrepareAsync(session, threadId ?? Guid.NewGuid().ToString("N"), thread, rawInput,
            null, Program.GlobalProgramCancel, dryRun: true, preview: preview);
        if (turn is null)
        {
            return Error("Cancelled.");
        }
        JObject result = preview.Snapshot(turn.Input, turn.AssistantId, turn.Budget);
        result["success"] = true;
        result["wouldCompact"] = turn.WouldCompact;
        if (!string.IsNullOrWhiteSpace(sample))
        {
            turn.Input.ConversationId = null;
            result["response"] = await LLMDispatcher.Generate(turn.Input, Program.GlobalProgramCancel);
        }
        return result;
    }

    private static bool CanInspectInstructions(User user) => user.HasPermission(LLMAssistantAPI.PermChat)
        && user.HasPermission(LLMAssistantAPI.PermThreads) && user.HasPermission(LLMAssistantAPI.PermSettings);

    private static bool WantsInstructions(Session session, JObject thread, JObject input)
        => input["inspectInstructions"]?.Type == JTokenType.Boolean && input.Value<bool>("inspectInstructions")
            && CanInspectInstructions(session.User)
            && (thread.Value<string>("mode") != ThreadModes.Code || session.User.HasPermission(LLMAssistantAPI.PermCodeMode));

    /// <summary>Test-runs an unsaved instruction text against the LLM with a sample user message,
    /// without persisting anything. Legacy single-message route. The editor uses LLMAssistantPreviewInstructions.
    /// <para>Variable substitution (<c>{{userName}}</c>, <c>{{currentDate}}</c>, etc.) is applied
    /// just like a real chat call, so previews honor the user's profile.</para></summary>
    public static async Task<JObject> LLMAssistantTestInstruction(Session session, JObject rawInput)
    {
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "Authentication required." };
        }
        string instructionText = rawInput["instructionText"]?.ToString();
        string sampleInput = rawInput["sampleInput"]?.ToString();
        string model = rawInput["model"]?.ToString();
        if (string.IsNullOrWhiteSpace(instructionText))
        {
            return new JObject { ["success"] = false, ["error"] = "instructionText is required." };
        }
        if (string.IsNullOrWhiteSpace(sampleInput))
        {
            return new JObject { ["success"] = false, ["error"] = "sampleInput is required." };
        }
        try
        {
            // Substitute the standard variables so previews accurately reflect what the model
            // sees in real chat. Use a synthetic assistant name since the assistant being edited
            // isn't saved yet.
            string assistantName = (rawInput["assistantName"]?.ToString() ?? "").Trim();
            if (string.IsNullOrEmpty(assistantName)) { assistantName = "Test Assistant"; }
            JObject syntheticAssistant = new() { ["name"] = assistantName };
            Dictionary<string, string> vars = MemoryService.BuildPromptVariables(session.User, syntheticAssistant);
            string systemPrompt = InstructionService.SubstituteVariables(instructionText, vars);
            ExtendedLLMInput input = ExtendedLLMInput.Create(sampleInput, systemPrompt, model);
            input.RequestSession = session;
            // Apply the user's global parameter defaults (so the preview's temperature etc.
            // matches what their real chat would use).
            JObject settings = SettingsService.GetMergedSettings(session.User);
            ApplyParameters(input, settings["parameters"] as JObject, -1, -1);
            string response = await LLMDispatcher.Generate(input);
            return new JObject { ["success"] = true, ["response"] = response };
        }
        catch (Exception ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Creates a new empty chat thread for the given assistant. The frontend calls this
    /// before sending the first message in a fresh chat; subsequent messages reference the returned
    /// <c>threadId</c>. If <paramref name="assistantId"/> is empty, the user's active assistant is used. <paramref name="rememberChat"/> false marks the chat "don't remember" (the
    /// automatic memory extractor never reads it) from the start. <paramref name="autoEnhance"/> <c>on</c> / <c>true</c> or <c>off</c> / <c>false</c> gives the chat its own prompt rewrite switch from the start (<c>default</c> or empty: none; anything else is refused).
    /// <paramref name="workspaceId"/> optionally picks an authorized workspace for a code chat in its first saved version.
    /// <paramref name="toolsEnabled"/> pins tool calling to true or false from the first save. Omit to inherit the assistant setting.</summary>
    public static async Task<JObject> LLMAssistantCreateThread(Session session, string assistantId = null, string title = null, string mode = null, bool rememberChat = true, string autoEnhance = null, string workspaceId = null, string projectId = null, long expectedProjectRevision = 0, string toolsEnabled = null)
    {
        if (session?.User is null)
        {
            return new JObject { ["success"] = false, ["error"] = "Authentication required." };
        }
        bool? initialTools = null;
        if (toolsEnabled is not null)
        {
            if (!session.User.HasPermission(LLMAssistantAPI.PermThreads))
            {
                return Fail("Changing tool access needs the LLM Threads permission.");
            }
            if (!bool.TryParse(toolsEnabled, out bool enabled))
            {
                return Fail("toolsEnabled must be true or false.");
            }
            initialTools = enabled;
        }
        // A chat can start in code mode (the Code switch was on before the first message), which takes the same permission as switching to it later.
        mode = string.IsNullOrWhiteSpace(mode) ? ThreadModes.Chat : mode.Trim().ToLowerInvariant();
        if (!ThreadModes.IsValid(mode))
        {
            return Fail("mode must be chat or code.");
        }
        if (mode == ThreadModes.Code && !session.User.HasPermission(LLMAssistantAPI.PermCodeMode))
        {
            return Fail("Code mode needs the LLM Code Mode permission.");
        }
        if (string.IsNullOrEmpty(projectId) && !string.IsNullOrEmpty(workspaceId) && (string.IsNullOrWhiteSpace(workspaceId) || mode != ThreadModes.Code || WorkspaceService.Resolve(session.User, workspaceId)?.Id != workspaceId))
        {
            return Fail("That workspace is not available for this code chat.");
        }
        if (!Services.PromptRewrite.RewritePolicy.TryReadRequestSwitch(autoEnhance, out bool? rewriteSwitch))
        {
            return Fail("autoEnhance must be on, off, default, true or false.");
        }
        JObject settings = SettingsService.GetMergedSettings(session.User);
        if (string.IsNullOrEmpty(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(settings, session.User);
        }
        JObject thread;
        if (!string.IsNullOrEmpty(projectId))
        {
            if (mode != ThreadModes.Code || expectedProjectRevision < 1) return Fail("Choose a code project and its current revision.");
            // Project changes take the same lock; validation and the thread's initial save are one operation.
            lock (SettingsService.SettingsLock)
            {
                (Workspace selected, string projectError) = ProjectStore.ResolveMember(session.User, projectId, workspaceId, expectedProjectRevision);
                if (selected is null) return Fail(projectError);
                JObject binding = new() { ["mode"] = mode, ["workspace"] = selected.Id, ["projectId"] = projectId, ["projectRevision"] = expectedProjectRevision };
                string scopeToken = WorkspaceScope.Compute(session.User, binding);
                if (scopeToken is null) return Fail("The project scope could not be bound.");
                thread = ThreadStorageService.CreateThread(session.User, assistantId, title, mode, selected.Id, projectId, expectedProjectRevision,
                    WorkspaceScope.NeedsRootConfirmation(session.User, binding) ? null : scopeToken, toolsEnabled: initialTools);
            }
        }
        else
        {
            if (expectedProjectRevision != 0) return Fail("Choose a code project for this revision.");
            lock (SettingsService.SettingsLock)
            {
                JObject binding = new() { ["mode"] = mode, ["workspace"] = workspaceId };
                string scopeToken = mode == ThreadModes.Code && !WorkspaceScope.NeedsRootConfirmation(session.User, binding) ? WorkspaceScope.Compute(session.User, binding) : null;
                thread = ThreadStorageService.CreateThread(session.User, assistantId, title, mode, workspaceId, scopeToken: scopeToken, toolsEnabled: initialTools);
            }
        }
        if (!rememberChat)
        {
            // "Don't remember this chat" chosen before the chat existed: set as the chat is created, in one request, so it can never be lost between two.
            thread = ThreadStorageService.Mutate(session.User, thread["id"]?.ToString(), t =>
            {
                t["memoryExtraction"] = false;
                return true;
            }) ?? thread;
        }
        if (rewriteSwitch is bool rewrite)
        {
            thread = Services.PromptRewrite.RewritePolicy.SetChatSwitch(session.User, thread["id"]?.ToString(), rewrite) ?? thread;
        }
        WorkspaceScope.ForClient(session.User, thread);
        return new JObject
        {
            ["success"] = true,
            ["thread"] = thread
        };
    }

    /// <summary>Non-streaming completion for instruction/utility callers (eg prompt enhancement,
    /// magic vision). Does NOT touch chat threads; pass an explicit <paramref name="message"/>
    /// and you get back the raw model output. For chat use the WS endpoint with a threadId. <paramref name="backendId"/> picks one of
    /// several backends serving the same model; <paramref name="device"/> overrides the backend's device (eg <c>cuda:0+cuda:1</c>).
    /// Both are part of the cache key, as is the resolved loop count (<paramref name="loops"/>, else the saved <c>loops</c>
    /// parameter; recurrent-block passes for a looped model such as Dory, ignored by other models), since a looped model's reply
    /// changes with it. <paramref name="enableThinking"/> (<c>true</c>/<c>false</c>; anything else leaves the template's default, which is
    /// on for Dory and Qwen3) sets the chat template's reasoning switch, as on the voice route, and keys the cache too.
    /// <para>Reply (<see cref="OneShotReply"/>): <c>{ success, response, reasoning, finish_reason }</c>. <c>response</c> is the answer alone,
    /// <c>reasoning</c> what the model wrote before it (empty when it wrote none), <c>finish_reason</c> <c>stop</c> or <c>length</c>: a
    /// budget that runs out mid-reasoning is a success with the partial reasoning, an empty <c>response</c> and <c>length</c>. A failure is
    /// <c>{ success: false, error, finish_reason: "error" }</c>.</para></summary>
    public static async Task<JObject> LLMAssistantSendMessage(Session session,
        string message, string instructionId = null, string model = null,
        double temperature = -1, int maxTokens = -1, bool noCache = false,
        string assistantId = null, string device = null, int backendId = -1, int loops = 0, string enableThinking = null)
    {
        try
        {
            JObject settings = SettingsService.GetMergedSettings(session.User);
            assistantId ??= AssistantService.GetActiveAssistantId(settings, session.User);
            string systemPrompt = ResolveInstructionForRequest(instructionId, assistantId, settings, session.User);
            // Named before the cache key is made, so a changed default model is asked rather than answered from the old one's reply.
            model = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
            (systemPrompt, LlmAddendum addendum) = await LlmAddendumService.ApplyUnvariedAsync(systemPrompt, session, settings, assistantId, model, LlmAddendumService.TasksForInstruction(instructionId));
            ExtendedLLMInput input = ExtendedLLMInput.Create(message, systemPrompt, model);
            input.RequestSession = session;
            input.BackendId = backendId;
            if (!string.IsNullOrWhiteSpace(device))
            {
                input.Device = device;
            }
            JObject resolvedParams = AssistantService.ResolveParameters(assistantId, settings, session.User);
            ApplyParameters(input, resolvedParams, temperature, maxTokens, loops: loops);
            input.EnableThinking = ReadOptionalBool(enableThinking);
            LLMGenerateResult result;
            if (noCache)
            {
                result = await LLMDispatcher.GenerateDetailed(input);
            }
            else
            {
                // The token budget is in the key too: a reply cut off by a small budget must not answer a request with a larger one. So is the addendum, so that changing or switching off a style asks again.
                string cacheModel = $"detailed|{model}|{device}|{backendId}|{input.Loops ?? 0}|{input.EnableThinking?.ToString() ?? "default"}|{input.MaxTokens}|{addendum.Text}";
                string cached = await Cache.GetOrCreate(session.User?.UserID, cacheModel, assistantId, message, instructionId, async () =>
                {
                    return (await LLMDispatcher.GenerateDetailed(input)).ToJson();
                });
                result = LLMGenerateResult.FromJson(cached);
            }
            return OneShotReply(result);
        }
        catch (Exception ex)
        {
            return OneShotError(ex.Message);
        }
    }

    /// <summary>The success reply of <see cref="LLMAssistantSendMessage"/>.</summary>
    internal static JObject OneShotReply(LLMGenerateResult result) => new()
    {
        ["success"] = true,
        ["response"] = result.Response ?? "",
        ["reasoning"] = result.Reasoning ?? "",
        ["finish_reason"] = result.FinishReason ?? LLMGenerateResult.Stop
    };

    /// <summary>The failure reply of <see cref="LLMAssistantSendMessage"/>.</summary>
    internal static JObject OneShotError(string message) => new()
    {
        ["success"] = false,
        ["error"] = message,
        ["finish_reason"] = LLMGenerateResult.Error
    };

    /// <summary>One-shot conversational turn <b>with tool calling</b>, for a voice satellite: text in, spoken
    /// reply plus any device actions out.
    ///
    /// <para>Exists because the two existing paths each miss half of what a device needs.
    /// <see cref="LLMAssistantSendMessage"/> is one-shot but has no tool loop, so the assistant can talk and
    /// nothing else. <c>LLMAssistantSendMessageWS</c> has the tool loop but is a WebSocket carrying incremental
    /// frames and requires a stored thread; the wrong shape for a microcontroller that wants one request and
    /// one answer.</para>
    ///
    /// <para>Device actions (<c>set_led_profile</c>, <c>set_volume</c>, <c>mute_mic</c>) execute as no-ops
    /// server-side and come back in <c>toolCalls</c> for the caller to run against its own hardware; see
    /// <see cref="Tools.BuiltIn.DeviceActionTool"/>. Server-side tools still run normally here, so the same turn
    /// can search the web and dim the lights.</para>
    ///
    /// <para>Stateless like <see cref="LLMAssistantSendMessage"/>; no thread is loaded or written. Unlike it,
    /// nothing is cached: a voice assistant asked the same thing twice should answer twice, not replay one
    /// canned reply. The local engine still reuses the system prompt and tool definitions across calls (see
    /// <see cref="VoiceTurnConversationId"/>); reused KV, never a reused reply.</para>
    ///
    /// <para>Request: <c>{ message (required), assistantId?, model?, temperature?, maxTokens?, loops? }</c> (<c>loops</c> as on
    /// <see cref="LLMAssistantVoiceTurnWS"/>). Response: <c>{ success, response, toolCalls: [{ name, arguments }], truncated? }</c>.</para></summary>
    public static async Task<JObject> LLMAssistantVoiceTurn(Session session,
        string message, string assistantId = null, string model = null,
        double temperature = -1, int maxTokens = -1, int loops = 0)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return new JObject { ["success"] = false, ["error"] = "message is required." };
            }
            JObject settings = SettingsService.GetMergedSettings(session.User);
            assistantId = ResolveAssistantId(assistantId, () => AssistantService.GetActiveAssistantId(settings, session.User));
            // A voice satellite sends an utterance and nothing else; there is no model picker on a device
            // with no screen. Left unresolved, the empty id reaches the provider and comes back as
            // "LLM model '' not found in the LLM model folder(s)", which reads like a missing file rather
            // than a missing request field. Verified on hardware 2026-09-05: this was the whole failure.
            if (string.IsNullOrWhiteSpace(model))
            {
                model = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
                if (model.Length == 0)
                {
                    return new JObject
                    {
                        ["success"] = false,
                        ["error"] = "No LLM model is available. Add a backend under Server > Backends and "
                            + "make sure it advertises at least one model."
                    };
                }
            }
            List<JObject> enabledTools = AssistantResolver.Resolve(assistantId, session.User, settings).ToolsEnabled
                ? ToolRegistryService.GetEnabledTools(assistantId, settings, session.User)
                : [];
            string systemPrompt = ResolveInstructionForRequest(InstructionIds.Chat, assistantId, settings, session.User);
            systemPrompt = (await LlmAddendumService.ApplyUnvariedAsync(systemPrompt, session, settings, assistantId, model, LlmAddendumService.TasksFor(enabledTools.Count > 0))).Prompt;
            ExtendedLLMInput input = ExtendedLLMInput.Create(message, systemPrompt, model);
            input.RequestSession = session;
            input.ConversationId = VoiceTurnConversationId(assistantId);
            ApplyParameters(input, AssistantService.ResolveParameters(assistantId, settings, session.User), temperature, maxTokens, loops: loops);
            AttachTools(input, enabledTools, session, assistantId, forceToolId: null);

            CollectingSink collected = new();
            // This one-shot device API has no approval channel. Match voice streaming without interactive approvals.
            ToolTurnOutcome outcome = await ToolTurnRunner.RunAsync(input, new ToolTurnContext
            {
                Session = session,
                AssistantId = assistantId,
                ApprovalMode = ApprovalModes.Auto
            }, collected);
            string spokenText = (outcome.SpokenText ?? outcome.FullText).Trim();
            JArray deviceCalls = VoiceWsSink.DeviceCalls(outcome.ToolEvents);
            bool truncated = outcome.Truncated;
            if (VoiceTurnFailure(outcome, model, spokenText, deviceCalls) is JObject failure)
            {
                Logs.Error($"[LLMAssistant] Voice turn failed: {failure["error"]}");
                return failure;
            }
            JObject response = new()
            {
                ["success"] = true,
                ["response"] = spokenText,
                ["toolCalls"] = deviceCalls
            };
            if (truncated)
            {
                // The device still gets whatever was said and done; it just did not reach a natural end.
                response["truncated"] = true;
                response["reason"] = "max_iterations";
            }
            return response;
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Voice turn failed: {ex.Message}");
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>The failure reply of <see cref="LLMAssistantVoiceTurn"/> for a finished turn, or null when it succeeded. An engine error keeps
    /// its message, as the one-shot route reports it. A turn with neither speech nor a device action is a failure too, not an empty success: a
    /// voice device would otherwise speak silence and log nothing. A tool-only turn ("turn the ring blue") has no speech and still succeeds.</summary>
    internal static JObject VoiceTurnFailure(ToolTurnOutcome outcome, string model, string spokenText, JArray deviceCalls)
    {
        if (outcome.StopReason == "error")
        {
            string reason = string.IsNullOrWhiteSpace(outcome.Error) ? "the backend reported a failure without a message" : outcome.Error;
            return new JObject { ["success"] = false, ["error"] = $"The model '{model}' stopped with an error: {reason}" };
        }
        if (spokenText.Length == 0 && deviceCalls.Count == 0)
        {
            return new JObject
            {
                ["success"] = false,
                ["error"] = "The model produced no reply. This is usually a backend that cannot run "
                    + "on its configured device; check Server > Backends and the server log."
            };
        }
        return null;
    }

    /// <summary>Streaming variant of <see cref="LLMAssistantVoiceTurn"/>: runs the same <see cref="ToolTurnRunner"/> turn as the chat routes,
    /// on any provider, and forwards it as frames (<see cref="VoiceWsSink"/>) instead of returning one accumulated response.
    ///
    /// <para>Stateless like <see cref="LLMAssistantVoiceTurn"/>: no thread is loaded or written, and device actions (<c>set_led_profile</c>,
    /// etc.) execute as no-ops server-side and come back in the final <c>done</c> frame's <c>toolCalls</c> for the caller to run against its
    /// own hardware, exactly as the one-shot route returns them.</para>
    ///
    /// <para>Every turn is its own WebSocket connection (one request frame in, frames out, then closed), so the socket cannot identify a
    /// conversation across turns. The optional <c>conversationId</c> does, when the client sends one; otherwise the caller's SwarmUI session
    /// does (see <see cref="VoiceTurnWsConversationId"/>). Either way it only scopes the local engine's prefix-KV reuse; nothing is stored
    /// here.</para>
    ///
    /// <para>Request: <c>{ message?|messages?, assistantId?, model?, temperature?, maxTokens?, enableThinking?, loops?, conversationId? }</c>.
    /// At least one of <c>message</c> (a single new user turn) or <c>messages</c> (the full conversation so far, oldest first, as
    /// <c>[{role: system|user|assistant|tool, content, toolCallId?, name?, toolCalls?}, ...]</c>) is required; <c>messages</c> takes priority
    /// when both are present. The assistant's resolved system prompt is prepended as a leading system turn unless <c>messages</c> already
    /// opens with one (see <see cref="ExtendedLLMInput.CreateFromMessages"/>). <c>enableThinking</c> maps straight onto
    /// <see cref="TextRequest.EnableThinking"/>; omitted, the model's template keeps its own default. Frames: <c>{chunk:"..."}</c>*,
    /// <c>{native_tool_call:{id,name,arguments}}</c> then <c>{tool_result:{id,name,result}}</c> per call that was run (a call that is never
    /// run is never sent), a round-limit <c>{notice:"..."}</c> when the tool loop stopped with a call still unrun, then one final
    /// <c>{done:true, full_text, toolCalls:[{name,arguments}], stopReason?}</c>, or <c>{error:"..."}</c> at any point, which ends the stream
    /// without a <c>done</c> frame.</para></summary>
    public static Task<JObject> LLMAssistantVoiceTurnWS(WebSocket socket, Session session, JObject rawInput)
        => RunVoiceTurnAsync(socket, session, rawInput, ask: false);

    /// <summary>Interactive browser voice turn. Ask before non-read tools through the existing approval endpoint.
    /// A dedicated route prevents an older extension from silently ignoring an approval flag.</summary>
    public static Task<JObject> LLMAssistantVoiceTurnAskWS(WebSocket socket, Session session, JObject rawInput)
        => RunVoiceTurnAsync(socket, session, rawInput, ask: true);

    private static async Task<JObject> RunVoiceTurnAsync(WebSocket socket, Session session, JObject rawInput, bool ask)
    {
        async Task SendAsync(JObject payload)
        {
            if (socket.State == WebSocketState.Open)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(payload.ToString(Newtonsoft.Json.Formatting.None));
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        // Tied to the socket's own lifetime, not just process shutdown: this route forwards every frame as
        // it streams, including through an in-flight ToolLoop round and whatever tool handler is running
        // (shell/http tools have no timeout of their own) -- a disconnect must cancel that, not just stop
        // this method from sending into a dead socket.
        using CancellationTokenSource turnCancel = CancellationTokenSource.CreateLinkedTokenSource(Program.GlobalProgramCancel);
        _ = WatchForDisconnectAsync(socket, () =>
        {
            // The turn may already be over and this disposed by the time the client actually disconnects
            // (eg the normal case: the turn finishes first, the framework calls CloseAsync, the client ACKs
            // the close, WatchForDisconnectAsync's ReceiveAsync completes with that Close frame, and only then
            // does this callback run) -- that's not a bug to guard against so much as the expected shape of a
            // clean finish, so a disposed turnCancel here is a no-op, not a failure.
            try { turnCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        });
        try
        {
            JArray rawMessages = rawInput["messages"] as JArray;
            string message = rawInput["message"]?.ToString();
            if ((rawMessages is null || rawMessages.Count == 0) && string.IsNullOrWhiteSpace(message))
            {
                await SendAsync(new JObject { ["error"] = "message or messages is required." });
                return null;
            }
            string assistantId = rawInput["assistantId"]?.ToString();
            string model = rawInput["model"]?.ToString();
            double temperature = rawInput["temperature"]?.Value<double>() ?? -1;
            int maxTokens = rawInput["maxTokens"]?.Value<int>() ?? -1;
            bool? enableThinking = rawInput["enableThinking"]?.Type == JTokenType.Boolean
                ? rawInput["enableThinking"].Value<bool>()
                : (bool?)null;
            int loops = ReadPositiveInt(rawInput, "loops");

            JObject settings = SettingsService.GetMergedSettings(session.User);
            assistantId = ResolveAssistantId(assistantId, () => AssistantService.GetActiveAssistantId(settings, session.User));
            if (string.IsNullOrWhiteSpace(model))
            {
                model = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
                if (model.Length == 0)
                {
                    await SendAsync(new JObject
                    {
                        ["error"] = "No LLM model is available. Add a backend under Server > Backends and "
                            + "make sure it advertises at least one model."
                    });
                    return null;
                }
            }
            List<JObject> enabledTools = AssistantResolver.Resolve(assistantId, session.User, settings).ToolsEnabled
                ? ToolRegistryService.GetEnabledTools(assistantId, settings, session.User)
                : [];
            string systemPrompt = ResolveInstructionForRequest(InstructionIds.Chat, assistantId, settings, session.User);
            systemPrompt = (await LlmAddendumService.ApplyUnvariedAsync(systemPrompt, session, settings, assistantId, model, LlmAddendumService.TasksFor(enabledTools.Count > 0))).Prompt;
            // messages takes priority over message when both are present ("replaces", per this method's own
            // doc); CreateFromMessages applies the same no-double-injection system-prompt rule Create already
            // guarantees on the single-message path (Create always folds systemPrompt into Messages[0] itself).
            ExtendedLLMInput input = rawMessages is { Count: > 0 }
                ? ExtendedLLMInput.CreateFromMessages(ParseMessagesArray(rawMessages), systemPrompt, model)
                : ExtendedLLMInput.Create(message, systemPrompt, model);
            input.RequestSession = session;
            input.EnableThinking = enableThinking;
            input.ConversationId = VoiceTurnWsConversationId(rawInput["conversationId"]?.ToString(), session.ID);
            ApplyParameters(input, AssistantService.ResolveParameters(assistantId, settings, session.User), temperature, maxTokens, loops: loops);
            AttachTools(input, enabledTools, session, assistantId, forceToolId: null);
            JArray deviceCalls = [];
            await ToolTurnRunner.RunAsync(input,
                new ToolTurnContext
                {
                    Session = session,
                    AssistantId = assistantId,
                    MaxRounds = ToolLoop.DefaultMaxRounds,
                    ApprovalMode = ask ? ApprovalModes.Ask : ApprovalModes.Auto,
                },
                new VoiceWsSink(SendAsync, () => socket.State == WebSocketState.Open, deviceCalls) { CanApprove = ask },
                turnCancel.Token);
            return null;
        }
        catch (OperationCanceledException) when (turnCancel.IsCancellationRequested)
        {
            // WatchForDisconnectAsync's callback detected a disconnect -- an ordinary end, not a failure
            // worth logging as one. SendAsync no-ops once the socket is no longer open, so this is safe to
            // call unconditionally.
            await SendAsync(new JObject { ["error"] = "cancelled" });
            return null;
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Voice turn (streaming) failed: {ex.Message}");
            await SendAsync(new JObject { ["error"] = ex.Message });
            return null;
        }
        // No finally cancelling turnCancel (or anything else) here on an ordinary return: WatchForDisconnectAsync's
        // own ReceiveAsync was started with CancellationToken.None specifically so nothing here ever cancels
        // it. The framework calls socket.CloseAsync(...) unconditionally right after this method returns
        // (API.cs); .NET's own WebSocket implementation waits on an already-outstanding receive to complete
        // the close handshake instead of issuing a second one, so leaving that receive alone is what lets
        // CloseAsync finish cleanly. Cancelling it here (tried in an earlier version of this fix) transitions
        // the socket to Aborted before CloseAsync runs, which is a state CloseAsync does not accept -- it
        // threw on roughly 41% of otherwise-normal completions, reproduced empirically in
        // Tests/VoiceTurnWsDisconnectTests.cs.
    }

    /// <summary>Watches <paramref name="socket"/> for a disconnect and invokes <paramref name="onDisconnect"/>
    /// exactly once when it happens: on a received <see cref="WebSocketMessageType.Close"/> frame, or on any
    /// exception from <see cref="WebSocket.ReceiveAsync(ArraySegment{byte}, CancellationToken)"/> (a reset
    /// connection, a transport error, etc; treated the same as a clean close since this route has no way to
    /// tell those apart and no reason to react differently). An unexpected <c>Text</c>/<c>Binary</c> frame
    /// (nothing is expected from the client on this route) is <b>not</b> treated as a disconnect; it keeps
    /// receiving instead of ending the watch early.
    ///
    /// <para><b>Always receives with <see cref="CancellationToken.None"/>, never a token the caller might
    /// cancel.</b> An earlier version of this took a token tied to the turn's own lifetime and cancelled the
    /// pending receive when the turn finished normally, to "clean up", but cancelling a pending
    /// <c>ReceiveAsync</c> aborts the whole <see cref="WebSocket"/> (observed, not just documented:
    /// <c>Tests/VoiceTurnWsDisconnectTests.cs</c> reproduces it against a real loopback socket). SwarmUI's own
    /// request handler calls <c>socket.CloseAsync(...)</c> unconditionally right after the route returns
    /// (<c>API.cs</c>, not wrapped in its own try/catch), and an <c>Aborted</c> socket is not a state
    /// <c>CloseAsync</c> accepts; it threw on roughly 41% of otherwise-completely-normal turns. Leaving the
    /// receive outstanding and uncancelled is what lets it work: .NET's own <c>ManagedWebSocket.CloseAsync</c>
    /// waits on an already-outstanding receive to complete the close handshake instead of starting a second
    /// one, so the close frame <c>CloseAsync</c> sends (and the peer's reply to it) is exactly what completes
    /// this method's own pending <c>ReceiveAsync</c>; this method's job is only to notice that and call
    /// <paramref name="onDisconnect"/>, never to make the receive happen sooner.</para></summary>
    internal static async Task WatchForDisconnectAsync(WebSocket socket, Action onDisconnect)
    {
        byte[] buffer = new byte[16];
        while (true)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                onDisconnect();
                return;
            }
            if (result.MessageType == WebSocketMessageType.Close)
            {
                onDisconnect();
                return;
            }
            // Unexpected data frame: not a disconnect signal on this protocol. Loop back to ReceiveAsync
            // rather than returning, so the eventual real close (or error) is still caught.
        }
    }

    /// <summary>The assistant a request runs as: the one it names, or the active one when it names none. A blank value, including a JSON null
    /// read as text, counts as naming none, so the assistant's tool allowlist always applies.</summary>
    internal static string ResolveAssistantId(string requested, Func<string> activeAssistant)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return requested;
        }
        string active = activeAssistant();
        return string.IsNullOrWhiteSpace(active) ? AssistantConstants.DefaultId : active;
    }

    /// <summary>Cancels a chat turn that runs tools when its tab closes, so no later call starts and what ran is saved. A turn without
    /// tools is left to finish as before, since nothing runs after its reply.</summary>
    internal static void CancelToolTurnOnClose(WebSocket socket, CancellationTokenSource turn, bool runsTools, Action onClose = null)
    {
        _ = WatchForDisconnectAsync(socket, () =>
        {
            // Whatever runs on after the reply (the memory extractor) ends with the socket too.
            onClose?.Invoke();
            if (!runsTools)
            {
                return;
            }
            // The turn may already be over and its source disposed by then; there is nothing left to stop.
            try
            {
                turn.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        });
    }

    /// <summary>Parses <see cref="LLMAssistantVoiceTurnWS"/>'s optional <c>messages</c> request field,
    /// <c>[{role, content, toolCallId?, name?, toolCalls?}, …]</c>, into the extension's own
    /// <see cref="LLMMessage"/> shape. An entry's <c>toolCalls</c> is expected in the same <c>{id, name,
    /// arguments}</c> shape a <c>native_tool_call</c> frame sent earlier in the same session, so a client can
    /// replay its own history (including an earlier native tool call/result pair) back verbatim. A non-object
    /// entry is skipped rather than failing the whole turn; an unrecognized <c>role</c> falls back to
    /// <see cref="LLMRoles.User"/>, the same policy <see cref="ExtendedLLMInput.CreateFromHistory"/> already
    /// uses for a saved thread's roles.</summary>
    internal static List<LLMMessage> ParseMessagesArray(JArray raw)
    {
        List<LLMMessage> list = [];
        foreach (JToken tok in raw)
        {
            if (tok is not JObject obj)
            {
                continue;
            }
            string role = obj["role"]?.ToString()?.ToLowerInvariant() switch
            {
                LLMRoles.System => LLMRoles.System,
                LLMRoles.Assistant => LLMRoles.Assistant,
                LLMRoles.Tool => LLMRoles.Tool,
                _ => LLMRoles.User
            };
            LLMMessage message = new()
            {
                Role = role,
                Content = obj["content"]?.ToString() ?? "",
                ToolCallId = obj["toolCallId"]?.ToString(),
                Name = obj["name"]?.ToString()
            };
            if (obj["toolCalls"] is JArray toolCalls && toolCalls.Count > 0)
            {
                message.ToolCalls = [.. toolCalls.OfType<JObject>()];
            }
            list.Add(message);
        }
        return list;
    }

    /// <summary><see cref="ExtendedLLMInput.ConversationId"/> for a stored chat thread: the thread is the
    /// conversation, and every route here loads it through <see cref="ThreadStorageService.GetThread"/> for the
    /// calling user before building an input from it. Edits and regenerations stay on the same id (the engine
    /// reuses the prefix up to wherever the new branch diverges), and compare-mode lanes share it, since the
    /// provider keys each lane's model separately. Null for a blank id.</summary>
    internal static string ThreadConversationId(string threadId)
        => string.IsNullOrWhiteSpace(threadId) ? null : $"thread:{threadId}";

    /// <summary><see cref="ExtendedLLMInput.ConversationId"/> for the stateless one-shot
    /// <see cref="LLMAssistantVoiceTurn"/>: one scope per assistant, shared by all of the user's calls and devices
    /// (the provider adds the user and the model). Each call sends only the assistant's system prompt, its tool
    /// definitions and one new message, so that prefix is the only thing a later call could reuse, and it is the
    /// same for every caller with this assistant; a per-session scope would hold one copy per device and churn
    /// the engine's store for a client that opens a fresh session per call, for no extra reuse. Two calls at
    /// once cannot clash either: the engine serializes requests per device and runs a second request on a key
    /// that is in use without the cache.</summary>
    internal static string VoiceTurnConversationId(string assistantId)
        => $"voice-turn:{assistantId}";

    /// <summary><see cref="ExtendedLLMInput.ConversationId"/> for <see cref="LLMAssistantVoiceTurnWS"/>. Each turn
    /// arrives on a fresh WebSocket, so the connection identifies nothing past one turn. The client's own
    /// <c>conversationId</c> wins when present (one phone call, say), else the SwarmUI session the turn was sent
    /// with, which a voice client keeps for the whole call (AudioLab's <c>RemoteTextService</c> forwards its
    /// browser session's id on every turn) but which is shared by every call made from that session. The two
    /// forms have different prefixes, so a client-chosen id can never land on a session's scope, and the
    /// provider adds the user, so it can never reach another user's. Null when neither is available.</summary>
    internal static string VoiceTurnWsConversationId(string clientConversationId, string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(clientConversationId))
        {
            return $"voice-ws:{clientConversationId.Trim()}";
        }
        return string.IsNullOrWhiteSpace(sessionId) ? null : $"voice-ws-session:{sessionId}";
    }

    /// <summary>Stop button: cancels whatever generation is currently in flight for a thread (a single
    /// reply or every lane of a compare turn), so the model actually stops producing tokens server-side
    /// instead of just having the client stop listening. Plain HTTP, not WebSocket: after the request frame
    /// the chat WS endpoints keep exactly one receive outstanding (<c>WatchForDisconnectAsync</c>), only to
    /// notice the socket closing, and that receive must never be cancelled or shared, so a second in-band
    /// message on the same socket isn't a viable signal path; this is a separate call the client fires
    /// before it closes its socket.</summary>
    public static Task<JObject> LLMAssistantStopGeneration(Session session, string threadId)
    {
        // Thread ids are otherwise-unauthenticated strings (they can even appear in output paths), so
        // without this check any caller with PermChat could cancel another user's in-flight generation
        // by guessing/reusing their thread id. Ownership failure and "nothing was in flight" return the
        // identical shape on purpose: distinguishing them would turn this into a thread-id oracle.
        if (ThreadStorageService.GetThread(session.User, threadId) is null)
        {
            return Task.FromResult(new JObject { ["success"] = true, ["cancelled"] = false });
        }
        // A session working in the background (or waiting its turn) is stopped through its own service, which also drops what was queued for it.
        if (BackgroundTurnService.IsLive(session.User.UserID, threadId))
        {
            return BackgroundTurnService.StopAsync(session.User, threadId).ContinueWith(t => new JObject { ["success"] = true, ["cancelled"] = t.Result });
        }
        // An extraction still running after the reply (see MemoryExtractionService) is stopped too, and saves nothing.
        bool extraction = MemoryExtractionRegistry.Cancel(session.User.UserID, threadId);
        bool cancelled = GenerationCancellationRegistry.Cancel(threadId) || extraction;
        return Task.FromResult(new JObject { ["success"] = true, ["cancelled"] = cancelled });
    }

    /// <summary>Answers a tool call that is waiting for approval (a <c>tool_approval</c> event on the chat socket). <c>decision</c> is
    /// <c>allow</c> (this call), <c>allow_chat</c> (this call, and the tool for the rest of the chat) or <c>deny</c>. A separate request, not a
    /// message on the chat socket, because that socket's one outstanding receive only watches for it closing. Only the user the request
    /// was made for can answer it; an unknown, finished or someone else's id all give the same reply.</summary>
    public static Task<JObject> LLMAssistantResolveToolApproval(Session session, string approvalId, string decision)
    {
        string answer = (decision ?? "").Trim().ToLowerInvariant();
        if (!ToolApprovals.Answers.Contains(answer))
        {
            return Task.FromResult(new JObject { ["success"] = false, ["error"] = "decision must be allow, allow_chat or deny." });
        }
        bool resolved = ToolApprovals.Pending.TryResolve(session.User.UserID, approvalId, answer);
        return Task.FromResult(new JObject { ["success"] = resolved, ["resolved"] = resolved });
    }

    /// <summary>Sends a chat message with streaming response over WebSocket. Server-authoritative:
    /// the thread is the source of truth for history. Request shape:
    /// <c>{ threadId: string (required), message: string, model?, temperature?, maxTokens?, loops?, instructionId?, media?, documents? }</c>.
    /// <c>documents</c> lists ids returned by <see cref="DocumentEndpoints.LLMAssistantUploadChatDocument"/>.
    /// <c>loops</c> is the recurrent-block pass count for a looped model such as Dory (1 to 4); omitted, the saved
    /// <c>loops</c> parameter and then the local backend's <c>RecurrentLoops</c> setting apply, and other models ignore it.
    /// The server loads the thread, appends the user message, builds the LLM input from the stored
    /// history, streams the response, and persists the assistant reply when done.</summary>
    public static async Task<JObject> LLMAssistantSendMessageWS(WebSocket socket, Session session, JObject rawInput)
    {
        // Whether the message is in the chat yet: a failure before that is a refusal (see Refuse).
        bool stored = false;
        // A refused message is never stored, so an image or video uploaded for it goes too (the page uploads again when it is sent again).
        JObject RefuseUnsent(string error)
        {
            if (rawInput["media"] is JArray { Count: > 0 })
            {
                MediaStorageService.DiscardUnsent(session.User, rawInput["threadId"]?.ToString(), rawInput["userMessageId"]?.ToString());
            }
            return Refuse(error);
        }
        try
        {
            string threadId = rawInput["threadId"]?.ToString();
            string message = rawInput["message"]?.ToString();
            // Client-generated user message id: persist under the same id the client rendered with so
            // subsequent edit/delete/fork can resolve it server-side.
            string userMessageId = rawInput["userMessageId"]?.ToString();
            if (string.IsNullOrEmpty(threadId))
            {
                return Refuse("threadId is required. Call LLMAssistantCreateThread first.");
            }
            if (string.IsNullOrEmpty(message))
            {
                return RefuseUnsent("message is required.");
            }
            using IDisposable workspaceLease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, rawInput["expectedWorkspace"]?.Type == JTokenType.Null ? null : rawInput["expectedWorkspace"]?.ToString(), out string scopeError, requireCodeExpectation: true, expectedScope: rawInput["expectedScope"]?.ToString());
            if (workspaceLease is null) return RefuseUnsent(scopeError);
            // Attached documents are named by id; what the message holds about them is built from the user's own stored files, never taken from the request.
            (JArray documents, string documentError) = ChatDocuments.Resolve(session.User, rawInput[ChatDocuments.Field], DocumentCaps.From(SettingsService.GetMergedSettings(session.User)));
            if (documentError is not null)
            {
                return RefuseUnsent(documentError);
            }
            // A session still working in the background is stopped first (what it had is saved), so the user's message lands after it and not before its partial reply.
            // Reports from sessions that finished since the last turn go in just before the message, where the model reads them with it.
            if (BackgroundTurnService.IsLive(session.User.UserID, threadId))
            {
                await BackgroundTurnService.StopAsync(session.User, threadId);
            }
            using IDisposable executionLease = WorkspaceOperationCoordinator.TryBeginExecution(session.User, threadId, out string executionError);
            if (executionLease is null)
            {
                JObject refusal = RefuseUnsent(executionError);
                if (executionError == WorkspaceOperationCoordinator.PhysicalScopeBusy)
                    refusal["workspaceBlocker"] = WorkspaceOperationCoordinator.PhysicalBlocker(session.User, ThreadStorageService.GetThread(session.User, threadId));
                return refusal;
            }
            SessionManager.DeliverReports(session.User, threadId);
            // Append the user message to the thread BEFORE generation so it persists even if generation
            // fails or the client disconnects mid-stream. In the branch model this hangs off the current
            // active leaf. Image attachments are persisted as URLs (uploaded earlier), never base64.
            JObject userMsg = new() { ["role"] = Roles.User, ["content"] = message };
            if (!string.IsNullOrEmpty(userMessageId))
            {
                userMsg["id"] = userMessageId;
            }
            if (rawInput["media"] is JArray mediaArr && mediaArr.Count > 0)
            {
                userMsg["media"] = mediaArr.DeepClone();
            }
            if (documents is not null)
            {
                userMsg[ChatDocuments.Field] = documents;
            }
            if (ThreadStorageService.AppendMessage(session.User, threadId, userMsg) is null)
            {
                return RefuseUnsent($"Chat '{threadId}' not found.");
            }
            stored = true;
            // AppendMessage fills in the id when the client didn't supply one; capture it as the explicit
            // parent for compare lanes (so both replies become siblings of this exact user turn).
            string parentUserId = userMsg["id"]?.ToString();
            OnboardingService.NoteMessage(session.User);
            // Compare mode: `models` is an array of { model, device?, assistantMessageId? }. Two-or-more
            // entries fan the same prompt out to each model side-by-side. Otherwise the normal single path.
            JArray compareModels = rawInput["models"] as JArray;
            if (compareModels is not null && compareModels.Count >= 2)
            {
                await StreamCompareForThread(socket, session, threadId, parentUserId, rawInput, compareModels);
            }
            else
            {
                await StreamReplyForThread(socket, session, threadId, rawInput, executionLease.Dispose);
            }
            return null;
        }
        catch (Exception ex)
        {
            return stored ? Fail(ex.Message) : RefuseUnsent(ex.Message);
        }
    }

    /// <summary>Edits a user message into a NEW branch and streams a fresh reply. The original message and
    /// the subtree beneath it are kept as a sibling branch (switchable via the pager); the edited copy
    /// becomes the active branch. WS, same streaming protocol as <see cref="LLMAssistantSendMessageWS"/>.
    /// Request: <c>{ threadId, messageId (edited message), content, userMessageId (id for the new branch
    /// node), assistantMessageId, model?, ... }</c>.</summary>
    public static async Task<JObject> LLMAssistantEditMessageWS(WebSocket socket, Session session, JObject rawInput)
    {
        bool takenUp = false;
        try
        {
            string threadId = rawInput["threadId"]?.ToString();
            string messageId = rawInput["messageId"]?.ToString();
            string content = rawInput["content"]?.ToString();
            string userMessageId = rawInput["userMessageId"]?.ToString();
            if (string.IsNullOrEmpty(threadId)) { return Refuse("threadId is required."); }
            if (string.IsNullOrEmpty(messageId)) { return Refuse("messageId is required."); }
            if (content is null) { return Refuse("content is required."); }
            using IDisposable workspaceLease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, rawInput["expectedWorkspace"]?.Type == JTokenType.Null ? null : rawInput["expectedWorkspace"]?.ToString(), out string scopeError, requireCodeExpectation: true, expectedScope: rawInput["expectedScope"]?.ToString());
            if (workspaceLease is null) return Refuse(scopeError);
            JObject thread = ThreadStorageService.GetThread(session.User, threadId);
            if (thread is null) { return Refuse($"Chat '{threadId}' not found."); }
            if (MessageActions.Find(thread, messageId) is null) { return Refuse($"Message '{messageId}' not found in thread."); }
            // A session still working in the background is stopped first (what it had is saved), so it cannot append to the branch made here. Only a request that can be carried out stops it.
            await BackgroundTurnService.StopAsync(session.User, threadId);
            using IDisposable executionLease = WorkspaceOperationCoordinator.TryBeginExecution(session.User, threadId, out string executionError);
            if (executionLease is null) return Refuse(executionError);
            // Read again: stopping saved what the turn had.
            JObject original = MessageActions.Find(ThreadStorageService.GetThread(session.User, threadId), messageId);
            if (original is null) { return Refuse($"Message '{messageId}' not found in thread."); }
            // Build the edited sibling: same role, new content, carry the original's media and documents.
            JObject edited = new() { ["role"] = original["role"]?.ToString() ?? Roles.User, ["content"] = content };
            if (!string.IsNullOrEmpty(userMessageId)) { edited["id"] = userMessageId; }
            if (original["media"] is JArray om && om.Count > 0) { edited["media"] = om.DeepClone(); }
            if (ChatDocuments.HasDocuments(original)) { edited[ChatDocuments.Field] = original[ChatDocuments.Field].DeepClone(); }
            edited["editedAt"] = DateTime.UtcNow.ToString("o");
            edited["editedFrom"] = messageId;
            if (ThreadStorageService.AddBranch(session.User, threadId, messageId, edited) is null)
            {
                return Refuse("Failed to create edit branch.");
            }
            takenUp = true;
            OnboardingService.NoteMessage(session.User);
            await StreamReplyForThread(socket, session, threadId, rawInput, executionLease.Dispose);
            return null;
        }
        catch (Exception ex)
        {
            return takenUp ? Fail(ex.Message) : Refuse(ex.Message);
        }
    }

    /// <summary>Regenerates an assistant reply as a NEW sibling branch (the previous reply stays switchable
    /// via the pager) and streams it. A user message's id answers that message instead (a retry after a request that saved no reply). WS.
    /// Request: <c>{ threadId, messageId (the reply to regenerate, or the user message to answer), assistantMessageId, model?, ... }</c>.</summary>
    public static async Task<JObject> LLMAssistantRegenerateWS(WebSocket socket, Session session, JObject rawInput)
    {
        bool takenUp = false;
        try
        {
            string threadId = rawInput["threadId"]?.ToString();
            string messageId = rawInput["messageId"]?.ToString();
            if (string.IsNullOrEmpty(threadId)) { return Refuse("threadId is required."); }
            if (string.IsNullOrEmpty(messageId)) { return Refuse("messageId is required."); }
            using IDisposable workspaceLease = WorkspaceOperationCoordinator.TryBegin(session.User, threadId, rawInput["expectedWorkspace"]?.Type == JTokenType.Null ? null : rawInput["expectedWorkspace"]?.ToString(), out string scopeError, requireCodeExpectation: true, expectedScope: rawInput["expectedScope"]?.ToString());
            if (workspaceLease is null) return Refuse(scopeError);
            JObject thread = ThreadStorageService.GetThread(session.User, threadId);
            if (thread is null) { return Refuse($"Chat '{threadId}' not found."); }
            if (!MessageActions.TryResolveReplyPoint(thread, messageId, out _, out string error)) { return Refuse(error); }
            // A session still working in the background is stopped first (what it had is saved), so its reply cannot land beside the new one. Only a request that can be carried out stops it.
            await BackgroundTurnService.StopAsync(session.User, threadId);
            using IDisposable executionLease = WorkspaceOperationCoordinator.TryBeginExecution(session.User, threadId, out string executionError);
            if (executionLease is null) return Refuse(executionError);
            // Read again: stopping saved what the turn had.
            if (!MessageActions.TryResolveReplyPoint(ThreadStorageService.GetThread(session.User, threadId), messageId, out string replyTo, out error)) { return Refuse(error); }
            if (rawInput["finishReply"]?.Type == JTokenType.Boolean && rawInput.Value<bool>("finishReply"))
            {
                thread = ThreadStorageService.GetThread(session.User, threadId);
                if (thread?.Value<string>("activeLeafId") != messageId || !MessageActions.CanFinishReply(MessageActions.Find(thread, messageId)))
                {
                    return Refuse("The completed tool result is no longer the last message. Reload the chat.");
                }
                replyTo = messageId;
            }
            // Move the active leaf to the turn being answered; the streamed reply appends as a new child of it.
            if (ThreadStorageService.SetActiveLeaf(session.User, threadId, replyTo) is null)
            {
                return Refuse("Failed to set branch point.");
            }
            takenUp = true;
            OnboardingService.NoteMessage(session.User);
            await StreamReplyForThread(socket, session, threadId, rawInput, executionLease.Dispose);
            return null;
        }
        catch (Exception ex)
        {
            return takenUp ? Fail(ex.Message) : Refuse(ex.Message);
        }
    }

    /// <summary>Shared streaming tail. Resolves assistant/instructions/params/tools, builds the LLM input
    /// from the thread's ACTIVE branch, and streams the reply. Callers must have already put the thread in
    /// the desired state (user turn appended for send, edited sibling branched for edit, active leaf moved
    /// for regenerate).</summary>
    private static async Task StreamReplyForThread(WebSocket socket, Session session, string threadId, JObject rawInput, Action releaseExecution)
    {
        string assistantMessageId = rawInput["assistantMessageId"]?.ToString();
        string model = rawInput["model"]?.ToString();
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        string approvalMode = ResolveApprovalMode(rawInput, thread);
        SaveApprovalModeIfChanged(session, threadId, thread, approvalMode);
        if (thread is null)
        {
            await SendWsError(socket, $"Chat '{threadId}' not found.");
            return;
        }
        // Registered before the setup below (not just before streaming): a model-cache-miss lookup or a
        // slow tool resolution can each take a while, and a Stop clicked during that window needs
        // somewhere to land. Setup itself isn't interruptible mid-call, but registering early means Stop
        // is at least observed, and the check right before streaming turns that into a fast, clean bail
        // instead of ignoring the Stop and running the full generation anyway.
        // The reply is registered (and a session shown as working) for as long as it lasts; see TurnScope.
        TurnScope scope = TurnScope.Begin(session, threadId, thread);
        CancellationTokenSource cts = scope.Cts;
        bool stopped;
        // This turn's own extraction slot (reserved once the reply is over); the socket-close hook below cancels this one and no other, so a late close of this turn never stops a later turn's.
        MemoryExtractionSlot memorySlot = null;
        try
        {
            InstructionPreview inspection = WantsInstructions(session, thread, rawInput) ? new(session.User) : null;
            PreparedTurn prepared = await TurnSetupService.PrepareAsync(session, threadId, thread, rawInput, frame => SendWsFrame(socket, frame), cts.Token, approvalMode: approvalMode, preview: inspection);
            if (prepared is null)
            {
                // Stopped during setup, before a single token was ever requested: nothing to persist.
                scope.MarkIdle();
                return;
            }
            // Only the initiating socket gets this snapshot. It is never written to the thread or a shared log.
            if (inspection is not null)
            {
                await SendWsFrame(socket, new JObject { ["instructions"] = inspection.Snapshot(prepared.Input, prepared.AssistantId, prepared.Budget) });
            }
            CancelToolTurnOnClose(socket, cts, prepared.EnabledTools.Count > 0, () => memorySlot?.Cancel());
            if (prepared.ToolsUnsupportedModel is not null)
            {
                await SendWsFrame(socket, new JObject { ["toolsUnsupported"] = prepared.ToolsUnsupportedModel });
            }
            if (prepared.MessageLimitOmitted > 0)
            {
                await SendWsFrame(socket, new JObject { ["contextMessageLimit"] = prepared.MessageLimitOmitted });
            }
            await LLMStreamHelper.StreamToWebSocket(socket, prepared.Input, session, threadId, prepared.AssistantId, ct: cts.Token, clientAssistantMessageId: assistantMessageId, approvalMode: prepared.ApprovalMode,
                messageLimitOmitted: prepared.MessageLimitOmitted, windowOmitted: prepared.HistoryOverflowMessages, expectedScope: rawInput["expectedScope"]?.ToString());
        }
        catch
        {
            scope.MarkFailed();
            throw;
        }
        finally
        {
            // Whether the user asked to stop is only knowable before the source is disposed (see TurnScope.End).
            stopped = scope.End();
        }
        if (!stopped)
        {
            // Skip auto-titling after a stopped reply: MaybeGenerateTitleAsync starts a new, uncancellable
            // generation (LLMDispatcher.Generate, no token), and running it right after Stop would silently
            // start more model work the instant the user asked for it to stop.
            // The automatic memory extractor (off unless the user turned it on) is reserved now, before the title is made, so a Stop, a closed socket or a new reply during the title already reaches it;
            // with the socket already closed there is nobody to show a notice to, so it does not run at all. See MemoryExtractionService.
            memorySlot = MemoryExtractionRegistry.ReserveIfOpen(socket.State == WebSocketState.Open, session.User.UserID, threadId);
            try
            {
                // The reply and its tools have finished. Let the next turn cancel this slot even during
                // titling. The caller's using still releases the idempotent lease on every early exit.
                releaseExecution();
                await MaybeGenerateTitleAsync(socket, session, threadId, model);
                // The reply is already delivered. The extractor runs after the title, on the reserved slot; the socket is awaited only so it stays open to carry the notice.
                if (memorySlot is not null)
                {
                    await MemoryExtractionService.RunAfterTurnAsync(session, threadId, model, frame => SendWsFrame(socket, frame), memorySlot);
                }
            }
            finally
            {
                memorySlot?.Dispose();
            }
        }
    }

    /// <summary>Claude/ChatGPT-style auto-titling: right after a chat's first exchange, asks the model
    /// for a short title and replaces the raw-first-message fallback with it. No-ops once the title has
    /// been claimed (by a prior attempt or a manual rename; see <see cref="ThreadStorageService.NeedsGeneratedTitle"/>),
    /// and never throws into the caller; a failed title generation just leaves the fallback title in place.</summary>
    private static async Task MaybeGenerateTitleAsync(WebSocket socket, Session session, string threadId, string model)
    {
        try
        {
            // Claim immediately (before the LLM call) so a slow/failed generation can't be retried forever
            // by the next message in the same exchange, and so it can never race a manual rename backwards.
            // The check and the claim are one change under the thread write lock, as is the title written afterwards: the LLM call
            // takes seconds, and a whole-thread save after it would overwrite what changed meanwhile (a pin, a message, a rename).
            string userText = null;
            string replyText = null;
            string titleBefore = null;
            JObject claimed = ThreadStorageService.Mutate(session.User, threadId, t =>
            {
                if (!ThreadStorageService.NeedsGeneratedTitle(t))
                {
                    return false;
                }
                ThreadStorageService.MarkTitleClaimed(t);
                List<JObject> active = ThreadStorageService.GetActivePath(t);
                userText = active[0]?["content"]?.ToString();
                replyText = active[1]?["content"]?.ToString();
                titleBefore = t["title"]?.ToString();
                return true;
            });
            if (claimed is null || string.IsNullOrWhiteSpace(userText))
            {
                return;
            }
            string titleModel = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
            ILLMProvider provider = await LLMDispatcher.GetProvider(new ExtendedLLMInput { Model = titleModel, RequestSession = session });
            // A provider that keeps one conversation's state per model (the local engine) names the chat from the message itself: a title request would cost the chat's next turn a full prefill.
            string title = provider.TitlesFromModel ? await GenerateChatTitle(userText, replyText, titleModel, session) : TitleFromMessage(userText);
            bool written = false;
            if (!string.IsNullOrWhiteSpace(title))
            {
                // Only if nobody renamed the chat while the model was thinking.
                ThreadStorageService.Mutate(session.User, threadId, t =>
                {
                    if (t["title"]?.ToString() != titleBefore)
                    {
                        return false;
                    }
                    t["title"] = title;
                    written = true;
                    return true;
                });
            }
            // The page is told only of a title that was saved: after a rename in the meantime it keeps the user's.
            if (written && socket.State == WebSocketState.Open)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(new JObject { ["titleUpdated"] = title, ["threadId"] = threadId }.ToString(Newtonsoft.Json.Formatting.None));
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            Logs.Debug($"[LLMAssistant] Auto-title generation failed for chat {threadId}: {ex.Message}");
        }
    }

    /// <summary>A chat title from the user's first message with no model call: its first line of prose (code fences and attachment notes skipped), cut at a word
    /// boundary to at most <see cref="MessageTitleMaxWords"/> words and <see cref="MessageTitleMaxChars"/> characters, without trailing punctuation. Null when the
    /// message has no such line, which leaves the chat's fallback title.</summary>
    internal static string TitleFromMessage(string userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            return null;
        }
        bool inFence = false;
        foreach (string raw in userText.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence || line.Length == 0 || line.StartsWith("[Attached ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string[] words = line.TrimStart('#', '>', '-', '*', ' ').Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder title = new();
            foreach (string word in words.Take(MessageTitleMaxWords))
            {
                if (title.Length + word.Length + 1 > MessageTitleMaxChars)
                {
                    break;
                }
                title.Append(title.Length > 0 ? " " : "").Append(word);
            }
            string cleaned = title.ToString().TrimEnd('.', ',', ';', ':', '!', '?', ' ');
            if (cleaned.Length == 0 && words.Length > 0)
            {
                // One word longer than the cap.
                cleaned = words[0][..Math.Min(words[0].Length, MessageTitleMaxChars)];
            }
            return cleaned.Length > 0 ? cleaned : null;
        }
        return null;
    }

    /// <summary>The most words <see cref="TitleFromMessage"/> keeps.</summary>
    public const int MessageTitleMaxWords = 8;

    /// <summary>The most characters <see cref="TitleFromMessage"/> keeps.</summary>
    public const int MessageTitleMaxChars = 60;

    /// <summary>The token cap for a generated chat title: a title is 3-6 words, so this is deliberately far below the
    /// chat's <see cref="ExtendedLLMInput.DefaultMaxTokens"/>.</summary>
    public const int TitleMaxTokens = 20;

    /// <summary>The temperature for a generated chat title: a little below the chat default, for a steadier short phrase.</summary>
    public const double TitleTemperature = 0.7;

    /// <summary>Asks the LLM for a short (3-6 word) chat title from the first exchange. Returns null on
    /// any failure or if the model ignores the format and returns something unusably long. The request is sent for <paramref name="session"/>, as the reply was.</summary>
    internal static async Task<string> GenerateChatTitle(string userText, string replyText, string model, Session session)
    {
        const string system = "You write extremely short titles for chat conversations, in the style of Claude.ai or ChatGPT's auto-generated chat names. Reply with ONLY the title: 3-6 words, no quotes, no trailing punctuation, no preamble like \"Title:\".";
        string prompt = $"User: {Truncate(userText, 400)}";
        if (!string.IsNullOrWhiteSpace(replyText))
        {
            prompt += $"\nAssistant: {Truncate(replyText, 400)}";
        }
        ExtendedLLMInput input = ExtendedLLMInput.Create(prompt, system, model);
        input.MaxTokens = TitleMaxTokens;
        input.Temperature = TitleTemperature;
        input.RequestSession = session;
        string raw = await LLMDispatcher.Generate(input);
        return CleanGeneratedTitle(raw);
    }

    /// <summary>Reasoning models spend the whole 20-token budget "thinking out loud" ("Okay, let's tackle this.
    /// The user wants a short title..."); that is never a title.</summary>
    private static readonly System.Text.RegularExpressions.Regex ReasoningLead = new(@"^(okay|ok|alright|hmm|let me|let's|lets|so,|first,|i need|i should|the user|user wants|looking at)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Thinking-aloud text opens like prose AND is long or talks about the task itself; a real title that
    /// merely starts with "Let's" or "First," ("Let's Build a Snake Game") is short and has neither.</summary>
    private static bool LooksLikeReasoning(string text)
    {
        return ReasoningLead.IsMatch(text) && (text.Length > 50 || ReasoningTopic.IsMatch(text));
    }

    private static readonly System.Text.RegularExpressions.Regex ReasoningTopic = new(@"\b(user|title|conversation|i need|i should|i'll|let me)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Turns raw model output into a usable chat title, or null when it isn't one. Small models return
    /// junk like `Assistant: **"Something`, and reasoning models return their thinking: strip think blocks,
    /// take the first line, drop label prefixes / markdown / quotes, and reject what is left if unusable.</summary>
    internal static string CleanGeneratedTitle(string raw)
    {
        string cleaned = System.Text.RegularExpressions.Regex.Replace(raw ?? "", @"<think>[\s\S]*?</think>|<think>[\s\S]*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        cleaned = cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault("").Trim();
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"^(title|chat title|assistant|answer)\s*[:\-]\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        cleaned = cleaned.Replace("**", "").Replace("`", "").Trim().Trim('"', '\'', '*', '_', '.', ' ', '\u201C', '\u201D');
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ");
        if (cleaned.Length is < 3 or > 80 || !cleaned.Any(char.IsLetter) || LooksLikeReasoning(cleaned))
        {
            return null;
        }
        return cleaned;
    }

    /// <summary>Truncates text to at most <paramref name="maxLen"/> chars, on a clean boundary.</summary>
    private static string Truncate(string text, int maxLen)
    {
        return string.IsNullOrEmpty(text) || text.Length <= maxLen ? text : text[..maxLen] + "…";
    }

    /// <summary>Whether tool-calling is active for this thread: an explicit per-thread override (set via
    /// <see cref="ThreadEndpoints.LLMAssistantSetThreadToolsEnabled"/>) wins; otherwise falls back to the
    /// resolved assistant's master switch. Callers must pass an empty tools list when this is false so
    /// tools are never attached to the request; small local GGUF models get confused by tool descriptions
    /// they should not see.</summary>
    internal static bool EffectiveToolsEnabled(JObject thread, string assistantId, JObject settings, User user)
    {
        if (thread["toolsEnabled"]?.Type == JTokenType.Boolean)
        {
            return thread["toolsEnabled"].Value<bool>();
        }
        return AssistantResolver.Resolve(assistantId, user, settings).ToolsEnabled;
    }

    /// <summary>The enabled tools as a request offers them: each tool's handler may enrich its definition for this user.</summary>
    internal static List<JObject> OfferedTools(List<JObject> enabledTools, Session session, string assistantId, JObject settings = null)
    {
        List<JObject> offered = [];
        foreach (JObject tool in enabledTools ?? [])
        {
            ToolHandler handler = ToolRegistryService.GetHandler(tool["handlerId"]?.ToString());
            offered.Add(handler is null ? tool : handler.EnrichForTurn(tool, session, assistantId, settings));
        }
        return offered;
    }

    /// <summary>Puts the enabled tools on the request, as <see cref="OfferedTools"/> gives them (<paramref name="offered"/> when the caller already has that list), and a forced tool
    /// is kept only when it is one of the enabled tools. The model learns the tools from the request itself; the engine writes the
    /// tool prompt for templates that have no tools slot.</summary>
    internal static void AttachTools(ExtendedLLMInput input, List<JObject> enabledTools, Session session, string assistantId, string forceToolId, List<JObject> offered = null)
    {
        if (enabledTools is null || enabledTools.Count == 0)
        {
            return;
        }
        input.Tools = offered ?? OfferedTools(enabledTools, session, assistantId);
        // The enabled tool's own id: the local engine refuses a forced name that differs from the offered one, even in case.
        string forcedId = string.IsNullOrEmpty(forceToolId) ? null
            : enabledTools.Select(t => t["id"]?.ToString()).FirstOrDefault(id => string.Equals(id, forceToolId, StringComparison.OrdinalIgnoreCase));
        if (forcedId is not null)
        {
            input.ForceToolId = forcedId;
        }
    }

    /// <summary>Streams two-or-more models concurrently against the same user turn (side-by-side compare).
    /// Each lane builds its own input from the SAME active-branch history, streams over one shared socket
    /// (events tagged with <c>lane</c>, writes serialized), and persists its reply as a sibling child of the
    /// user message (<paramref name="parentUserId"/>) tagged with a shared <c>groupId</c>. Lane 0 becomes the
    /// active leaf so the thread has a definite path; the user picks a winner via "Keep this one".
    /// <para>Concurrency: all lanes stream in parallel so both models load and generate at the same time.
    /// The backend is responsible for VRAM contention if two large local models don't both fit.</para></summary>
    private static async Task StreamCompareForThread(WebSocket socket, Session session, string threadId, string parentUserId, JObject rawInput, JArray modelsArr)
    {
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null)
        {
            await SendWsError(socket, $"Chat '{threadId}' not found.");
            return;
        }
        string assistantId = thread["assistantId"]?.ToString();
        JObject settings = SettingsService.GetMergedSettings(session.User);
        if (string.IsNullOrEmpty(assistantId))
        {
            assistantId = AssistantService.GetActiveAssistantId(settings, session.User);
        }
        string instructionId = rawInput["instructionId"]?.ToString();
        string forceToolId = rawInput["forceToolId"]?.ToString();
        double temperature = rawInput["temperature"]?.Value<double>() ?? -1;
        int maxTokens = rawInput["maxTokens"]?.Value<int>() ?? -1;
        long seed = rawInput["seed"]?.Value<long>() ?? -1;
        int loops = ReadPositiveInt(rawInput, "loops");
        bool? enableThinking = ReadOptionalBool(rawInput, "enableThinking");
        string approvalMode = ResolveApprovalMode(rawInput, thread);
        SaveApprovalModeIfChanged(session, threadId, thread, approvalMode);
        // Build the active-branch history ONCE; it's identical for every lane (same prompt, same context).
        // Each lane gets its own ExtendedLLMInput (its own model, device and tool rounds). Attached documents are fitted to the smallest window among the models.
        int smallestWindow = await ChatDocuments.SmallestWindowAsync(session, thread, modelsArr.Select(e => e is JObject lane ? lane["model"]?.ToString() : e?.ToString()), settings);
        List<ChatMessageData> baseHistory = BuildHistoryWithMessageLimit(thread, settings, rawInput, out int messageLimitOmitted, session.User, smallestWindow);
        JObject resolvedParams = AssistantService.ResolveParameters(assistantId, settings, session.User);
        bool toolsOn = EffectiveToolsEnabled(thread, assistantId, settings, session.User);
        List<JObject> enabledTools = toolsOn
            ? ToolRegistryService.GetEnabledTools(assistantId, settings, session.User)
            : [];
        enabledTools = CodeModeService.WithCodeTools(enabledTools, thread, settings, session.User);
        enabledTools = PromptAssetService.WithSkillTool(enabledTools, thread, settings, session.User, toolsOn);
        enabledTools = RecallHistoryTool.WithRecallTool(enabledTools, thread, settings, session.User, toolsOn);
        // The code-mode turn note (approval mode, unchecked changes) is made for each lane, with the mode that lane really runs in (see RunLane).
        SemaphoreSlim sendLock = new(1, 1);
        // Parse lane descriptors: each is { model, device?, assistantMessageId? }.
        List<(string Model, string Device, int BackendId, string AssistantMessageId)> lanes = [];
        foreach (JToken entry in modelsArr)
        {
            string model = entry is JObject eo ? eo["model"]?.ToString() : entry?.ToString();
            if (string.IsNullOrEmpty(model))
            {
                continue;
            }
            string device = (entry as JObject)?["device"]?.ToString();
            // Optional pinned backend instance (the lane's chosen GPU/device); -1 = any owner.
            int backendId = (entry as JObject)?["backendId"]?.Value<int?>() ?? -1;
            string amid = (entry as JObject)?["assistantMessageId"]?.ToString();
            lanes.Add((model, device, backendId, amid));
        }
        if (lanes.Count < 2)
        {
            await SendWsError(socket, "Compare mode needs at least two models.");
            return;
        }

        // One shared source for the whole turn: Stop should kill every lane at once, not just one.
        CancellationTokenSource cts = GenerationCancellationRegistry.Begin(threadId);

        // The notes for this turn are chosen once for all the lanes (and the message embedded once), so every model sees the same ones; nothing runs until a lane's instruction uses them.
        Lazy<Task<MemoryRecallRequest>> sharedRecall = new(() => MemoryService.PrepareRecallAsync(session, thread, false, cts.Token));

        async Task RunLane(int lane)
        {
            (string Model, string Device, int BackendId, string AssistantMessageId) L = lanes[lane];
            try
            {
                // cts is registered (Begin, above) before this task ever starts, so a Stop that lands
                // during this lane's own setup (model lookup, tool resolution) is observed here instead
                // of being silently ignored: the check right before StreamToWebSocket turns it into a
                // fast bail for this lane rather than starting the model anyway.
                LLMModelInfo modelInfo = await LLMModelLookup.GetByIdAsync(L.Model, session);
                string systemPrompt = await ResolveInstructionForTurnAsync(instructionId, assistantId, settings, session, thread, false, cts.Token, modelInfo, sharedRecall);
                systemPrompt += CharacterSheet.Guidance(settings["assistants"]?[assistantId] as JObject, instructionId, thread);
                // Each lane gets the chat-model style of its own model (the same call as a single-model turn makes in TurnSetupService).
                systemPrompt = (await LlmAddendumService.ApplyAsync(systemPrompt, session, settings, assistantId, instructionId, L.Model, modelInfo, enabledTools.Count > 0)).Prompt;
                // The code-mode preamble, sized to this lane's own model.
                systemPrompt = CodeModePromptService.Append(systemPrompt, session.User, thread, enabledTools, modelInfo, ContextWindowService.Resolve(modelInfo, settings, thread));
                bool roleplay = AssistantResolver.Resolve(assistantId, session.User, settings).Roleplay;
                systemPrompt += TurnSetupService.RoleplayGuidance(thread, roleplay);
                systemPrompt = PromptAssetService.AppendIndex(systemPrompt, enabledTools, session.User, thread);
                systemPrompt = ProjectInstructionsService.Append(systemPrompt, session.User, thread, enabledTools, ContextWindowService.Resolve(modelInfo, settings, thread), rawInput["expectedScope"]?.ToString());
                systemPrompt = WorkingMemoryService.Append(systemPrompt, session.User, thread);
                // This lane's own turn note: the mode its gate runs in, which a model without tool calling does not get Auto or Plan for (see ApprovalPolicy.ForModel).
                string laneNote = CodeModePromptService.TurnNoteFor(session.User, thread, enabledTools, ApprovalPolicy.ForModel(approvalMode, enabledTools.Count > 0, modelInfo?.SupportsTools));
                ModelContextProfile laneProfile = ContextProfileService.Resolve(L.Model, settings, thread);
                int replyTokens = ReplyTokens(modelInfo, resolvedParams, maxTokens);
                laneProfile = ContextProfileService.WithReplyReservation(laneProfile, L.Model, settings, thread, replyTokens);
                int laneWindow = ContextWindowService.Resolve(modelInfo, settings, thread);
                double ratio = TokenCalibrationService.RatioFor(session.User, L.Model);
                long fixedTokens = CompactionPlanner.Tokens(systemPrompt, ratio) + (long)Math.Ceiling(ContextWindowService.ToolDefinitionChars(OfferedTools(enabledTools, session, assistantId)) * ratio);
                List<ChatMessageData> laneHistory = CodeModePromptService.WithTurnNote(baseHistory, laneNote);
                laneHistory = CodeModePromptService.WithTurnNote(laneHistory, TurnSetupService.RoleplayTurnNote(thread, roleplay));
                (List<ChatMessageData> fittedHistory, int omitted) = FitCompareHistory(laneHistory, TurnSetupService.LeadsWithSummary(thread), laneWindow, laneProfile, fixedTokens, ratio, ContextProfileService.HasWorkingWindow(L.Model, settings, thread));
                laneHistory = TurnSetupService.FilterMedia(fittedHistory, modelInfo, laneProfile, omitted > 0, out _);
                if (omitted > 0)
                {
                    await SendJsonLane(socket, sendLock, lane, new JObject { ["contextTrimmed"] = omitted });
                }
                if (messageLimitOmitted > 0)
                {
                    await SendJsonLane(socket, sendLock, lane, new JObject { ["contextMessageLimit"] = messageLimitOmitted });
                }
                ExtendedLLMInput input = ExtendedLLMInput.CreateFromHistory(laneHistory, systemPrompt, L.Model, session.User, laneProfile.ToolReplayChars);
                input.RequestSession = session;
                input.ConversationId = ThreadConversationId(threadId);
                input.BackendId = L.BackendId;
                input.Device = L.Device;
                input.EnableThinking = enableThinking;
                input.ThinkingEffort = rawInput.Value<string>("thinkingEffort");
                ApplyParameters(input, resolvedParams, temperature, replyTokens, seed, loops, ReadTopP(rawInput));
                AttachTools(input, enabledTools, session, assistantId, forceToolId);
                if (cts.IsCancellationRequested)
                {
                    return;
                }
                if (WantsInstructions(session, thread, rawInput))
                {
                    InstructionPreview inspection = new(session.User, settings);
                    inspection.Describe(assistantId, instructionId, modelInfo, session.User);
                    await SendJsonLane(socket, sendLock, lane, new JObject { ["instructions"] = inspection.Snapshot(input, assistantId) });
                }
                if (TurnSetupService.ToolsUnsupportedBy(modelInfo, enabledTools) is string unsupported)
                {
                    await SendJsonLane(socket, sendLock, lane, new JObject { ["toolsUnsupported"] = unsupported });
                }
                await LLMStreamHelper.StreamToWebSocket(socket, input, session, threadId, assistantId,
                    clientAssistantMessageId: L.AssistantMessageId,
                    lane: lane, sendLock: sendLock, parentMessageId: parentUserId,
                    compareGroupId: parentUserId, deviceLabel: L.Device, setActiveLeaf: lane == 0,
                    ct: cts.Token, approvalMode: ApprovalPolicy.ForModel(approvalMode, enabledTools.Count > 0, modelInfo?.SupportsTools),
                    messageLimitOmitted: messageLimitOmitted, windowOmitted: omitted, expectedScope: rawInput["expectedScope"]?.ToString());
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // Stopped, not failed: no lane-tagged error frame for this one.
            }
            catch (Exception ex)
            {
                // Isolate a lane failure; the other lane(s) must keep streaming. Surface as a lane-tagged error.
                Logs.Error($"[LLMAssistant] Compare lane {lane} ({L.Model}) failed: {ex.Message}");
                await SendJsonLane(socket, sendLock, lane, new JObject { ["error"] = ex.Message });
            }
        }

        CancelToolTurnOnClose(socket, cts, enabledTools.Count > 0);
        try
        {
            if (!cts.IsCancellationRequested && CodeModeService.MissingCodeTools(toolsOn, thread, session.User, enabledTools))
            {
                await SendJsonLane(socket, sendLock, 0, new JObject { ["codeToolsMissing"] = true });
            }
            await Task.WhenAll(Enumerable.Range(0, lanes.Count).Select(RunLane));
        }
        finally
        {
            GenerationCancellationRegistry.End(threadId, cts);
        }
    }

    /// <summary>Sends a single lane-tagged frame (used for lane-scoped errors raised outside the stream helper).</summary>
    private static async Task SendJsonLane(WebSocket socket, SemaphoreSlim sendLock, int lane, JObject data)
    {
        if (socket.State != WebSocketState.Open)
        {
            return;
        }
        data["lane"] = lane;
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(data.ToString(Newtonsoft.Json.Formatting.None));
        await sendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        finally
        {
            sendLock.Release();
        }
    }

    /// <summary>Small helper for pre-stream validation failures on the chat endpoints.</summary>
    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };

    /// <summary>The failure of a chat socket request that was turned down before it stored anything or took a turn up. <c>refused</c> tells the page that the message was not
    /// kept, so it goes back to the composer, and that a reply still being written in the chat goes on.</summary>
    private static JObject Refuse(string error) => new() { ["success"] = false, ["error"] = error, ["refused"] = true };

    /// <summary>Sends a single <c>{ "error": ... }</c> frame over the socket (mirrors the client's error
    /// handling) for failures that surface after streaming has begun.</summary>
    private static async Task SendWsError(WebSocket socket, string error)
    {
        if (socket.State == WebSocketState.Open)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(new JObject { ["error"] = error }.ToString(Newtonsoft.Json.Formatting.None));
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }

    /// <summary>Reads stored thread messages, applies maxContextMessages truncation.
    /// Source of truth is the saved thread; the client cannot inject fake history.
    /// Per-message <c>media</c> entries (URLs, persisted by the upload endpoint) are converted to
    /// <see cref="LLMMediaAttachment"/>s and propagated so vision-capable backends can pass them.
    /// <para>With a <paramref name="user"/>, the text of attached documents is put in front of the messages that carry them, as quoted data, within the room a window of
    /// <paramref name="contextWindow"/> tokens leaves (see <see cref="ChatDocuments.AddToHistory"/>).</para></summary>
    internal static (List<ChatMessageData> History, int Omitted) FitCompareHistory(List<ChatMessageData> history, bool summary, int window, ModelContextProfile profile, long fixedTokens, double ratio, bool enforceWindow = false)
    {
        long newest = history.Count > 0 ? TurnSetupService.MessageTokens(history[^1], profile.ToolReplayChars, ratio) : 0;
        if (enforceWindow && window > 0 && !ContextBudget.FixedFits(window, fixedTokens + newest + profile.ReserveOutputTokens))
        {
            throw new InvalidOperationException("The instructions, tools, newest message and reply reserve exceed the working context window. Lower Max Tokens or increase the window.");
        }
        List<ChatMessageData> fitted = TurnSetupService.FitHistory(history, summary, window, profile, fixedTokens, ratio);
        int omitted = history.Count - fitted.Count;
        if (omitted > 0)
        {
            fitted = TurnSetupService.FitHistory(history, summary, window, profile, fixedTokens + 128, ratio);
            omitted = history.Count - fitted.Count;
        }
        List<ChatMessageData> result = omitted > 0 ? TurnSetupService.WithOmittedNotice(TurnSetupService.JoinUserRuns(fitted), omitted) : history;
        if (enforceWindow && window > 0 && !ContextBudget.FixedFits(window, fixedTokens + profile.ReserveOutputTokens + result.Sum(m => (long)TurnSetupService.MessageTokens(m, profile.ToolReplayChars, ratio))))
        {
            throw new InvalidOperationException("The instructions, retained conversation and reply reserve exceed the working context window. Reduce them or increase the window.");
        }
        return (result, omitted);
    }

    internal static List<ChatMessageData> BuildHistoryFromThread(JObject thread, JObject settings, JObject rawInput, User user = null, int contextWindow = 0)
        => BuildHistoryWithMessageLimit(thread, settings, rawInput, out _, user, contextWindow);

    /// <summary>Builds the active history and reports messages omitted by the message limit after summary substitution.</summary>
    internal static List<ChatMessageData> BuildHistoryWithMessageLimit(JObject thread, JObject settings, JObject rawInput, out int messageLimitOmitted, User user = null, int contextWindow = 0)
    {
        List<ChatMessageData> history = [];
        // Branch model: the LLM only ever sees the ACTIVE path (root → active leaf), never off-path siblings.
        // A saved summary of the start of the conversation stands in for the messages it covers, when it still applies to this path.
        // The summary is matched against the path as saved (its fingerprint is of the saved text); the stubs of an old tool result apply to what is sent.
        List<JObject> savedPath = ThreadStorageService.GetActivePath(thread);
        CompactionRecord summary = CompactionPlanner.FindActive(thread, savedPath);
        List<JObject> sentPath = CompactionPlanner.Apply(CompactionPlanner.Pruned(savedPath, CompactionPlanner.PruneIndex(thread, savedPath)), summary);
        foreach (JObject msg in sentPath)
        {
            ChatMessageData entry = new()
            {
                Role = msg["role"]?.ToString() ?? Roles.User,
                Content = msg["content"]?.ToString() ?? ""
            };
            if (msg["toolCalls"] is JArray savedCalls && savedCalls.Count > 0)
            {
                entry.ToolCalls = [.. savedCalls.OfType<JObject>()];
            }
            if (msg["rounds"] is JArray savedRounds && savedRounds.Count > 0)
            {
                entry.Rounds = [.. savedRounds.OfType<JObject>()];
            }
            if (msg["media"] is JArray mediaArr && mediaArr.Count > 0)
            {
                entry.Media = [];
                List<string> urlsForContext = [];
                foreach (JToken m in mediaArr)
                {
                    string url = m["url"]?.ToString();
                    if (string.IsNullOrEmpty(url))
                    {
                        continue;
                    }
                    // The kind comes from the saved mediaType; only a missing mediaType (older threads) defaults to image/png.
                    string mediaType = m["mediaType"]?.ToString();
                    LLMMediaAttachment att = new()
                    {
                        Type = "url",
                        Data = url,
                        MediaType = string.IsNullOrWhiteSpace(mediaType) ? "image/png" : mediaType
                    };
                    entry.Media.Add(att);
                    urlsForContext.Add($"[Attached {(att.IsVideo ? "video" : "image")} URL: {url}]");
                }
                // Inline the URL(s) as a system-style annotation so the LLM has the path
                // accessible as text; needed for tool calls like generate_image's initImage.
                // The LLM sees the image natively via vision; this just lets it *reference*
                // the URL string when chaining tools.
                if (urlsForContext.Count > 0)
                {
                    string suffix = string.Join("\n", urlsForContext);
                    entry.Content = string.IsNullOrEmpty(entry.Content) ? suffix : $"{entry.Content}\n\n{suffix}";
                }
            }
            history.Add(entry);
        }
        // The summary is what makes the dropped messages' content reachable, so the message-count limit never cuts it.
        bool leadsWithSummary = sentPath.Count > 0 && sentPath[0]["compaction"] is not null;
        List<ChatMessageData> sent = leadsWithSummary
            ? [history[0], .. TruncateHistory(history.GetRange(1, history.Count - 1), settings, rawInput)]
            : TruncateHistory(history, settings, rawInput);
        messageLimitOmitted = history.Count - sent.Count;
        if (user is not null)
        {
            ChatDocuments.AddToHistory(user, savedPath, summary, sentPath, history, sent, DocumentCaps.From(settings).Budget(contextWindow));
        }
        return sent;
    }

    /// <summary>Whether the conversation has grown to the configured share of the model's window, so that a reply would summarize its start first. Only looks: it makes no model call
    /// and writes nothing, which is what lets a dry run say "would compact" without doing it. <paramref name="toolTokens"/> (the offered tools' definitions) counts where no reply has reported
    /// the conversation's size. When only they make the chat due, the instructions and tools must leave room in the window (where they fill it by themselves, no summary would make the request fit),
    /// and what a summary would fold away must be at least as large as a summary may be (<see cref="CompactionService.SummaryMaxTokens"/>): folding less could make the request bigger, again and again.</summary>
    internal static bool CompactionDue(JObject thread, JObject settings, LLMModelInfo modelInfo, string systemPrompt, int toolTokens = 0, User user = null, JObject rawInput = null, int replyTokens = 0, string modelId = null)
    {
        modelId ??= modelInfo?.Id;
        ModelContextProfile profile = ContextProfileService.Resolve(modelId, settings, thread);
        if (!profile.AutoCompact)
        {
            return false;
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord active = CompactionPlanner.FindActive(thread, path);
        int window = ContextWindowService.Resolve(modelInfo, settings, thread);
        int documentBudget = DocumentCaps.From(settings).Budget(window);
        // What this model's text takes per character, as its replies have measured it (see TokenCalibrationService).
        double ratio = TokenCalibrationService.RatioFor(user, modelInfo?.Id);
        int pruneIndex = CompactionPlanner.PruneIndex(thread, path);
        int pruneTipIndex = CompactionPlanner.PruneTipIndex(thread, path);
        bool Due(int sentAhead) => CompactionPlanner.IsDue(CompactionPlanner.EstimateContext(path, active, sentAhead, documentBudget, ratio, pruneIndex, pruneTipIndex).Tokens, window, profile.CompactThreshold);
        int instructionTokens = (int)CompactionPlanner.Tokens(systemPrompt, ratio);
        int fixedTokens = instructionTokens + toolTokens;
        CompactionPlan plan = CompactionPlanner.Plan(path, active, profile.KeepRecentMessages);
        bool worthwhile = plan is not null && plan.ToSummarize.Sum(m => CompactionPlanner.EstimateReplayedMessage(m, profile.ToolReplayChars, ratio)) >= profile.SummaryMaxTokens;
        if (Due(instructionTokens) || (ContextBudget.FixedFits(window, fixedTokens) && Due(fixedTokens) && worthwhile))
        {
            return true;
        }
        // A recent reply can report only the trimmed request, not the older unsummarized messages still on this path.
        // Recount that path when it would overflow the working window; a deliberate message limit is not overflow.
        int limit = rawInput?["maxContextMessages"]?.Value<int>() ?? 0;
        if (limit <= 0)
        {
            limit = (settings?["parameters"] as JObject)?["maxContextMessages"]?.Value<int>() ?? 0;
        }
        ModelContextProfile fittingProfile = ContextProfileService.WithReplyReservation(profile, modelId, settings, thread, replyTokens);
        long plannedWindow = (long)Math.Floor(window * (1 - TurnSetupService.FitHeadroom));
        if (limit > 0 || !worthwhile)
        {
            return false;
        }
        long estimate = CompactionPlanner.EstimateContext(path, active, fixedTokens, documentBudget, ratio, pruneIndex, pruneTipIndex,
            useReported: false, toolReplayChars: profile.ToolReplayChars).Tokens;
        if (ContextBudget.FixedFits(plannedWindow, (long)fixedTokens + fittingProfile.ReserveOutputTokens)
            && estimate + fittingProfile.ReserveOutputTokens > plannedWindow)
        {
            return true;
        }
        // A resident cache can grow. Only summarize early if a summary, protected turns and reply would fit it.
        int target = ContextWindowService.ResidentTarget(modelInfo, settings, profile, path);
        if (target == 0)
        {
            return false;
        }
        long reserve = Math.Max(profile.ReserveOutputTokens, replyTokens > 0 ? replyTokens : ExtendedLLMInput.DefaultMaxTokens);
        long room = (long)Math.Floor(target * (1 - TurnSetupService.FitHeadroom));
        long recent = path.Skip(plan.AnchorIndex + 1).Sum(m => (long)CompactionPlanner.EstimateReplayedMessage(m, profile.ToolReplayChars, ratio));
        return estimate + reserve > room && fixedTokens + recent + profile.SummaryMaxTokens + reserve < room;
    }

    /// <summary>Summarizes the start of the active branch first when the conversation has grown to the configured share of the model's window
    /// (<c>parameters.autoCompact</c>, <c>parameters.compactThreshold</c>), and says so on the socket (<c>compacting</c>, then <c>compaction</c>).
    /// A model with no known window, a short conversation or a switched-off setting does nothing. If a local summary fails, an oversized replay would risk a full CPU fallback. For other providers, the
    /// chat goes on with its full history and the client is told (<c>compactionFailed</c>). Returns the thread as it should now be read.</summary>
    internal static async Task<JObject> AutoCompactIfDueAsync(Func<JObject, Task> notify, Session session, string threadId, JObject thread, string model, LLMModelInfo modelInfo,
        JObject settings, string systemPrompt, CancellationToken ct, int toolTokens = 0, JObject rawInput = null, int replyTokens = 0)
    {
        if (ct.IsCancellationRequested || !CompactionDue(thread, settings, modelInfo, systemPrompt, toolTokens, session.User, rawInput, replyTokens, model))
        {
            return thread;
        }
        // The cheapest tier first: stub the old tool results, which needs no model call. When that brings the conversation back under the trigger, it is done.
        if (PruneForRoom(session.User, threadId, thread, settings, modelInfo) is { } pruned)
        {
            await Notify(notify, new JObject { ["pruned"] = pruned.Changed });
            thread = pruned.Thread;
            if (!CompactionDue(thread, settings, modelInfo, systemPrompt, toolTokens, session.User, rawInput, replyTokens, model))
            {
                return thread;
            }
        }
        // Then the summary, which needs a model call.
        await Notify(notify, new JObject { ["compacting"] = true });
        try
        {
            CompactionRecord record = await CompactionService.CompactAsync(session, threadId, model, null, ct, modelInfo: modelInfo);
            if (record is null)
            {
                await Notify(notify, new JObject { ["compactionSkipped"] = true });
                return thread;
            }
            await Notify(notify, new JObject { ["compaction"] = CompactionJson(record) });
            return ThreadStorageService.GetThread(session.User, threadId) ?? thread;
        }
        catch (OperationCanceledException)
        {
            return thread;
        }
        catch (Exception ex)
        {
            if (modelInfo?.Provider == "hartsy-local")
            {
                Logs.Warning($"[LLMAssistant] Compacting local chat {threadId} failed: {ex.Message}");
                await Notify(notify, new JObject { ["compactionFailed"] = ex.Message });
                throw new SwarmReadableErrorException("Could not shorten this chat. Free GPU memory or compact the chat manually, then retry. " + ex.Message);
            }
            Logs.Warning($"[LLMAssistant] Compacting chat {threadId} failed, so the reply goes on with the full history: {ex.Message}");
            await Notify(notify, new JObject { ["compactionFailed"] = ex.Message });
            return thread;
        }
    }

    /// <summary>What pruning changed: the chat after the watermark moved, and how many messages now carry stubs in place of their tool results.</summary>
    internal sealed record PruneResult(JObject Thread, int Changed);

    /// <summary>Moves the chat's prune watermark to just before the messages that are kept whole, so that the old tool results before it are stubbed
    /// (<see cref="CompactionPlanner.Pruned"/>). Null when there is nothing to stub, when the watermark already covers that far, or when the chat cannot
    /// be cut anywhere. Only moves forward: a watermark is never taken back, so the stubs a chat has been sent stay the same.</summary>
    internal static PruneResult PruneForRoom(User user, string threadId, JObject thread, JObject settings, LLMModelInfo modelInfo)
    {
        ModelContextProfile profile = ContextProfileService.Resolve(modelInfo?.Id, settings, thread);
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionPlan plan = CompactionPlanner.Plan(path, CompactionPlanner.FindActive(thread, path), profile.KeepRecentMessages);
        if (plan is null || plan.AnchorIndex <= CompactionPlanner.PruneIndex(thread, path))
        {
            return null;
        }
        List<JObject> pruned = CompactionPlanner.Pruned(path, plan.AnchorIndex);
        int changed = Enumerable.Range(0, plan.AnchorIndex + 1).Count(i => !ReferenceEquals(pruned[i], path[i]));
        if (changed == 0 || ThreadStorageService.SetPruneMark(user, threadId, path[plan.AnchorIndex]["id"]?.ToString(), path[^1]["id"]?.ToString()) is not { } updated)
        {
            return null;
        }
        return new PruneResult(updated, changed);
    }

    /// <summary>The part of a compaction record the client needs: what it covers, how big the conversation was, and the summary text.</summary>
    internal static JObject CompactionJson(CompactionRecord record) => new()
    {
        ["id"] = record.Id,
        ["upToMessageId"] = record.UpToMessageId,
        ["messageCount"] = record.MessageCount,
        ["tokensBefore"] = record.TokensBefore,
        ["summary"] = record.Summary,
        ["createdAt"] = record.CreatedAt,
    };

    /// <summary>Compacts a chat now (the <c>/compact</c> command): summarizes the start of the active branch with <c>model</c> (the default
    /// model when empty) and saves the summary on the chat. <c>instructions</c> asks the summary to dwell on something. Returns
    /// <c>{success, compacted, compaction?}</c>; <c>compacted: false</c> means there was nothing worth compacting yet.</summary>
    public static async Task<JObject> LLMAssistantCompactThread(Session session, string threadId, string model = "", string instructions = "")
    {
        try
        {
            if (ThreadStorageService.GetThread(session.User, threadId) is null)
            {
                return Fail($"Chat '{threadId}' not found.");
            }
            string useModel = await LLMModelLookup.ResolveEffectiveModelIdAsync(model, session);
            if (string.IsNullOrEmpty(useModel))
            {
                return Fail("No model is available to write the summary.");
            }
            CompactionRecord record = await CompactionService.CompactAsync(session, threadId, useModel, instructions, Program.GlobalProgramCancel);
            return record is null
                ? new JObject { ["success"] = true, ["compacted"] = false }
                : new JObject { ["success"] = true, ["compacted"] = true, ["compaction"] = CompactionJson(record) };
        }
        catch (SwarmReadableErrorException ex)
        {
            return Fail(ex.Message);
        }
        catch (Exception ex)
        {
            Logs.Error($"[LLMAssistant] Compacting chat {threadId} failed: {ex.Message}");
            return Fail("Compacting failed: " + ex.Message);
        }
    }

    /// <summary>Passes a progress frame to the caller's listener, when it has one.</summary>
    private static Task Notify(Func<JObject, Task> notify, JObject frame) => notify is null ? Task.CompletedTask : notify(frame);

    /// <summary>Sends one JSON frame over the chat socket (when it is still open).</summary>
    private static async Task SendWsFrame(WebSocket socket, JObject frame)
    {
        if (socket.State == WebSocketState.Open)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(frame.ToString(Newtonsoft.Json.Formatting.None));
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }

    /// <summary>Resolves instruction text for a request, routing through AssistantService for
    /// canonical IDs and substituting <c>{{userName}}</c>, <c>{{userProfile}}</c>,
    /// <c>{{currentDate}}</c>, and <c>{{assistantName}}</c> from the calling user's notes.
    /// Note lookups are scoped strictly to <paramref name="user"/>. Pass
    /// <paramref name="modelInfo"/> to enable per-model instruction variants, and <paramref name="recall"/> to choose which saved notes {{userProfile}} shows for this turn.</summary>
    internal static string ResolveInstructionForRequest(string instructionId, string assistantId, JObject settings, User user, LLMModelInfo modelInfo = null, MemoryRecallRequest recall = null)
        => SubstituteInstruction(ResolveInstructionTemplate(instructionId, assistantId, settings, user, modelInfo), assistantId, settings, user, recall);

    /// <summary>Resolves the instruction for a reply: like <see cref="ResolveInstructionForRequest"/>, with the saved notes chosen for what the user just said in <paramref name="thread"/>. The
    /// recall (which may embed the message) runs only when the instruction actually uses <c>{{userProfile}}</c>, so an instruction without it costs no embedding call and marks no note used.
    /// A dry run records no use and embeds nothing. <paramref name="sharedRecall"/> lets several callers answering the same turn (the lanes of a compare turn) share one recall, so they see the
    /// same notes and the message is embedded once.</summary>
    internal static async Task<string> ResolveInstructionForTurnAsync(string instructionId, string assistantId, JObject settings, Session session, JObject thread, bool dryRun, CancellationToken ct, LLMModelInfo modelInfo = null, Lazy<Task<MemoryRecallRequest>> sharedRecall = null)
    {
        string text = ResolveInstructionTemplate(instructionId, assistantId, settings, session.User, modelInfo);
        int memoryBudget = ContextProfileService.Resolve(modelInfo?.Id, settings, thread).MemoryBudgetChars;
        JObject assistant = AssistantService.GetAssistant(assistantId, settings, session.User);
        string stamp = MemoryService.NotesStamp(session.User);
        if (PinnedPromptVariables(thread, stamp) is { } pinned)
        {
            // The chat already chose its notes and date and the notes have not changed: the same instruction text, so the engine's held prompt stays a prefix.
            Dictionary<string, string> kept = MemoryService.BuildPromptVariables(session.User, assistant);
            foreach (KeyValuePair<string, string> entry in pinned)
            {
                kept[entry.Key] = entry.Value;
            }
            return InstructionService.SubstituteVariables(text, kept);
        }
        MemoryRecallRequest recall = await RecallIfUsedAsync(text, sharedRecall, () => MemoryService.PrepareRecallAsync(session, thread, dryRun, ct, memoryBudget));
        Dictionary<string, string> vars = MemoryService.BuildPromptVariables(session.User, assistant, recall);
        if (!dryRun)
        {
            PinPromptVariables(session.User, thread, stamp, vars);
        }
        return InstructionService.SubstituteVariables(text, vars);
    }

    /// <summary>Where a chat keeps the parts of its instruction that would otherwise change from turn to turn: the notes block chosen for its first reply, the
    /// date it started, and the stamp of the notes they were chosen from.</summary>
    internal const string PromptPinsKey = "promptPins";

    /// <summary>The variables a chat pinned for its instruction (<c>userProfile</c>, <c>currentDate</c>), or null when it has none yet or the user's notes changed since
    /// (<paramref name="notesStamp"/>, <see cref="MemoryService.NotesStamp"/>). Any change to the instruction makes the engine prefill the whole conversation again, so
    /// a chat keeps one notes block and one date until the notes themselves change, rather than choosing the notes for each message and the date for each day.</summary>
    internal static Dictionary<string, string> PinnedPromptVariables(JObject thread, string notesStamp)
    {
        if (thread?[PromptPinsKey] is not JObject pins || pins["stamp"]?.ToString() != notesStamp)
        {
            return null;
        }
        return new Dictionary<string, string>
        {
            ["userProfile"] = pins["userProfile"]?.ToString() ?? "",
            ["currentDate"] = pins["currentDate"]?.ToString() ?? "",
        };
    }

    /// <summary>Saves the notes block and date this reply's instruction was built with as the chat's pins (<see cref="PinnedPromptVariables"/>).</summary>
    private static void PinPromptVariables(User user, JObject thread, string notesStamp, Dictionary<string, string> vars)
    {
        string threadId = thread?["id"]?.ToString();
        if (user is null || string.IsNullOrEmpty(threadId))
        {
            return;
        }
        JObject pins = new()
        {
            ["stamp"] = notesStamp,
            ["userProfile"] = vars.GetValueOrDefault("userProfile") ?? "",
            ["currentDate"] = vars.GetValueOrDefault("currentDate") ?? "",
        };
        try
        {
            ThreadStorageService.Mutate(user, threadId, t =>
            {
                t[PromptPinsKey] = pins;
                return true;
            });
        }
        catch (Exception ex)
        {
            Logs.Debug($"[LLMAssistant] Could not keep chat {threadId}'s instruction parts: {ex.Message}");
        }
    }

    /// <summary>The recall for an instruction: null (nothing is looked up, embedded or marked used) unless the text uses <c>{{userProfile}}</c>; otherwise the shared one when callers share a
    /// turn's recall, else the one <paramref name="prepare"/> makes.</summary>
    internal static async Task<MemoryRecallRequest> RecallIfUsedAsync(string instruction, Lazy<Task<MemoryRecallRequest>> sharedRecall, Func<Task<MemoryRecallRequest>> prepare)
        => instruction is not null && instruction.Contains("{{userProfile}}") ? await (sharedRecall?.Value ?? prepare()) : null;

    /// <summary>The instruction text for an id, with its <c>{{...}}</c> placeholders still in it.</summary>
    private static string ResolveInstructionTemplate(string instructionId, string assistantId, JObject settings, User user, LLMModelInfo modelInfo)
    {
        if (string.IsNullOrEmpty(instructionId))
        {
            instructionId = InstructionIds.Chat;
        }
        if (InstructionIds.All.Contains(instructionId))
        {
            // Canonical instruction IDs resolve from the assistant
            return AssistantService.ResolveInstruction(instructionId, assistantId, settings, user, modelInfo);
        }
        // Custom/legacy instruction IDs fall through to InstructionService
        return InstructionService.ResolveInstruction(instructionId, settings, user);
    }

    /// <summary>Fills an instruction's placeholders from the user's notes and the assistant, so the model knows who it's talking to. Note reads are strictly scoped to <paramref name="user"/>.</summary>
    private static string SubstituteInstruction(string text, string assistantId, JObject settings, User user, MemoryRecallRequest recall)
    {
        JObject assistant = AssistantService.GetAssistant(assistantId, settings, user);
        Dictionary<string, string> vars = MemoryService.BuildPromptVariables(user, assistant, recall);
        return InstructionService.SubstituteVariables(text, vars);
    }

    /// <summary>Truncates message history to the configured maxContextMessages limit.</summary>
    private static List<ChatMessageData> TruncateHistory(List<ChatMessageData> history, JObject settings, JObject rawInput)
    {
        int maxCtx = rawInput["maxContextMessages"]?.Value<int>() ?? 0;
        if (maxCtx <= 0)
        {
            maxCtx = (settings["parameters"] as JObject)?["maxContextMessages"]?.Value<int>() ?? 0;
        }
        if (maxCtx > 0 && history.Count > maxCtx)
        {
            return history.GetRange(history.Count - maxCtx, maxCtx);
        }
        return history;
    }

    /// <summary>Reads <paramref name="key"/> from <paramref name="obj"/> as a positive <see cref="int"/>: the value when it is a JSON integer
    /// above zero that fits, else 0, the "not set" value of a zero-means-unset integer field (absent, null, zero, negative, fractional, a
    /// string, or an integer beyond <see cref="int"/> all read as not set). Reads the <c>loops</c> field of a websocket request and the
    /// saved <c>loops</c> parameter; the engine rejects a loop count above the model's maximum when the request runs.</summary>
    /// <summary>A tri-state switch from a string API parameter: <c>true</c> or <c>false</c> in any case is the value; anything else, null
    /// included, is null ("not set"), since SwarmUI's reflected API parameters have no nullable bool.</summary>
    /// <summary>How tool calls are approved for a reply: the request's <c>approvalMode</c> when it names a known one, else the one saved on the
    /// chat, else Ask.</summary>
    internal static string ResolveApprovalMode(JObject rawInput, JObject thread)
    {
        string asked = rawInput?["approvalMode"]?.ToString();
        if (ApprovalPolicy.IsValid((asked ?? "").Trim().ToLowerInvariant()))
        {
            return ApprovalPolicy.Normalize(asked);
        }
        return ApprovalPolicy.Normalize(thread?["approvalMode"]?.ToString());
    }

    /// <summary>Saves the mode a reply was asked to use on the chat when it differs from the one saved, so reloading the chat shows what it ran with.</summary>
    private static void SaveApprovalModeIfChanged(Session session, string threadId, JObject thread, string mode)
    {
        string saved = thread?["approvalMode"]?.ToString();
        if (thread is not null && saved != mode)
        {
            ThreadStorageService.SetApprovalMode(session.User, threadId, mode);
        }
    }

    internal static bool? ReadOptionalBool(string value) => bool.TryParse(value?.Trim(), out bool parsed) ? parsed : null;

    /// <summary>Reads <paramref name="key"/> from a websocket request body as a tri-state switch: a JSON boolean, or the string <c>true</c> or
    /// <c>false</c>, is the value; absent, null or anything else is null ("not set", so the model's template default applies).</summary>
    internal static bool? ReadOptionalBool(JObject obj, string key) => obj?[key] switch
    {
        JValue { Type: JTokenType.Boolean } flag => flag.Value<bool>(),
        JValue { Type: JTokenType.String } text => ReadOptionalBool(text.Value<string>()),
        _ => null
    };

    internal static int ReadPositiveInt(JObject obj, string key)
    {
        // Newtonsoft stores every JSON integer that fits a long as a long (a bigger one is a BigInteger, which fails the pattern).
        return obj?[key] is JValue { Type: JTokenType.Integer, Value: long value } && value is > 0 and <= int.MaxValue ? (int)value : 0;
    }

    /// <summary>Use one reply allowance for compaction, history fitting and generation in each chat lane.</summary>
    internal static int ReplyTokens(LLMModelInfo model, JObject parameters, int maxTokens)
    {
        int requested = maxTokens >= 0 ? maxTokens : parameters?["maxTokens"]?.Value<int>() ?? ExtendedLLMInput.DefaultMaxTokens;
        return model is not null && model.DefaultReplyTokens != ExtendedLLMInput.DefaultMaxTokens
            && (requested <= 0 || (maxTokens < 0 && requested == ExtendedLLMInput.DefaultMaxTokens))
            ? model.DefaultReplyTokens : requested;
    }

    /// <summary>Applies per-request parameter overrides on top of resolved parameters.
    /// <paramref name="seed"/> <c>-1</c> means "random, let the backend pick"; any non-negative
    /// value pins the seed (only providers that honor <c>ExtendedLLMInput.Seed</c> will use it).
    /// <paramref name="loops"/> <c>0</c> means "not set by this request": the saved <c>loops</c> parameter applies when
    /// positive, else the provider's own default (the checkpoint's for a looped model, ignored by every other model).
    /// A null <paramref name="topP"/> inherits the resolved assistant or user value.</summary>
    public static void ApplyParameters(ExtendedLLMInput input, JObject parameters, double temperature, int maxTokens, long seed = -1, int loops = 0, double? topP = null)
    {
        input.Temperature = temperature >= 0 ? temperature : parameters?["temperature"]?.Value<double>() ?? ExtendedLLMInput.DefaultTemperature;
        input.MaxTokens = maxTokens >= 0 ? maxTokens : parameters?["maxTokens"]?.Value<int>() ?? ExtendedLLMInput.DefaultMaxTokens;
        input.UseDefaultReplyLimit = maxTokens < 0 && input.MaxTokens == ExtendedLLMInput.DefaultMaxTokens;
        input.TopP = topP ?? parameters?["topP"]?.Value<double>() ?? ExtendedLLMInput.DefaultTopP;
        int resolvedLoops = loops > 0 ? loops : ReadPositiveInt(parameters, "loops");
        input.Loops = resolvedLoops > 0 ? resolvedLoops : null;
        if (seed < 0)
        {
            // Pull a default from saved parameters if the request didn't pin one. Saved value -1 means random.
            seed = parameters?["seed"]?.Value<long>() ?? -1;
        }
        input.Seed = seed;
    }

    /// <summary>Reads a finite per-turn nucleus probability in (0,1], or null to inherit the configured value.</summary>
    internal static double? ReadTopP(JObject rawInput)
    {
        JToken value = rawInput?["topP"];
        if (value?.Type is not (JTokenType.Integer or JTokenType.Float))
        {
            return null;
        }
        double number = value.Value<double>();
        return double.IsFinite(number) && number > 0 && number <= 1 ? number : null;
    }

    /// <summary>Counts tokens for a block of text or a chat history array (accepts <c>text</c> or a
    /// <c>messages</c> array, flattened with role headers). Returns an exact count when a loaded
    /// provider can tokenize cheaply, otherwise a <c>chars/4</c> heuristic; never triggers a model load.</summary>
    public static async Task<JObject> LLMAssistantCountTokens(Session session, JObject rawInput)
    {
        try
        {
            string text = rawInput["text"]?.ToString();
            if (text is null)
            {
                JArray messages = rawInput["messages"] as JArray;
                if (messages is not null)
                {
                    StringBuilder sb = new();
                    foreach (JToken msg in messages)
                    {
                        string role = msg["role"]?.ToString() ?? "user";
                        string content = msg["content"]?.ToString() ?? "";
                        sb.Append(role).Append(": ").Append(content).Append('\n');
                    }
                    text = sb.ToString();
                }
            }
            text ??= "";
            (int count, bool exact, string source) = LLMDispatcher.CountTokens(text);
            return new JObject
            {
                ["success"] = true,
                ["count"] = count,
                ["exact"] = exact,
                ["source"] = source
            };
        }
        catch (Exception ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
    }
}
