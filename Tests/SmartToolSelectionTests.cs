using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class SmartToolSelectionTests
{
    private static JObject Thread(string message) => new()
    {
        ["messages"] = new JArray(new JObject { ["id"] = "q", ["role"] = "user", ["content"] = message }),
        ["activeLeafId"] = "q"
    };

    private static JObject Tool(string id) => new() { ["id"] = id, ["handlerId"] = id, ["isBuiltIn"] = true };

    [Fact]
    public void OnlyConfirmedNativeToolsDefaultOnAndOverridesWin()
    {
        LLMs.LLMModelInfo info = new() { Provider = "hartsy-local", SupportsTools = true };
        ModelContextProfile profile = ModelContextProfile.Defaults;
        Assert.True(ContextProfileService.WithToolDefault(profile, info, null).SmartTools);
        Assert.False(ContextProfileService.WithToolDefault(profile, info, new JObject { ["smartTools"] = false }).SmartTools);
        Assert.False(ContextProfileService.WithToolDefault(profile, info, null,
            new JObject { ["contextProfile"] = new JObject { ["smartTools"] = false } }).SmartTools);
        info.SupportsTools = null;
        Assert.False(ContextProfileService.WithToolDefault(profile, info, null).SmartTools);
        info.SupportsTools = true;
        info.Provider = "remote";
        Assert.False(ContextProfileService.WithToolDefault(profile, info, null).SmartTools);
    }

    [Fact]
    public void OnlyTheChosenModelOptsInAndTheValueMustBeBoolean()
    {
        JObject entry = ContextProfileService.CleanEntry(new JObject { ["smartTools"] = true });
        JObject settings = new() { ["modelContext"] = new JObject { ["small"] = entry } };
        Assert.True(ContextProfileService.Resolve("small", settings).SmartTools);
        Assert.False(ContextProfileService.Resolve("large", settings).SmartTools);
        Assert.False(ContextProfileService.Resolve("small", settings, new JObject { ["contextProfile"] = new JObject { ["smartTools"] = false } }).SmartTools);
        Assert.Empty(ContextProfileService.CleanEntry(new JObject { ["smartTools"] = "yes" }));
    }

    [Fact]
    public void SelectsOnlyFromEnabledToolsAndLeavesCustomDefinitionsIntact()
    {
        JObject defaults = ToolRegistryService.BuildDefaultTools();
        JObject list = (JObject)defaults["file_list"];
        JObject read = (JObject)defaults["file_read"];
        read["description"] = "Custom description";
        JObject custom = new() { ["id"] = "lookup", ["handlerId"] = "mcp" };
        List<JObject> enabled = [Tool("swarm_docs"), list, read, custom];
        string before = list.ToString();
        InstructionPreview preview = new(null, new JObject());
        List<JObject> selected = SmartToolSelection.Select(enabled, Thread("List my files."), null, preview);
        Assert.Equal(new[] { "file_list", "file_read", "lookup" }, selected.Select(tool => tool.Value<string>("id")));
        Assert.Equal("swarm_docs", Assert.Single(preview.OmittedTools).ToString());
        Assert.True(selected[0].Value<string>("description").Length < list.Value<string>("description").Length);
        Assert.True(JToken.DeepEquals(list["parameters"], selected[0]["parameters"]));
        Assert.Equal(before, list.ToString());
        Assert.Same(read, selected[1]);
        Assert.Same(custom, selected[2]);
    }

    [Fact]
    public void NamedFilesAndMultilingualRequestsKeepTheirInputTools()
    {
        List<JObject> tools = [Tool("file_read"), Tool("generate_image"), Tool("swarm_docs"), Tool("web_search")];
        foreach (string request in new[] { "Draw from reference.md", "Dibuja una imagen del archivo", "Dessine le fichier", "Zeichne ein Bild aus der Datei" })
        {
            List<JObject> selected = SmartToolSelection.Select(tools, Thread(request), null, null);
            Assert.Equal(tools.Take(2), selected);
        }
        Assert.Same(tools, SmartToolSelection.Select(tools, Thread("Tell me about MD"), null, null));
        Assert.Same(tools[3], Assert.Single(SmartToolSelection.Select(tools, Thread("Météo à Paris"), null, null)));
    }

    [Fact]
    public void CompoundRequestsKeepAllRelevantGroupsAndTheActiveBranchWins()
    {
        List<JObject> tools = [Tool("generate_image"), Tool("swarm_docs"), Tool("list_loras"), Tool("memory_read")];
        JObject thread = Thread("Draw a picture using SwarmUI documentation");
        ((JArray)thread["messages"]).Add(new JObject { ["id"] = "other", ["role"] = "user", ["content"] = "Recall my preferences" });
        List<JObject> selected = SmartToolSelection.Select(tools, thread, null, null);
        Assert.Equal(tools.Take(3), selected);
    }

    [Fact]
    public void ExplicitGenerationOnlyOmitsOtherKnownBuiltInsForThisTurn()
    {
        JObject defaults = ToolRegistryService.BuildDefaultTools();
        JObject image = (JObject)defaults["generate_image"];
        JObject alias = Tool("my_files");
        alias["handlerId"] = "file_read";
        JObject external = new() { ["id"] = "lookup", ["handlerId"] = "mcp" };
        List<JObject> tools = [Tool("file_read"), image, alias, external, Tool("swarm_docs"), Tool("future_tool")];
        string before = image.ToString();
        InstructionPreview preview = new(null, new JObject());
        List<JObject> selected = SmartToolSelection.Select(tools, Thread("a lighthouse"), "GENERATE_IMAGE", preview);
        Assert.Equal(new[] { "generate_image", "my_files", "lookup", "future_tool" }, selected.Select(t => t.Value<string>("id")));
        Assert.Equal(new[] { "file_read", "swarm_docs" }, preview.OmittedTools.Select(t => t.ToString()));
        Assert.True(selected[0].Value<string>("description").Length < image.Value<string>("description").Length);
        Assert.Contains("Copy an exact prompt verbatim", selected[0].Value<string>("description"));
        Assert.True(JToken.DeepEquals(image["parameters"], selected[0]["parameters"]));
        Assert.Equal(before, image.ToString());
        Assert.Same(tools, SmartToolSelection.Select(tools, Thread("Hi"), null, null));
        image["description"] = "Use our house style.";
        Assert.Same(image, SmartToolSelection.Select(tools, Thread("Hi"), "generate_image", null)[0]);
    }

    [Fact]
    public void ExplicitGenerationCannotEnableAMissingToolOrNarrowCodeMode()
    {
        List<JObject> tools = [Tool("swarm_docs")];
        JObject thread = Thread("draw");
        Assert.Same(tools, SmartToolSelection.Select(tools, thread, "generate_image", null));
        tools.Add(Tool("generate_image"));
        thread["mode"] = "code";
        Assert.Same(tools, SmartToolSelection.Select(tools, thread, "generate_image", null));
    }

    [Fact]
    public void PreservesChoicesOnUnknownRequestsAfterToolsInCodeModeAndWhenForced()
    {
        List<JObject> tools = [Tool("generate_image"), Tool("swarm_docs")];
        JObject thread = Thread("Draw a portrait");
        Assert.Same(tools, SmartToolSelection.Select(tools, Thread("Tell me a story"), null, null));
        Assert.Same(tools, SmartToolSelection.Select(tools, Thread("List my files"), null, null));
        Assert.Same(tools, SmartToolSelection.Select(tools, thread, "swarm_docs", null));
        thread["mode"] = "code";
        Assert.Same(tools, SmartToolSelection.Select(tools, thread, null, null));
        thread["mode"] = "chat";
        thread["messages"][0]["parentId"] = "prior";
        ((JArray)thread["messages"]).AddFirst(new JObject { ["id"] = "prior", ["role"] = "assistant", ["toolCalls"] = new JArray(new JObject()) });
        Assert.Same(tools, SmartToolSelection.Select(tools, thread, null, null));
    }
}
