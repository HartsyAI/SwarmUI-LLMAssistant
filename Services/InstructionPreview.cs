using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Request-local provenance collected while preparing an instruction preview. Never persisted or cached.</summary>
public sealed class InstructionPreview
{
    public readonly JObject Settings;
    public readonly JObject Source = [];
    public readonly JArray Sections = [];
    /// <summary>Built-in tool ids omitted for this request by Smart Tool Selection.</summary>
    public readonly JArray OmittedTools = [];
    private string previous = "";

    public InstructionPreview(User user, JObject settings = null)
    {
        Settings = settings ?? SettingsService.GetMergedSettings(user);
    }

    public void Describe(string id, string mode, LLMModelInfo model, User user)
    {
        ResolvedAssistant assistant = AssistantResolver.Resolve(id, user, Settings);
        InstructionVariant winner = assistant.Winner(mode ?? InstructionIds.Chat, model);
        bool fallback = string.IsNullOrEmpty(winner?.Text);
        JObject layer = fallback ? null : Settings["assistants"]?[winner.SourceId ?? id] as JObject;
        Source["assistant"] = assistant.Name;
        Source["mode"] = mode ?? InstructionIds.Chat;
        Source["sourceId"] = layer?["id"];
        Source["name"] = layer?["name"] ?? "Settings default";
        Source["scope"] = layer?["_scope"];
        Source["kind"] = fallback ? "Default" : winner.Matcher.Kind.ToString();
        Source["pattern"] = fallback ? "" : winner.Matcher.Pattern;
    }

    public JObject Snapshot(ExtendedLLMInput input, string assistantId, JObject budget = null) => new()
    {
        ["assistantId"] = assistantId, ["model"] = input.Model, ["prompt"] = input.SystemPrompt,
        ["source"] = Source, ["sections"] = Sections, ["tools"] = input.Tools?.Count ?? 0,
        ["budget"] = budget,
        ["omittedTools"] = OmittedTools,
        // Describe the actual selected branch after context fitting. Avoid duplicating attachments or tool results.
        ["history"] = new JArray(input.Messages.Where(message => message.Role != LLMRoles.System).Select(message => new JObject
        {
            ["role"] = message.Role,
            ["characters"] = message.Content?.Length ?? 0,
            ["attachments"] = message.Media?.Count ?? 0,
            ["calls"] = message.ToolCalls?.Count ?? 0
        })),
        // Show the descriptions prepared for this turn. Never include handler settings or tool results.
        ["toolDescriptions"] = new JArray((input.Tools ?? []).Select(tool => new JObject
        {
            ["id"] = tool.Value<string>("id"),
            ["description"] = tool.Value<string>("description")
        }))
    };

    /// <summary>Offsets into the actual assembled prompt (UTF-16 on both sides).</summary>
    public void Record(string label, string prompt)
    {
        prompt ??= "";
        int end = prompt.Length;
        int length = previous.Length;
        // A model style normalizes trailing newlines on the preceding instruction.
        if (length > 0 && !prompt.StartsWith(previous, StringComparison.Ordinal))
        {
            length = previous.TrimEnd('\r', '\n').Length;
            if (Sections.Last is JObject last)
            {
                last["end"] = length;
            }
        }
        if (end > length)
        {
            Sections.Add(new JObject { ["label"] = label, ["start"] = length, ["end"] = end });
        }
        previous = prompt;
    }
}
