using Hartsy.Extensions.LLMAssistant.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Hartsy.Extensions.LLMAssistant.Tests;

public class CharacterSheetTests
{
    [Fact]
    public void CharacterDetailsStayInChatAndCanBeCleared()
    {
        JObject payload = new()
        {
            ["id"] = "mara",
            ["name"] = "Mara",
            [CharacterSheet.Key] = new JObject { ["identity"] = "A lighthouse keeper.", ["voice"] = "Clipped sentences." }
        };
        Assert.Null(AssistantService.ValidateAssistant(payload, "mara", new JObject()));
        JObject saved = AssistantService.MergeForSave(payload, null, false);
        Assert.Contains("Identity and background: A lighthouse keeper.", CharacterSheet.Guidance(saved, null, null));
        Assert.Empty(CharacterSheet.Guidance(saved, InstructionIds.Chat, new JObject { ["mode"] = "code" }));
        Assert.Empty(CharacterSheet.Guidance(saved, InstructionIds.Caption, null));
        payload[CharacterSheet.Key] = JValue.CreateNull();
        Assert.Empty(CharacterSheet.Guidance(AssistantService.MergeForSave(payload, saved, false), InstructionIds.Chat, null));
    }

    [Fact]
    public void ValidationRejectsUnexpectedFieldsAndOversizedText()
    {
        Assert.NotNull(CharacterSheet.Validate(new JObject { ["voice"] = new string('x', CharacterSheet.FieldLimit + 1) }));
        Assert.NotNull(CharacterSheet.Validate(new JObject { ["unknown"] = "Value" }));
        Assert.NotNull(CharacterSheet.Validate(new JObject { ["voice"] = new JArray("Value") }));
    }
}
