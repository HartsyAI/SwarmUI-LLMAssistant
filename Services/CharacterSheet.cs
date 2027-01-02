using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Optional fictional profile. These details belong to the assistant, separate from
/// the user's saved memories and the evolving continuity of an individual chat.</summary>
internal static class CharacterSheet
{
    internal const string Key = "characterSheet";
    internal const int FieldLimit = 800;

    private static readonly (string Key, string Label)[] Fields =
    [
        ("identity", "Identity and background"),
        ("motivation", "Motivations and values"),
        ("voice", "Voice and mannerisms"),
        ("appearance", "Appearance"),
        ("references", "Visual reference notes"),
        ("boundaries", "Story boundaries")
    ];

    internal static string Validate(JToken sheet)
    {
        if (sheet is null || sheet.Type == JTokenType.Null)
        {
            return null;
        }
        if (sheet is not JObject data)
        {
            return "Character sheet must be an object.";
        }
        foreach (JProperty field in data.Properties())
        {
            if (!Fields.Any(item => item.Key == field.Name) || field.Value.Type != JTokenType.String
                || field.Value.Value<string>().Length > FieldLimit)
            {
                return $"Character sheet fields must be supported text fields of at most {FieldLimit} characters.";
            }
        }
        return null;
    }

    internal static string Guidance(JObject assistant, string instructionId, JObject thread)
    {
        if ((!string.IsNullOrEmpty(instructionId) && instructionId != InstructionIds.Chat) || CodeModeService.IsCodeThread(thread)
            || assistant?[Key] is not JObject sheet)
        {
            return "";
        }
        List<string> details = [];
        foreach ((string key, string label) in Fields)
        {
            if (sheet[key] is JValue { Value: string value } && !string.IsNullOrWhiteSpace(value))
            {
                string text = value.Trim();
                details.Add($"{label}: {text[..Math.Min(text.Length, FieldLimit)]}");
            }
        }
        return details.Count == 0 ? "" : "\n\n# Character sheet\nUse these fictional details when writing the character or describing them for an image.\n"
            + string.Join("\n", details);
    }
}
