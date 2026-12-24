using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using Hartsy.Extensions.LLMAssistant.Services.Sessions;

namespace Hartsy.Extensions.LLMAssistant.Services.ChatLibrary;

/// <summary>Personal sidebar groups and manual ordering. Conversation data remains in the thread store.</summary>
public static class ChatOrganization
{
    /// <summary>The extension-owned per-user GenericData key.</summary>
    public const string DataKey = "chat_organization";
    /// <summary>Maximum groups per user, across both modes.</summary>
    public const int MaxGroups = 100;
    /// <summary>Maximum length of a group name.</summary>
    public const int MaxNameLength = 80;

    // GenericData has no compare-and-swap. Lock order is thread index -> organization -> user store.
    // The index lock makes ownership/mode validation atomic with thread deletion and mode changes.
    private static readonly object WriteLock = new();

    private static JObject Empty() => new()
    {
        ["groups"] = new JArray(),
        ["ungrouped"] = new JObject { [ThreadModes.Chat] = new JArray(), [ThreadModes.Code] = new JArray() }
    };

    private static JObject Read(User user, out string error)
    {
        error = null;
        string raw = user.GetGenericData(ThreadStorageService.DataName, DataKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Empty();
        }
        try
        {
            JObject value = JObject.Parse(raw);
            if (value["groups"] is not JArray groups || value["ungrouped"] is not JObject loose
                || loose[ThreadModes.Chat] is not JArray chat || loose[ThreadModes.Code] is not JArray code
                || groups.Count > MaxGroups || !chat.All(t => t.Type == JTokenType.String) || !code.All(t => t.Type == JTokenType.String))
            {
                error = "The saved chat organization could not be read.";
                return null;
            }
            HashSet<string> groupIds = new(StringComparer.Ordinal);
            foreach (JToken item in groups)
            {
                if (item is not JObject group || !ValidId(Text(group, "id")) || !groupIds.Add(Text(group, "id"))
                    || !ValidName(Text(group, "name")) || !ThreadModes.IsValid(Text(group, "mode"))
                    || group["threads"] is not JArray threads || !threads.All(t => t.Type == JTokenType.String))
                {
                    error = "The saved chat organization could not be read.";
                    return null;
                }
            }
            return value;
        }
        catch (JsonException)
        {
            // Do not silently replace damaged user data with an empty layout on the next edit.
            error = "The saved chat organization could not be read.";
            return null;
        }
    }

    /// <summary>Gets only this user's groups and the placements still belonging to their chats.</summary>
    public static (JObject Organization, string Error) Get(User user)
    {
        return ThreadStorageService.WithIndexLock<(JObject Organization, string Error)>(user, (index, indexError) =>
        {
            if (indexError is not null) return (null, indexError);
            lock (WriteLock)
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return (null, "This user is no longer available.");
                JObject saved = Read(user, out string error);
                return error is null ? (Normalize(saved, index), null) : (null, error);
            }
        });
    }

    /// <summary>Applies one intent to the latest organization under the lock; no client can replace another tab's complete layout.</summary>
    public static (JObject Organization, string GroupId, string Error) Change(User user, JObject command)
    {
        if (Program.NoPersist) return (null, null, "Chat organization cannot be saved while SwarmUI is running with --no_persist.");
        if (user is null || !user.MayCreateSessions) return (null, null, "This user is no longer available.");
        return ThreadStorageService.WithIndexLock<(JObject Organization, string GroupId, string Error)>(user, (index, indexError) =>
        {
            if (indexError is not null) return (null, null, indexError);
            lock (WriteLock)
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return (null, null, "This user is no longer available.");
                JObject saved = Read(user, out string error);
                if (error is not null)
                {
                    return (null, null, error);
                }
                JObject organization = Normalize(saved, index);
                (string groupId, string applyError) = Apply(organization, command, index);
                if (applyError is not null)
                {
                    return (null, null, applyError);
                }
                // SaveGenericData may silently decline a deleted user's write; never return success or cache a phantom layout.
                string serialized = organization.ToString(Formatting.None);
                user.SaveGenericData(ThreadStorageService.DataName, DataKey, serialized);
                if (!user.MayCreateSessions || user.GetGenericData(ThreadStorageService.DataName, DataKey) != serialized)
                {
                    return (null, null, "Chat organization could not be saved.");
                }
                return (organization, groupId, null);
            }
        });
    }

    /// <summary>Returns the user's live, independently movable chats in index order. Legacy rows without a mode are chat mode.</summary>
    private static Dictionary<string, string> RootModes(JArray index)
    {
        Dictionary<string, string> modes = new(StringComparer.Ordinal);
        foreach (JObject row in index.OfType<JObject>())
        {
            string id = row.Value<string>("id");
            string parent = row.Value<string>(SessionFields.Parent);
            if (!string.IsNullOrEmpty(id) && string.IsNullOrEmpty(parent) && !modes.ContainsKey(id))
            {
                modes[id] = row.Value<string>("mode") == ThreadModes.Code ? ThreadModes.Code : ThreadModes.Chat;
            }
        }
        return modes;
    }

    private static string Text(JObject value, string key) => value?[key]?.Type == JTokenType.String ? value.Value<string>(key) : null;
    private static bool OptionalText(JObject value, string key) => value?[key] is null || value[key].Type is JTokenType.Null or JTokenType.String;
    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength && !name.Any(char.IsControl);
    private static bool ValidId(string id) => id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static JObject FindGroup(JArray groups, string id) => groups.OfType<JObject>().FirstOrDefault(g => g.Value<string>("id") == id);

    private static string ChatGroup(JArray groups, string threadId)
        => groups.OfType<JObject>().FirstOrDefault(g => ((JArray)g["threads"]).Values<string>().Contains(threadId))?.Value<string>("id");

    /// <summary>Prunes missing, foreign, moved-mode and child-session IDs for display without touching stored chats.</summary>
    internal static JObject Normalize(JObject saved, JArray index)
    {
        Dictionary<string, string> roots = RootModes(index ?? []);
        JObject result = Empty();
        JArray groups = (JArray)result["groups"];
        HashSet<string> seenGroups = new(StringComparer.Ordinal);
        HashSet<string> seenChats = new(StringComparer.Ordinal);
        foreach (JObject entry in (saved?["groups"] as JArray ?? []).OfType<JObject>())
        {
            string id = Text(entry, "id"), name = Text(entry, "name")?.Trim(), mode = Text(entry, "mode");
            if (groups.Count >= MaxGroups || !ValidId(id) || !ValidName(name) || !ThreadModes.IsValid(mode) || !seenGroups.Add(id))
            {
                continue;
            }
            JArray members = [];
            foreach (JToken token in entry["threads"] as JArray ?? [])
            {
                string thread = token.Type == JTokenType.String ? token.Value<string>() : null;
                if (thread is not null && roots.TryGetValue(thread, out string actual) && actual == mode && seenChats.Add(thread))
                {
                    members.Add(thread);
                }
            }
            groups.Add(new JObject { ["id"] = id, ["name"] = name, ["mode"] = mode, ["threads"] = members });
        }
        foreach (string mode in new[] { ThreadModes.Chat, ThreadModes.Code })
        {
            JArray list = (JArray)result["ungrouped"][mode];
            foreach (JToken token in (saved?["ungrouped"] as JObject)?[mode] as JArray ?? [])
            {
                string thread = token.Type == JTokenType.String ? token.Value<string>() : null;
                if (thread is not null && roots.TryGetValue(thread, out string actual) && actual == mode && seenChats.Add(thread))
                {
                    list.Add(thread);
                }
            }
        }
        return result;
    }

    private static bool NameTaken(JArray groups, string mode, string name, string exceptId = null)
        => groups.OfType<JObject>().Any(g => g.Value<string>("mode") == mode && g.Value<string>("id") != exceptId
            && string.Equals(g.Value<string>("name"), name, StringComparison.OrdinalIgnoreCase));

    private static void RemoveChat(JObject organization, string threadId)
    {
        foreach (JObject group in ((JArray)organization["groups"]).OfType<JObject>())
        {
            RemoveId((JArray)group["threads"], threadId);
        }
        foreach (string mode in new[] { ThreadModes.Chat, ThreadModes.Code })
        {
            RemoveId((JArray)organization["ungrouped"][mode], threadId);
        }
    }

    private static void RemoveId(JArray array, string id)
    {
        foreach (JToken token in array.Where(t => t.Type == JTokenType.String && t.Value<string>() == id).ToList())
        {
            token.Remove();
        }
    }

    // Include not-yet-manually-ordered chats, in the same index order the ordinary sidebar uses.
    private static void CompleteUngrouped(JObject organization, string mode, JArray index)
    {
        JArray list = (JArray)organization["ungrouped"][mode];
        HashSet<string> placed = new(list.Values<string>(), StringComparer.Ordinal);
        foreach (JObject group in ((JArray)organization["groups"]).OfType<JObject>())
        {
            foreach (string id in ((JArray)group["threads"]).Values<string>()) placed.Add(id);
        }
        foreach ((string id, string actualMode) in RootModes(index))
        {
            if (actualMode == mode && placed.Add(id)) list.Add(id);
        }
    }

    /// <summary>Pure mutation logic for a validated user's own thread-index snapshot.</summary>
    internal static (string GroupId, string Error) Apply(JObject organization, JObject command, JArray index)
    {
        JArray groups = (JArray)organization["groups"];
        string action = Text(command, "action"), mode = Text(command, "mode"), groupId = Text(command, "groupId");
        string name = Text(command, "name")?.Trim();
        if (action == "createGroupFromChats")
        {
            string threadId = Text(command, "threadId"), targetId = Text(command, "targetThreadId");
            if (!ThreadModes.IsValid(mode) || !ValidName(name)) return (null, "Choose a valid mode and group name (1–80 characters).");
            if (groups.Count >= MaxGroups) return (null, "Too many groups.");
            if (NameTaken(groups, mode, name)) return (null, "A group with that name already exists in this mode.");
            if (command is null || !command.ContainsKey("sourceGroupId") || !command.ContainsKey("targetGroupId")
                || !OptionalText(command, "sourceGroupId") || !OptionalText(command, "targetGroupId")) return (null, "The source or destination is invalid.");
            string sourceGroupId = Text(command, "sourceGroupId"), targetGroupId = Text(command, "targetGroupId");
            if (targetGroupId is not null) return (null, "The destination chat is already in a group.");
            Dictionary<string, string> roots = RootModes(index);
            if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(targetId) || threadId == targetId
                || !roots.TryGetValue(threadId, out string threadMode) || threadMode != mode
                || !roots.TryGetValue(targetId, out string targetMode) || targetMode != mode)
            {
                return (null, "Chats must be different root chats in this mode.");
            }
            string actualSource = ChatGroup(groups, threadId);
            string actualTarget = ChatGroup(groups, targetId);
            if (actualSource != sourceGroupId || actualTarget != targetGroupId)
            {
                return (null, "Chat placement changed. Refresh and try again.");
            }
            string newId = Guid.NewGuid().ToString("N");
            RemoveChat(organization, threadId);
            RemoveChat(organization, targetId);
            groups.Add(new JObject { ["id"] = newId, ["name"] = name, ["mode"] = mode, ["threads"] = new JArray(targetId, threadId) });
            return (newId, null);
        }
        if (action == "joinChatGroup")
        {
            string threadId = Text(command, "threadId"), targetId = Text(command, "targetThreadId");
            if (command is null || !command.ContainsKey("sourceGroupId") || !command.ContainsKey("targetGroupId")
                || !OptionalText(command, "sourceGroupId") || !OptionalText(command, "targetGroupId")) return (null, "The source or destination is invalid.");
            string sourceGroupId = Text(command, "sourceGroupId"), targetGroupId = Text(command, "targetGroupId");
            Dictionary<string, string> roots = RootModes(index);
            if (!ThreadModes.IsValid(mode) || string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(targetId) || threadId == targetId
                || !roots.TryGetValue(threadId, out string threadMode) || threadMode != mode
                || !roots.TryGetValue(targetId, out string targetMode) || targetMode != mode)
            {
                return (null, "Chats must be different root chats in this mode.");
            }
            JObject target = targetGroupId is null ? null : FindGroup(groups, targetGroupId);
            if (target is null || target.Value<string>("mode") != mode || ChatGroup(groups, targetId) != targetGroupId
                || ChatGroup(groups, threadId) != sourceGroupId)
            {
                return (null, "Chat placement changed. Refresh and try again.");
            }
            if (sourceGroupId == targetGroupId) return (null, null);
            RemoveChat(organization, threadId);
            ((JArray)target["threads"]).Add(threadId);
            return (null, null);
        }
        if (action == "createGroup")
        {
            if (!ThreadModes.IsValid(mode) || !ValidName(name)) return (null, "Choose a valid mode and group name (1–80 characters)." );
            if (groups.Count >= MaxGroups) return (null, "Too many groups.");
            if (NameTaken(groups, mode, name)) return (null, "A group with that name already exists in this mode.");
            string id = Guid.NewGuid().ToString("N");
            groups.Add(new JObject { ["id"] = id, ["name"] = name, ["mode"] = mode, ["threads"] = new JArray() });
            return (id, null);
        }
        if (action is "renameGroup" or "deleteGroup" or "moveGroup")
        {
            JObject group = FindGroup(groups, groupId);
            if (group is null) return (null, "Group not found.");
            string groupMode = group.Value<string>("mode");
            if (action == "renameGroup")
            {
                if (!ValidName(name)) return (null, "Choose a valid group name (1–80 characters)." );
                if (NameTaken(groups, groupMode, name, groupId)) return (null, "A group with that name already exists in this mode.");
                group["name"] = name;
            }
            else if (action == "deleteGroup")
            {
                CompleteUngrouped(organization, groupMode, index);
                JArray ungrouped = (JArray)organization["ungrouped"][groupMode];
                foreach (string id in ((JArray)group["threads"]).Values<string>()) ungrouped.Add(id);
                group.Remove();
            }
            else
            {
                if (!OptionalText(command, "beforeGroupId")) return (null, "The destination group is invalid.");
                string beforeId = Text(command, "beforeGroupId");
                if (beforeId == groupId) return (null, null);
                JObject before = beforeId is null ? null : FindGroup(groups, beforeId);
                if (beforeId is not null && (before is null || before.Value<string>("mode") != groupMode)) return (null, "The destination group is unavailable.");
                group.Remove();
                if (before is null) groups.Add(group); else before.AddBeforeSelf(group);
            }
            return (null, null);
        }
        if (action == "moveChat")
        {
            if (!OptionalText(command, "groupId") || !OptionalText(command, "beforeThreadId")) return (null, "The destination is invalid.");
            string threadId = Text(command, "threadId"), beforeId = Text(command, "beforeThreadId");
            Dictionary<string, string> roots = RootModes(index);
            if (!ThreadModes.IsValid(mode) || string.IsNullOrEmpty(threadId) || !roots.TryGetValue(threadId, out string threadMode) || threadMode != mode)
            {
                return (null, "Chat not found in this mode.");
            }
            JObject group = groupId is null ? null : FindGroup(groups, groupId);
            if (groupId is not null && (group is null || group.Value<string>("mode") != mode)) return (null, "The destination group is unavailable.");
            if (group is null) CompleteUngrouped(organization, mode, index);
            JArray destination = group is null ? (JArray)organization["ungrouped"][mode] : (JArray)group["threads"];
            if (beforeId == threadId) return (null, null);
            JToken before = beforeId is null ? null : destination.FirstOrDefault(t => t.Value<string>() == beforeId);
            if (beforeId is not null && before is null) return (null, "The destination chat is unavailable.");
            RemoveChat(organization, threadId);
            if (before is null) destination.Add(threadId); else before.AddBeforeSelf(threadId);
            return (null, null);
        }
        return (null, "Unknown organization action.");
    }
}
