using Hartsy.Extensions.LLMAssistant.Services.ChatLibrary;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

/// <summary>Personal chat groups: one command changes a layout without rewriting conversation data.</summary>
public class ChatOrganizationTests
{
    private static JArray Index() => new()
    {
        new JObject { ["id"] = "recent", ["mode"] = "chat" },
        new JObject { ["id"] = "legacy" },
        new JObject { ["id"] = "code", ["mode"] = "code" },
        new JObject { ["id"] = "child", ["mode"] = "chat", ["parentThreadId"] = "recent" }
    };

    private static JObject Empty(JArray index) => ChatOrganization.Normalize(new JObject(), index);
    private static string Create(JObject layout, JArray index, string name = "Stories", string mode = "chat")
    {
        (string id, string error) = ChatOrganization.Apply(layout, new JObject { ["action"] = "createGroup", ["name"] = name, ["mode"] = mode }, index);
        Assert.Null(error);
        return id;
    }

    private static (string GroupId, string Error) Move(JObject layout, JArray index, string thread, string mode = "chat", string group = null, string before = null)
        => ChatOrganization.Apply(layout, new JObject { ["action"] = "moveChat", ["threadId"] = thread, ["mode"] = mode, ["groupId"] = group, ["beforeThreadId"] = before }, index);

    private static JObject CreateFromChats(string source = "recent", string target = "legacy", string sourceGroup = null, string targetGroup = null)
        => new() { ["action"] = "createGroupFromChats", ["name"] = "Pair", ["mode"] = "chat", ["threadId"] = source,
            ["targetThreadId"] = target, ["sourceGroupId"] = sourceGroup, ["targetGroupId"] = targetGroup };

    [Fact]
    public void Creating_a_group_from_two_chats_moves_both_in_one_operation()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string originalGroup = Create(layout, index, "Original");
        Assert.Null(Move(layout, index, "recent", group: originalGroup).Error);
        (string id, string error) = ChatOrganization.Apply(layout, CreateFromChats(sourceGroup: originalGroup), index);
        Assert.Null(error);
        JObject newGroup = ((JArray)layout["groups"]).OfType<JObject>().Single(g => g.Value<string>("id") == id);
        Assert.Equal(new[] { "legacy", "recent" }, ((JArray)newGroup["threads"]).Values<string>());
        Assert.Empty((JArray)layout["groups"][0]["threads"]);
        JObject reloaded = ChatOrganization.Normalize(layout, index);
        Assert.Equal(new[] { "legacy", "recent" }, ((JArray)reloaded["groups"][1]["threads"]).Values<string>());
    }

    [Fact]
    public void Creating_a_group_rejects_stale_or_invalid_chats_without_partial_changes()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string group = Create(layout, index, "Existing");
        Assert.Null(Move(layout, index, "recent", group: group).Error);
        string before = layout.ToString();
        JObject[] invalid =
        [
            CreateFromChats(), // source moved since drag began
            CreateFromChats(sourceGroup: group, target: "recent"), // same chat
            CreateFromChats(sourceGroup: group, target: "code"), // different mode
            CreateFromChats(sourceGroup: group, target: "child"), // session, not a root
            CreateFromChats(sourceGroup: group, target: "foreign"), // not owned
            CreateFromChats(sourceGroup: group, targetGroup: group), // target already grouped
            new JObject { ["action"] = "createGroupFromChats", ["name"] = "Pair", ["mode"] = "chat", ["threadId"] = "recent", ["targetThreadId"] = "legacy" }, // missing placement preconditions
            new JObject { ["action"] = "createGroupFromChats", ["name"] = "Existing", ["mode"] = "chat", ["threadId"] = "recent", ["targetThreadId"] = "legacy", ["sourceGroupId"] = group, ["targetGroupId"] = null }
        ];
        foreach (JObject command in invalid)
        {
            Assert.NotNull(ChatOrganization.Apply(layout, command, index).Error);
            Assert.Equal(before, layout.ToString());
        }
        Assert.Null(Move(layout, index, "legacy", group: group).Error);
        before = layout.ToString();
        Assert.NotNull(ChatOrganization.Apply(layout, CreateFromChats(sourceGroup: group), index).Error); // target moved since drag began
        Assert.Equal(before, layout.ToString());
    }

    [Fact]
    public void Joining_a_chats_group_requires_both_placements_to_remain_current()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string first = Create(layout, index, "First");
        string second = Create(layout, index, "Second");
        Assert.Null(Move(layout, index, "legacy", group: first).Error);
        JObject join = new() { ["action"] = "joinChatGroup", ["mode"] = "chat", ["threadId"] = "recent", ["targetThreadId"] = "legacy",
            ["sourceGroupId"] = null, ["targetGroupId"] = first };
        Assert.Null(ChatOrganization.Apply(layout, join, index).Error);
        Assert.Equal(new[] { "legacy", "recent" }, ((JArray)layout["groups"][0]["threads"]).Values<string>());
        Assert.Null(Move(layout, index, "recent").Error);
        Assert.Null(Move(layout, index, "legacy", group: second).Error);
        string before = layout.ToString();
        Assert.NotNull(ChatOrganization.Apply(layout, join, index).Error); // target moved since drop
        Assert.Equal(before, layout.ToString());
        join["targetGroupId"] = second;
        Assert.Null(Move(layout, index, "recent", group: first).Error);
        before = layout.ToString();
        Assert.NotNull(ChatOrganization.Apply(layout, join, index).Error); // source moved since drop
        Assert.Equal(before, layout.ToString());
        join["threadId"] = "foreign";
        Assert.NotNull(ChatOrganization.Apply(layout, join, index).Error);
        Assert.Equal(before, layout.ToString());
    }

    [Fact]
    public void Empty_groups_survive_normalization_and_names_are_mode_scoped()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string chatGroup = Create(layout, index, " Stories ");
        string codeGroup = Create(layout, index, "Stories", "code");
        Assert.NotEqual(chatGroup, codeGroup);
        Assert.NotNull(ChatOrganization.Apply(layout, new JObject { ["action"] = "createGroup", ["mode"] = "chat", ["name"] = "stories" }, index).Error);
        JObject again = ChatOrganization.Normalize(layout, index);
        Assert.Equal(2, ((JArray)again["groups"]).Count);
        Assert.Equal("Stories", again["groups"][0]["name"].Value<string>());
        Assert.Empty((JArray)again["groups"][0]["threads"]);
    }

    [Fact]
    public void Moves_and_reorders_materialize_unordered_chats_without_losing_members()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string group = Create(layout, index);
        Assert.Null(Move(layout, index, "legacy", group: group).Error);
        Assert.Null(Move(layout, index, "recent", group: group, before: "legacy").Error);
        Assert.Equal(new[] { "recent", "legacy" }, ((JArray)layout["groups"][0]["threads"]).Values<string>());
        Assert.Null(Move(layout, index, "legacy").Error);
        Assert.Equal(new[] { "recent" }, ((JArray)layout["groups"][0]["threads"]).Values<string>());
        Assert.Equal(new[] { "legacy" }, ((JArray)layout["ungrouped"]["chat"]).Values<string>());
        Assert.Null(Move(layout, index, "recent", before: "legacy").Error);
        Assert.Equal(new[] { "recent", "legacy" }, ((JArray)layout["ungrouped"]["chat"]).Values<string>());
    }

    [Fact]
    public void Deleting_group_ungroups_chats_and_does_not_modify_index()
    {
        JArray index = Index();
        string before = index.ToString();
        JObject layout = Empty(index);
        string group = Create(layout, index);
        Assert.Null(Move(layout, index, "legacy", group: group).Error);
        Assert.Null(ChatOrganization.Apply(layout, new JObject { ["action"] = "deleteGroup", ["groupId"] = group }, index).Error);
        Assert.Empty((JArray)layout["groups"]);
        Assert.Equal(new[] { "recent", "legacy" }, ((JArray)layout["ungrouped"]["chat"]).Values<string>());
        Assert.Equal(before, index.ToString());
    }

    [Fact]
    public void Other_users_missing_chats_child_sessions_and_wrong_modes_are_rejected()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string group = Create(layout, index);
        Assert.NotNull(Move(layout, index, "other-user-chat", group: group).Error);
        Assert.NotNull(Move(layout, index, "child", group: group).Error);
        Assert.NotNull(Move(layout, index, "code", group: group).Error);
        Assert.NotNull(Move(layout, index, "code", "code", group).Error);
        Assert.NotNull(ChatOrganization.Apply(layout, new JObject { ["action"] = "moveChat", ["threadId"] = "recent", ["mode"] = "chat", ["groupId"] = new JObject() }, index).Error);
        Assert.NotNull(ChatOrganization.Apply(layout, new JObject { ["action"] = "moveChat", ["threadId"] = "recent", ["mode"] = "chat", ["beforeThreadId"] = 42 }, index).Error);
        Assert.Empty((JArray)layout["groups"][0]["threads"]);
    }

    [Fact]
    public void Deleted_and_changed_mode_chats_are_filtered_without_losing_empty_group()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string group = Create(layout, index);
        Assert.Null(Move(layout, index, "recent", group: group).Error);
        Assert.Null(Move(layout, index, "legacy", group: group).Error);
        index.OfType<JObject>().Single(t => t.Value<string>("id") == "recent")["mode"] = "code";
        index.OfType<JObject>().Single(t => t.Value<string>("id") == "legacy").Remove();
        JObject reloaded = ChatOrganization.Normalize(layout, index);
        Assert.Single((JArray)reloaded["groups"]);
        Assert.Empty((JArray)reloaded["groups"][0]["threads"]);
        Assert.Null(Move(reloaded, index, "recent", "code").Error);
        Assert.Equal(new[] { "recent", "code" }.Order(), ((JArray)reloaded["ungrouped"]["code"]).Values<string>().Order());
    }

    [Fact]
    public void Group_reorder_requires_a_destination_in_the_same_mode()
    {
        JArray index = Index();
        JObject layout = Empty(index);
        string first = Create(layout, index, "First");
        string second = Create(layout, index, "Second");
        string code = Create(layout, index, "Code", "code");
        Assert.NotNull(ChatOrganization.Apply(layout, new JObject { ["action"] = "moveGroup", ["groupId"] = first, ["beforeGroupId"] = code }, index).Error);
        Assert.Null(ChatOrganization.Apply(layout, new JObject { ["action"] = "moveGroup", ["groupId"] = second, ["beforeGroupId"] = first }, index).Error);
        Assert.Equal(new[] { second, first, code }, ((JArray)layout["groups"]).OfType<JObject>().Select(g => g.Value<string>("id")));
    }
}
