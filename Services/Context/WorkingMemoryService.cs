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

    /// <summary>The memory a chat holds, normalized. An empty one when the chat has none.</summary>
    public static JObject Get(JObject thread) => WorkingMemory.Normalize(thread?[WorkingMemory.Key]);

    /// <summary>Replaces a chat's working memory with <paramref name="memory"/> (normalized). Returns the chat as it now is, or null when it was not found.</summary>
    public static JObject Save(User user, string threadId, JToken memory)
        => ThreadStorageService.Mutate(user, threadId, t =>
        {
            t[WorkingMemory.Key] = WorkingMemory.Normalize(memory);
            return true;
        });

    /// <summary>Applies a summarizer's update (see <see cref="WorkingMemory.Merge"/>) to a chat's memory. Null when the chat was not found.</summary>
    public static JObject Merge(User user, string threadId, JObject update)
        => ThreadStorageService.Mutate(user, threadId, t =>
        {
            t[WorkingMemory.Key] = WorkingMemory.Merge(Get(t), update);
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
            t[WorkingMemory.Key] = WorkingMemory.WithCommand(Get(t), WorkingMemory.CommandFor(command, exitCode, success));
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
            t[WorkingMemory.Key] = WorkingMemory.WithPin(Get(t), messageId ?? "", role, text, pinned);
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
