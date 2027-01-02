using Hartsy.Extensions.LLMAssistant.Services;
using Hartsy.Extensions.LLMAssistant.WebAPI;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class SettingsPatchTests
{
    [Theory]
    [InlineData(0, true, false, true, false)]
    [InlineData(0, true, false, true, true)]
    [InlineData(1, true, false, true, false)]
    [InlineData(0, true, true, false, false)]
    [InlineData(0, true, true, false, true)]
    [InlineData(0, false, false, false, false)]
    public void RefreshSwarmieOnlyChangesShippedBuiltInPrompts(int version, bool builtIn, bool edited, bool refresh, bool objectFormat)
    {
        JObject settings = SettingsService.DefaultSettings;
        JObject assistant = (JObject)settings["assistants"]["default"];
        string prompt = (version == 0 ? DefaultInstructions.LegacySwarmie0 : DefaultInstructions.LegacySwarmie1)
            .ReplaceLineEndings("\r\n");
        if (edited)
        {
            prompt += "\nUse British spelling.";
        }
        assistant["isBuiltIn"] = builtIn;
        assistant["instructions"]["chat"] = objectFormat
            ? new JObject { ["default"] = prompt, ["variants"] = new JArray(new JObject { ["text"] = "Keep my variant." }) }
            : new JValue(prompt);
        JObject expected = (JObject)settings.DeepClone();
        if (refresh)
        {
            JToken instruction = expected["assistants"]["default"]["instructions"]["chat"];
            ((JValue)(objectFormat ? instruction["default"] : instruction)).Value = DefaultInstructions.Swarmie;
        }

        SettingsService.RefreshShippedSwarmie(settings);
        SettingsService.RefreshShippedSwarmie(settings);

        Assert.True(JToken.DeepEquals(expected, settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenericSaveCannotCopyAProfileOrDedicatedSettingsIntoEitherLayer(bool shared)
    {
        JObject stale = new()
        {
            ["session_id"] = "transport", ["scope"] = "shared", ["settings"] = new JObject(),
            ["modelContext"] = new JObject { ["small"] = new JObject { ["smartTools"] = true } },
            ["tools"] = new JObject(), ["assistants"] = new JObject(), ["imageTools"] = new JObject(),
            ["memoryAdmin"] = new JObject(), ["memoryExtraction"] = new JObject(),
            ["codeMode"] = new JObject { ["verifyNudge"] = false },
            ["parameters"] = new JObject { ["temperature"] = 0.0 }
        };
        foreach (string key in SettingsService.ServerOnlyKeys)
        {
            stale[key] = new JObject();
        }
        JObject patch = SettingsEndpoints.FilterIncoming(stale, shared);
        Assert.Equal(shared ? 2 : 1, patch.Count);
        Assert.Equal(0.0, patch["parameters"].Value<double>("temperature"));
        Assert.Equal(shared, patch.ContainsKey("codeMode"));
        Assert.True(stale["modelContext"]["small"].Value<bool>("smartTools"));

        JObject layer = new() { ["modelContext"] = new JObject { ["large"] = new JObject { ["contextWindow"] = 8192 } } };
        layer.Merge(patch, SettingsService.MergeSettings);
        Assert.Null(layer["modelContext"]["small"]);
        Assert.Equal(8192, layer["modelContext"]["large"].Value<int>("contextWindow"));
    }

    [Fact]
    public void ProfileSaveAndResetOnlyTouchTheChosenModel()
    {
        JObject layer = new() { ["ui"] = new JObject { ["showTokens"] = false } };
        Assert.True(ContextEndpoints.SetModelEntry(layer, "a", new JObject { ["smartTools"] = true }));
        Assert.True(ContextEndpoints.SetModelEntry(layer, "b", new JObject { ["keepRecentMessages"] = 8 }));
        Assert.True(ContextEndpoints.SetModelEntry(layer, "a", null));
        Assert.False(ContextEndpoints.SetModelEntry(layer, "a", null));
        Assert.Equal(8, ContextProfileService.Resolve("b", layer).KeepRecentMessages);
        Assert.True(ContextEndpoints.SetModelEntry(layer, "b", null));
        Assert.Null(layer["modelContext"]);
        Assert.False(layer["ui"].Value<bool>("showTokens"));
    }

    [Fact]
    public async Task AnInvalidScopeDoesNotFallBackToPersonalForWritesOrResets()
    {
        Assert.True(SettingsEndpoints.TryReadScope(new JObject(), out bool defaultShared));
        Assert.False(defaultShared);
        Assert.True(SettingsEndpoints.TryReadScope(new JObject { ["scope"] = "SHARED" }, out bool shared));
        Assert.True(shared);
        JObject invalid = new() { ["scope"] = "shraed", ["modelId"] = "small", ["values"] = new JObject() };
        Assert.False((await SettingsEndpoints.LLMAssistantSaveSettings(null, invalid)).Value<bool>("success"));
        Assert.False((await SettingsEndpoints.LLMAssistantResetSettings(null, invalid)).Value<bool>("success"));
        Assert.False((await ContextEndpoints.LLMAssistantSaveContextProfile(null, invalid)).Value<bool>("success"));
        Assert.False((await ContextEndpoints.LLMAssistantResetContextProfile(null, invalid)).Value<bool>("success"));
    }

    [Fact]
    public void LegacyCompanionPreferenceOverridesDefaultsButNeverAnExplicitAskChoice()
    {
        JObject defaults = SettingsService.BuildDefaultCompanionSettings();
        Assert.True(defaults["buttons"].Value<bool>("ask"));
        Assert.Null(defaults["buttons"]["companion_ask"]);
        JObject buttons = new() { ["companion_ask"] = false, ["daily_tip"] = false };
        JObject layer = new() { ["companion"] = new JObject { ["buttons"] = buttons } };
        JObject legacy = SettingsEndpoints.FilterIncoming(layer);
        defaults.Merge(legacy["companion"], SettingsService.MergeSettings);
        Assert.False(defaults["buttons"].Value<bool>("ask"));
        Assert.False(defaults["buttons"].Value<bool>("daily_tip"));
        buttons["ask"] = true;
        SettingsService.NormalizeCompanionButtons(layer);
        Assert.True(buttons.Value<bool>("ask"));
        Assert.Null(buttons["companion_ask"]);
    }
}
