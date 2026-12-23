using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.Services.Compaction;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services.Context;

/// <summary>Reads and writes a chat's working memory (see <see cref="WorkingMemory"/>) and builds the section of the system prompt that carries it. The memory is
/// stored on the chat under the thread write lock, so a summarizer's update, a command's result and an edit never overwrite one another.</summary>
public static class WorkingMemoryService
{
    /// <summary>The most touched files the prompt names. The journal keeps up to <see cref="ChangeJournalService.MaxTrackedFiles"/>; the prompt names the newest of them.</summary>
    public const int MaxPromptFiles = 40;

    /// <summary>The notes the chat's owner wrote or the chat's commands and pins left, normalized. An empty one when the chat has none. The summarizer's
    /// notes are not in it (see <see cref="Get"/>), so writing this back never makes them permanent.</summary>
    public static JObject Stored(JObject thread) => WorkingMemory.Normalize(thread?[WorkingMemory.Key]);

    /// <summary>The memory the model is given: the stored notes, then the summarizer's updates that still apply to the chat's active path, oldest first.
    /// An update applies while the messages its summary covers are still the start of the active path (the check <see cref="CompactionPlanner.FindActive"/>
    /// makes), so an edit, a deletion or a switch to a branch that drops them drops the notes too. Stored entries take priority.
    /// The latest generated goal fills a blank goal, and the newest distinct generated items fill the remaining list slots.</summary>
    public static JObject Get(JObject thread)
    {
        JObject memory = Stored(thread);
        JObject generated = Generated(thread);
        if (string.IsNullOrEmpty(memory.Value<string>("goal")))
        {
            memory["goal"] = generated["goal"];
        }
        foreach (string key in WorkingMemory.ListKeys)
        {
            string[] stored = memory[key].Values<string>().ToArray();
            IEnumerable<string> additions = generated[key].Values<string>().Except(stored, StringComparer.OrdinalIgnoreCase)
                .TakeLast(WorkingMemory.MaxItems - stored.Length);
            memory[key] = new JArray(stored.Concat(additions));
        }
        return memory;
    }

    /// <summary>Replay generated notes separately. A correction on one branch cannot remove a stored fact or pin.</summary>
    internal static JObject Generated(JObject thread)
    {
        JObject memory = WorkingMemory.Empty();
        foreach (JObject update in AppliedUpdates(thread))
        {
            memory = WorkingMemory.MergeGenerated(memory, update, memory["decisions"].Values<string>().ToArray());
        }
        return memory;
    }

    /// <summary>The summarizer updates of the chat's records that still match its active path, oldest first.</summary>
    internal static List<JObject> AppliedUpdates(JObject thread)
    {
        List<JObject> updates = [];
        if (thread is null)
        {
            return updates;
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        foreach (CompactionRecord record in CompactionPlanner.Records(thread))
        {
            if (record.WorkingMemoryUpdate is null)
            {
                continue;
            }
            int index = CompactionPlanner.IndexOf(path, record.UpToMessageId);
            if (index >= 0 && CompactionPlanner.Fingerprint(path.Take(index + 1)) == record.CoverHash)
            {
                updates.Add(record.WorkingMemoryUpdate);
            }
        }
        return updates;
    }

    /// <summary>Changes one still-applicable generated update only if it has not changed since it was shown to the user.</summary>
    internal static string SetGeneratedUpdate(JObject thread, string id, JObject expected, JObject update)
    {
        JObject record = (thread?["compactions"] as JArray)?.OfType<JObject>().FirstOrDefault(r => r.Value<string>("id") == id);
        CompactionRecord parsed = CompactionRecord.FromJson(record);
        if (parsed?.WorkingMemoryUpdate is null)
        {
            return "The generated notes no longer exist. Reopen memory and try again.";
        }
        List<JObject> path = ThreadStorageService.GetActivePath(thread);
        int index = CompactionPlanner.IndexOf(path, parsed.UpToMessageId);
        if (index < 0 || CompactionPlanner.Fingerprint(path.Take(index + 1)) != parsed.CoverHash)
        {
            return "These generated notes no longer apply to this branch. Reopen memory.";
        }
        if (!JToken.DeepEquals(record["workingMemoryUpdate"], expected))
        {
            return "These generated notes changed. Reopen memory and try again.";
        }
        foreach (JProperty field in update.Properties())
        {
            if (field.Name == "goal" ? field.Value.Type != JTokenType.String
                : !WorkingMemory.ListKeys.Contains(field.Name) || field.Value is not JArray list || list.Any(v => v.Type != JTokenType.String))
            {
                return "Generated notes must contain a goal and lists of text.";
            }
        }
        JObject clean = WorkingMemory.Normalize(update);
        // Corrections belong to the record, not the editable fields.
        if (parsed.WorkingMemoryUpdate["supersededDecisions"] is JArray corrections)
        {
            clean["supersededDecisions"] = corrections;
        }
        clean.Remove("commands");
        clean.Remove("pinned");
        record["workingMemoryUpdate"] = clean;
        return null;
    }

    /// <summary>Replaces a chat's working memory with <paramref name="memory"/> (normalized). Returns the chat as it now is, or null when it was not found.</summary>
    public static JObject Save(User user, string threadId, JToken memory)
        => ThreadStorageService.Mutate(user, threadId, t =>
        {
            t[WorkingMemory.Key] = WorkingMemory.Normalize(memory);
            return true;
        });

    /// <summary>Keeps a command's result in the chat's memory, so the next reply knows what was last run and how it ended. Does nothing for a chat that is not found.</summary>
    public static void RecordCommand(User user, string threadId, string command, int? exitCode, bool success)
    {
        if (user is null || string.IsNullOrEmpty(threadId) || string.IsNullOrWhiteSpace(command))
        {
            return;
        }
        ThreadStorageService.Mutate(user, threadId, t =>
        {
            t[WorkingMemory.Key] = WorkingMemory.WithCommand(Stored(t), WorkingMemory.CommandFor(command, exitCode, success));
            return true;
        });
    }

    /// <summary>Pins a message of the chat (its text is copied into the memory, as it is now) or unpins it. The message must be on the chat's active branch.
    /// Returns the chat, or null when it was not found; <paramref name="error"/> says why a pin was refused.</summary>
    public static JObject Pin(User user, string threadId, string messageId, bool pinned, out string error)
    {
        string problem = null;
        JObject thread = ThreadStorageService.Mutate(user, threadId, t =>
        {
            JObject message = ThreadStorageService.GetActivePath(t).FirstOrDefault(m => m["id"]?.ToString() == messageId);
            if (pinned && message is null)
            {
                problem = "That message is not on this chat's active branch.";
                return false;
            }
            string role = message?["role"]?.ToString() ?? "";
            string text = message?["content"]?.ToString() ?? "";
            t[WorkingMemory.Key] = WorkingMemory.WithPin(Stored(t), messageId ?? "", role, text, pinned);
            return true;
        });
        error = problem;
        return thread;
    }

    /// <summary>The chat's open tasks: its task list without the completed ones, in order.</summary>
    public static List<JObject> OpenTasks(JObject thread)
        => (thread?["todos"] as JArray)?.OfType<JObject>().Where(t => t["status"]?.ToString() != "completed" && !string.IsNullOrWhiteSpace(t["content"]?.ToString())).ToList() ?? [];

    /// <summary>The files the chat's code tools have changed, from its change journal (see <see cref="ChangeJournalService"/>): the paths, newest first, at most
    /// <see cref="MaxPromptFiles"/>. Empty when the chat has no journal, has no workspace, or no user is given.</summary>
    public static List<string> TouchedFiles(User user, JObject thread)
    {
        string threadId = thread?["id"]?.ToString();
        if (user is null || string.IsNullOrEmpty(threadId))
        {
            return [];
        }
        Workspace workspace = WorkspaceService.ResolveForThread(user, thread);
        if (workspace is null)
        {
            return [];
        }
        return ChangeJournalService.List(user, threadId, workspace).Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).Distinct().Take(MaxPromptFiles).ToList();
    }

    /// <summary>The working-memory section of the system prompt for <paramref name="thread"/>: the stored notes, the open tasks and the touched files. Empty when there is nothing to say.</summary>
    public static string Section(User user, JObject thread)
        => WorkingMemory.Render(Get(thread), OpenTasks(thread), TouchedFiles(user, thread));

    /// <summary>The system prompt with the working-memory section after it, when there is one. The section comes last, so the instructions ahead of it keep their
    /// place in the prompt cache when the notes change.</summary>
    public static string Append(string systemPrompt, User user, JObject thread)
    {
        string section = Section(user, thread);
        return string.IsNullOrEmpty(section) ? systemPrompt : $"{systemPrompt}\n\n{section}";
    }
}
