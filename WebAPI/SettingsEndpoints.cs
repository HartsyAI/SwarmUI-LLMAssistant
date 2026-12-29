using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Mcp;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Settings CRUD endpoints. Reads return the caller's merged (shared ⊕ personal) view
/// so the UI always sees a single effective settings object. Writes target the personal layer
/// by default; admins with <see cref="LLMAssistantAPI.PermSharedWrite"/> may pass
/// <c>scope: "shared"</c> to update the shared baseline.</summary>
public static class SettingsEndpoints
{
    /// <summary>JSON.NET merge policy used when layering shared settings under personal overrides.</summary>
    private static readonly JsonMergeSettings MergeSettings = new()
    {
        MergeArrayHandling = MergeArrayHandling.Replace,
        MergeNullValueHandling = MergeNullValueHandling.Merge
    };

    public static async Task<JObject> LLMAssistantGetSettings(Session session)
    {
        return new JObject
        {
            ["success"] = true,
            ["settings"] = SettingsService.ForClient(SettingsService.GetMergedSettings(session.User)),
            ["canWriteShared"] = session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) ?? false
        };
    }

    /// <summary>Envelope keys that are never part of the settings blob itself.</summary>
    private static readonly string[] EnvelopeKeys = ["session_id", "settings", "scope"];

    /// <summary>Missing scope selects the personal layer. Never turn an unrecognized scope into a personal reset.</summary>
    internal static bool TryReadScope(JObject rawInput, out bool shared)
    {
        JToken scope = rawInput?["scope"];
        shared = string.Equals(scope?.ToString(), SettingsService.ScopeShared, StringComparison.OrdinalIgnoreCase);
        return scope is null || shared || string.Equals(scope.ToString(), SettingsService.ScopePersonal, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves the settings object from a save request: the <c>settings</c> field as an object,
    /// as a JSON string, or the raw input for legacy callers. <see cref="FilterIncoming"/> removes
    /// envelope keys from all three forms. Returns null when <c>settings</c> is present but unparseable.</summary>
    private static JObject ParseSettingsPayload(JObject rawInput)
    {
        JToken raw = rawInput?["settings"];
        if (raw is JObject obj)
        {
            return obj;
        }
        if (raw is not null && raw.Type == JTokenType.String)
        {
            try
            {
                return JObject.Parse(raw.ToString());
            }
            catch (Exception ex)
            {
                Logs.Warning($"[LLMAssistant] SaveSettings received an unparseable settings string: {ex.Message}");
                return null;
            }
        }
        // Legacy callers can send a flat patch only when there is no settings envelope.
        return raw is null ? rawInput : null;
    }

    /// <summary>Only dedicated routes may edit these fields. A stale copy of the merged view must never
    /// pin inherited model limits, undo memory preferences or restore removed integrations.</summary>
    internal static readonly string[] OwnRouteKeys =
    [
        "assistants", "tools", "imageTools", Services.Usage.UsageSettings.Key, ContextProfileService.ModelsKey,
        .. SettingsService.ServerOnlyKeys, .. SettingsService.UserOnlyKeys, .. SettingsService.PrivacySharedKeys
    ];

    /// <summary>A copy of a saved settings payload without <see cref="OwnRouteKeys"/>.</summary>
    internal static JObject FilterIncoming(JObject incoming, bool shared = false)
    {
        JObject filtered = (JObject)incoming.DeepClone();
        foreach (string key in OwnRouteKeys.Concat(EnvelopeKeys))
        {
            filtered.Remove(key);
        }
        if (!shared)
        {
            // Code instructions and workspace templates are configured only on the server's shared layer.
            filtered.Remove(CodeModePromptService.SettingsKey);
        }
        SettingsService.NormalizeCompanionButtons(filtered);
        return filtered;
    }

    public static async Task<JObject> LLMAssistantSaveSettings(Session session, JObject rawInput)
    {
        JObject incoming = ParseSettingsPayload(rawInput);
        if (incoming is null)
        {
            return new JObject { ["success"] = false, ["error"] = "settings must be an object or a JSON string." };
        }
        if (!TryReadScope(rawInput, out bool wantsShared))
        {
            return new JObject { ["success"] = false, ["error"] = "scope must be personal or shared." };
        }
        if (wantsShared && session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
        {
            return new JObject { ["success"] = false, ["error"] = "Shared writes require llm_shared_write permission." };
        }
        // Strip dict fields (assistants/tools) — those are managed through their own endpoints
        // with explicit scope, so that a SaveSettings call doesn't accidentally wipe one layer's
        // dicts when the UI sends a merged view back. This keeps SaveSettings focused on scalar
        // preferences like preferredModel, parameters, activeAssistantId, instructions, featureMappings.
        JObject filtered = FilterIncoming(incoming, wantsShared);
        JObject saved;
        if (wantsShared)
        {
            JObject sharedCurrent;
            lock (SettingsService.SettingsLock)
            {
                sharedCurrent = SettingsService.GetSettings();
                sharedCurrent.Merge(filtered, MergeSettings);
                SettingsService.ReplaceSharedSettings(sharedCurrent);
            }
            saved = sharedCurrent;
            AssistantResolver.InvalidateAll();
            AuditLogService.RecordSharedWrite("update", "settings", session.User,
                new JObject { ["keys"] = string.Join(",", filtered.Properties().Select(p => p.Name)) });
        }
        else
        {
            SettingsService.PatchUserSettings(session.User, filtered);
            AssistantResolver.Invalidate(session.User);
            saved = SettingsService.GetMergedSettings(session.User);
        }
        return new JObject
        {
            ["success"] = true,
            ["settings"] = SettingsService.ForClient(saved),
            ["scope"] = wantsShared ? SettingsService.ScopeShared : SettingsService.ScopePersonal
        };
    }

    /// <summary>Resets the caller's settings. By default, clears only the caller's personal
    /// override layer (leaving shared baseline intact). An admin with
    /// <see cref="LLMAssistantAPI.PermSharedWrite"/> may pass <c>scope: "shared"</c> to reset the
    /// shared baseline to factory defaults.</summary>
    public static async Task<JObject> LLMAssistantResetSettings(Session session, JObject rawInput)
    {
        if (!TryReadScope(rawInput, out bool wantsShared))
        {
            return new JObject { ["success"] = false, ["error"] = "scope must be personal or shared." };
        }
        if (wantsShared)
        {
            if (session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
            {
                return new JObject { ["success"] = false, ["error"] = "Shared reset requires llm_shared_write permission." };
            }
            JObject defaults = SettingsService.ResetSettings();
            AssistantResolver.InvalidateAll();
            // The reset removed the stored MCP servers, so their connections have to go with them.
            await McpServerManager.Instance.SyncAsync();
            AuditLogService.RecordSharedWrite("reset", "settings", session.User);
            // The reset keeps the allowed workspace folders, whose paths on the server this caller may not be allowed to see.
            return new JObject { ["success"] = true, ["settings"] = SettingsService.ForClient(defaults), ["scope"] = SettingsService.ScopeShared };
        }
        SettingsService.ResetUserSettings(session.User);
        AssistantResolver.Invalidate(session.User);
        return new JObject
        {
            ["success"] = true,
            ["settings"] = SettingsService.ForClient(SettingsService.GetMergedSettings(session.User)),
            ["scope"] = SettingsService.ScopePersonal
        };
    }

    /// <summary>Returns the current audit log state — enabled flag and the most recent N entries.
    /// Admin-only (requires <see cref="LLMAssistantAPI.PermSharedWrite"/>) because the log contains
    /// other users' tool invocations. Default tail size is 200; callable with <c>{ max: N }</c>.</summary>
    public static async Task<JObject> LLMAssistantGetAuditLog(Session session, JObject rawInput)
    {
        if (session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
        {
            return new JObject { ["success"] = false, ["error"] = "Audit log access requires llm_shared_write permission." };
        }
        int max = rawInput?["max"]?.Value<int>() ?? 200;
        if (max < 1) { max = 1; }
        if (max > 5000) { max = 5000; }
        return new JObject
        {
            ["success"] = true,
            ["enabled"] = AuditLogService.IsEnabled(),
            ["entries"] = AuditLogService.ReadRecent(max)
        };
    }

    /// <summary>Toggles the audit log on/off. Admin-only. Persists across restarts.</summary>
    public static async Task<JObject> LLMAssistantSetAuditLogEnabled(Session session, JObject rawInput)
    {
        if (session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
        {
            return new JObject { ["success"] = false, ["error"] = "Audit log toggle requires llm_shared_write permission." };
        }
        bool enabled = rawInput?["enabled"]?.Value<bool>() ?? false;
        AuditLogService.SetEnabled(enabled);
        // Self-audit the toggle so we can see who turned auditing off (only logged if it was already on).
        AuditLogService.RecordSharedWrite("audit_" + (enabled ? "enabled" : "disabled"), "audit_log", session.User);
        return new JObject { ["success"] = true, ["enabled"] = enabled };
    }
}
