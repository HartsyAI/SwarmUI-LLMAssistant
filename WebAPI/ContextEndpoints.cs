using Hartsy.Extensions.LLMAssistant.LLMs;
using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Hartsy.Extensions.LLMAssistant.Services.Context;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>The context controller's endpoints: the per-model context profile (what a model's window is spent on and when a long chat is shortened),
/// the budget a reply would be built with (the dry run's breakdown), and a chat's compaction summaries (view, edit, undo) with what was pruned and the
/// working memory that survives them.</summary>
public static class ContextEndpoints
{
    /// <summary>The fields of a model's context entry, in the order the editor shows them: key, label and the range it must be in (null: any positive number).</summary>
    private static readonly (string Key, string Label, string Hint)[] ProfileFields =
    [
        ("autoCompact", "Shorten Long Chats", "Summarize the start of a chat on its own when it nears the limit."),
        ("contextWindow", "Working Context Window", "Practical context budget for this model in tokens, including the maximum reply. Use inherited to follow the global or model limit. The legacy global window does not automatically reserve reply tokens."),
        ("compactThreshold", "Shorten At", "The share of the window that triggers shortening, 0 to 1."),
        ("keepRecentMessages", "Keep Recent Messages", "How many of the newest messages a summary leaves as they are, 1 to 64."),
        ("summaryMaxTokens", "Summary Max Tokens", "The most tokens a summary may take, 200 to 8000."),
        ("reserveOutputTokens", "Reply Reserve", "Tokens kept back for the reply, 0 to 131072."),
        ("smartTools", "Smart Tool Selection", "On by default for local Hartsy models with a tool-capable template. Fit built-in tools to this model’s context. In Chat the model can find more enabled tools on demand. /generate_image keeps only relevant tools. Check Instructions for details. Code mode keeps its tools."),
        ("toolReplayChars", "Tool Result Replay", "Characters of a tool result a later request replays, 200 to 100000."),
        ("memoryBudgetChars", "Memory Budget", "Characters of memory notes a turn's prompt may carry, 500 to 100000."),
    ];

    /// <summary>Reads the context profile of one model: the resolved values, which layer each came from, the entries stored in the shared and personal
    /// settings, and the window the model really has. Request: <c>{ modelId }</c>.</summary>
    public static async Task<JObject> LLMAssistantGetContextProfile(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string modelId = rawInput["modelId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(modelId))
        {
            return Fail("modelId is required.");
        }
        JObject settings = SettingsService.GetMergedSettings(session.User);
        JObject shared = SettingsService.GetSettings();
        JObject personal = SettingsService.GetUserSettings(session.User);
        LLMModelInfo info = await LLMModelLookup.GetByIdAsync(modelId, session);
        ModelContextProfile profile = ContextProfileService.Resolve(modelId, settings);
        JObject sharedEntry = (shared[ContextProfileService.ModelsKey] as JObject)?[modelId] as JObject;
        JObject personalEntry = (personal[ContextProfileService.ModelsKey] as JObject)?[modelId] as JObject;
        profile = ContextProfileService.WithToolDefault(profile, info, settings[ContextProfileService.ModelsKey]?[modelId] as JObject);
        JObject parameters = settings["parameters"] as JObject;
        // Exclude the layer being edited and any higher-priority layer.
        ModelContextProfile personalBase = ContextProfileService.Resolve(modelId, new JObject
        {
            ["parameters"] = parameters,
            [ContextProfileService.ModelsKey] = shared[ContextProfileService.ModelsKey]
        });
        personalBase = ContextProfileService.WithToolDefault(personalBase, info, sharedEntry);
        ModelContextProfile sharedBase = ContextProfileService.WithToolDefault(ContextProfileService.Resolve(null, shared), info, null);
        JObject personalDefaults = [], sharedDefaults = [], limits = [];
        foreach ((string key, double min, double max) in ContextProfileService.EntryFields)
        {
            limits[key] = new JObject { ["min"] = min, ["max"] = max };
        }
        JObject sources = [];
        JObject values = [];
        foreach ((string key, _, _) in ProfileFields)
        {
            values[key] = ProfileValue(profile, key);
            personalDefaults[key] = ProfileValue(personalBase, key);
            sharedDefaults[key] = ProfileValue(sharedBase, key);
            sources[key] = SourceOf(key, personalEntry, sharedEntry, parameters);
        }
        return new JObject
        {
            ["success"] = true,
            ["model"] = modelId,
            ["modelFound"] = info is not null,
            ["window"] = ContextWindowService.Resolve(info, settings),
            ["modelWindow"] = info?.ContextLength ?? 0,
            ["values"] = values,
            ["sources"] = sources,
            ["limits"] = limits,
            ["inherited"] = new JObject { ["personal"] = personalDefaults, ["shared"] = sharedDefaults },
            ["fields"] = new JArray(ProfileFields.Select(f => new JObject { ["key"] = f.Key, ["label"] = f.Label, ["hint"] = f.Hint })),
            ["shared"] = sharedEntry,
            ["personal"] = personalEntry,
            ["canWriteShared"] = session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) ?? false,
        };
    }

    /// <summary>Sets a model's context entry in one settings layer. Request: <c>{ modelId, scope, values }</c> where <c>scope</c> is
    /// <c>"shared"</c> (needs <c>llm_shared_write</c>) or <c>"personal"</c> (the default), and <c>values</c> the fields to set; an empty or
    /// all-invalid <c>values</c> removes the layer's entry for the model. Returns the profile as resolved afterwards.</summary>
    public static async Task<JObject> LLMAssistantSaveContextProfile(Session session, JObject rawInput)
    {
        string modelId = rawInput["modelId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(modelId))
        {
            return Fail("modelId is required.");
        }
        if (!SettingsEndpoints.TryReadScope(rawInput, out bool shared))
        {
            return Fail("scope must be personal or shared.");
        }
        if (shared && session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
        {
            return Fail("Shared writes require llm_shared_write permission.");
        }
        if (rawInput["values"] is not JObject supplied)
        {
            return Fail("values must be a model settings object.");
        }
        JObject clean = ContextProfileService.CleanEntry(supplied);
        bool changed = StoreModelEntry(session.User, shared, modelId, clean.Count > 0 ? clean : null);
        if (shared && changed)
        {
            AuditLogService.RecordSharedWrite("update", "modelContext", session.User, new JObject { ["model"] = modelId });
        }
        JObject settings = SettingsService.GetMergedSettings(session.User);
        ModelContextProfile profile = ContextProfileService.Resolve(modelId, settings);
        profile = ContextProfileService.WithToolDefault(profile, await LLMModelLookup.GetByIdAsync(modelId, session),
            settings[ContextProfileService.ModelsKey]?[modelId] as JObject);
        JObject values = [];
        foreach ((string key, _, _) in ProfileFields)
        {
            values[key] = ProfileValue(profile, key);
        }
        return new JObject { ["success"] = true, ["model"] = modelId, ["values"] = values, ["scope"] = shared ? SettingsService.ScopeShared : SettingsService.ScopePersonal };
    }

    /// <summary>Removes a model's context entry from one settings layer, so the layers below it apply again. Request: <c>{ modelId, scope }</c>;
    /// <c>scope</c> as for the save.</summary>
    public static async Task<JObject> LLMAssistantResetContextProfile(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string modelId = rawInput["modelId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(modelId))
        {
            return Fail("modelId is required.");
        }
        if (!SettingsEndpoints.TryReadScope(rawInput, out bool shared))
        {
            return Fail("scope must be personal or shared.");
        }
        if (shared && session.User?.HasPermission(LLMAssistantAPI.PermSharedWrite) != true)
        {
            return Fail("Shared writes require llm_shared_write permission.");
        }
        bool changed = StoreModelEntry(session.User, shared, modelId, null);
        if (shared && changed)
        {
            AuditLogService.RecordSharedWrite("reset", "modelContext", session.User, new JObject { ["model"] = modelId });
        }
        return new JObject { ["success"] = true, ["model"] = modelId, ["scope"] = shared ? SettingsService.ScopeShared : SettingsService.ScopePersonal };
    }

    /// <summary>The budget a reply in a chat would be built with, without calling the model or changing anything: the same dry run
    /// <c>LLMAssistantRunTurn</c> does, plus the per-slice breakdown. Request: <c>{ threadId, model? }</c>.</summary>
    public static async Task<JObject> LLMAssistantGetContextBudget(Session session, JObject rawInput)
    {
        string threadId = rawInput["threadId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(threadId))
        {
            return Fail("threadId is required.");
        }
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        JObject options = [];
        if (rawInput["model"]?.ToString() is { Length: > 0 } model)
        {
            options["model"] = model;
        }
        if (rawInput["maxContextMessages"] is JValue { Type: JTokenType.Integer } limit)
        {
            options["maxContextMessages"] = limit.DeepClone();
        }
        PreparedTurn prepared = await TurnSetupService.PrepareAsync(session, threadId, thread, options, null, Program.GlobalProgramCancel, dryRun: true);
        if (prepared is null)
        {
            return Fail("Cancelled.");
        }
        return new JObject
        {
            ["success"] = true,
            ["threadId"] = threadId,
            ["model"] = prepared.Input.Model,
            ["contextWindow"] = prepared.ContextWindow,
            ["budget"] = prepared.Budget,
            ["wouldCompact"] = prepared.WouldCompact,
            ["historyOverflow"] = prepared.HistoryOverflowMessages,
        };
    }

    /// <summary>A chat's compaction summaries and what else the context controller knows: which summary is live, how far the prune watermark reaches,
    /// and the working memory that survives every summary. Request: <c>{ threadId }</c>.</summary>
    public static async Task<JObject> LLMAssistantGetCompactions(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string threadId = rawInput["threadId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(threadId))
        {
            return Fail("threadId is required.");
        }
        JObject thread = ThreadStorageService.GetThread(session.User, threadId);
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        CompactionRecord active = CompactionPlanner.FindActive(thread, path);
        JArray records = [];
        if (thread["compactions"] is JArray stored)
        {
            foreach (JObject record in stored.OfType<JObject>())
            {
                JObject copy = (JObject)record.DeepClone();
                copy["active"] = active is not null && copy["id"]?.ToString() == active.Id;
                int memoryIndex = CompactionPlanner.IndexOf(path, copy.Value<string>("upToMessageId"));
                copy["memoryActive"] = memoryIndex >= 0 && CompactionPlanner.Fingerprint(path.Take(memoryIndex + 1)) == copy.Value<string>("coverHash");
                records.Add(copy);
            }
        }
        int pruneIndex = CompactionPlanner.PruneIndex(thread, path);
        int prunedMessages = pruneIndex < 0 ? 0 : path.Take(pruneIndex + 1).Count(CompactionPlanner.IsStubbed);
        // The editor must never save a branch-specific summary as a permanent user note.
        JObject memory = WorkingMemoryService.Stored(thread);
        return new JObject
        {
            ["success"] = true,
            ["threadId"] = threadId,
            ["compactions"] = records,
            ["activeCompactionId"] = active?.Id,
            ["prune"] = pruneIndex < 0 ? null : new JObject
            {
                ["throughMessageId"] = path[pruneIndex]["id"]?.ToString(),
                ["messages"] = prunedMessages,
            },
            ["workingMemory"] = memory,
            ["memorySection"] = WorkingMemoryService.Section(session.User, thread),
        };
    }

    /// <summary>Rewrites a summary's text. Request: <c>{ threadId, compactionId, summary }</c>. The summary's coverage does not change, so the chat is not
    /// re-fit; only what the model reads in place of the covered messages is.</summary>
    public static async Task<JObject> LLMAssistantUpdateCompaction(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string threadId = rawInput["threadId"]?.ToString()?.Trim();
        string compactionId = rawInput["compactionId"]?.ToString()?.Trim();
        string summary = rawInput["summary"]?.ToString();
        if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(compactionId))
        {
            return Fail("threadId and compactionId are required.");
        }
        if (rawInput["workingMemoryUpdate"] is JToken)
        {
            if (rawInput["workingMemoryUpdate"] is not JObject update || rawInput["expectedWorkingMemoryUpdate"] is not JObject expected || rawInput["summary"] is not null)
            {
                return Fail("Supply the generated notes and the version you opened, without a summary edit.");
            }
            string problem = null;
            JObject updated = ThreadStorageService.Mutate(session.User, threadId, t =>
            {
                problem = WorkingMemoryService.SetGeneratedUpdate(t, compactionId, expected, update);
                return problem is null;
            });
            return updated is null ? Fail($"Chat '{threadId}' not found.") : problem is not null ? Fail(problem)
                : new JObject { ["success"] = true, ["compactionId"] = compactionId };
        }
        if (string.IsNullOrWhiteSpace(summary))
        {
            return Fail("summary is required.");
        }
        if (summary.Length > 20000)
        {
            return Fail("summary is too long (20000 characters at most).");
        }
        bool found = false;
        JObject thread = ThreadStorageService.Mutate(session.User, threadId, t =>
        {
            if (t["compactions"] is JArray records)
            {
                foreach (JObject record in records.OfType<JObject>())
                {
                    if (record["id"]?.ToString() == compactionId)
                    {
                        record["summary"] = summary.Trim();
                        found = true;
                        return true;
                    }
                }
            }
            return false;
        });
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        if (!found)
        {
            return Fail($"Summary '{compactionId}' not found on this chat.");
        }
        return new JObject { ["success"] = true, ["compactionId"] = compactionId };
    }

    /// <summary>Removes a summary ("undo"): the messages it covered are sent whole again from the next reply on. Other summaries are untouched, so an older
    /// one can become the live one. Request: <c>{ threadId, compactionId }</c>.</summary>
    public static async Task<JObject> LLMAssistantRemoveCompaction(Session session, JObject rawInput)
    {
        await Task.CompletedTask;
        string threadId = rawInput["threadId"]?.ToString()?.Trim();
        string compactionId = rawInput["compactionId"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(compactionId))
        {
            return Fail("threadId and compactionId are required.");
        }
        bool found = false;
        JObject thread = ThreadStorageService.Mutate(session.User, threadId, t =>
        {
            if (t["compactions"] is JArray records)
            {
                for (int i = records.Count - 1; i >= 0; i--)
                {
                    if (records[i] is JObject record && record["id"]?.ToString() == compactionId)
                    {
                        records.RemoveAt(i);
                        found = true;
                        break;
                    }
                }
                return found;
            }
            return false;
        });
        if (thread is null)
        {
            return Fail($"Chat '{threadId}' not found.");
        }
        if (!found)
        {
            return Fail($"Summary '{compactionId}' not found on this chat.");
        }
        return new JObject { ["success"] = true, ["compactionId"] = compactionId };
    }

    /// <summary>Hold the same lock as other settings writes for the entire read, update and save.
    /// Otherwise a simultaneous preferences save can disappear when this layer is replaced.</summary>
    private static bool StoreModelEntry(User user, bool shared, string modelId, JObject clean)
    {
        lock (SettingsService.SettingsLock)
        {
            JObject settings = shared ? SettingsService.GetSettings() : SettingsService.GetUserSettings(user);
            if (!SetModelEntry(settings, modelId, clean))
            {
                return false;
            }
            if (shared)
            {
                SettingsService.ReplaceSharedSettings(settings);
            }
            else
            {
                SettingsService.ReplaceUserSettings(user, settings);
            }
            return true;
        }
    }

    /// <summary>Writes <paramref name="clean"/> (a sanitized entry, or null to remove) as <paramref name="modelId"/>'s entry under
    /// <see cref="ContextProfileService.ModelsKey"/> in the settings layer <paramref name="settings"/>.</summary>
    internal static bool SetModelEntry(JObject settings, string modelId, JObject clean)
    {
        JObject models = settings[ContextProfileService.ModelsKey] as JObject ?? [];
        if (clean is null)
        {
            if (!models.Remove(modelId))
            {
                return false;
            }
        }
        else
        {
            models[modelId] = clean;
        }
        if (models.Count == 0)
        {
            settings.Remove(ContextProfileService.ModelsKey);
        }
        else
        {
            settings[ContextProfileService.ModelsKey] = models;
        }
        return true;
    }

    /// <summary>Which layer supplies <paramref name="key"/> in the effective profile: the personal entry, the shared one, the global
    /// <c>parameters</c> (only <c>autoCompact</c> and <c>compactThreshold</c> live there), or the built-in default.</summary>
    private static string SourceOf(string key, JObject personal, JObject shared, JObject parameters)
    {
        if (EntryHas(personal, key))
        {
            return "personal";
        }
        if (EntryHas(shared, key))
        {
            return "shared";
        }
        if (parameters is not null && key is "autoCompact" or "compactThreshold" or "contextWindow" && parameters[key] is JValue { Type: JTokenType.Boolean or JTokenType.Float or JTokenType.Integer })
        {
            return "global";
        }
        return "default";
    }

    /// <summary>Whether a stored entry sets <paramref name="key"/> to a usable value (the same checks <see cref="ContextProfileService.CleanEntry"/> applies).</summary>
    private static bool EntryHas(JObject entry, string key)
    {
        if (entry is null)
        {
            return false;
        }
        if (key is "autoCompact" or "smartTools")
        {
            return entry[key] is JValue { Type: JTokenType.Boolean };
        }
        if (entry[key] is not JValue { Type: JTokenType.Integer or JTokenType.Float } value)
        {
            return false;
        }
        double number = value.Value<double>();
        return ContextProfileService.EntryFields.Any(f => f.Key == key && number >= f.Min && number <= f.Max);
    }

    /// <summary>One profile field's resolved value, as JSON.</summary>
    private static JToken ProfileValue(ModelContextProfile profile, string key) => key switch
    {
        "autoCompact" => profile.AutoCompact,
        "smartTools" => profile.SmartTools,
        "contextWindow" => profile.ContextWindow,
        "compactThreshold" => profile.CompactThreshold,
        "keepRecentMessages" => profile.KeepRecentMessages,
        "summaryMaxTokens" => profile.SummaryMaxTokens,
        "reserveOutputTokens" => profile.ReserveOutputTokens,
        "toolReplayChars" => profile.ToolReplayChars,
        "memoryBudgetChars" => profile.MemoryBudgetChars,
        _ => JValue.CreateNull(),
    };

    private static JObject Fail(string error) => new() { ["success"] = false, ["error"] = error };
}
