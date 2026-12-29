using Hartsy.ModelSpec;
using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.LLMAssistant.Services.PromptStyles;

/// <summary>What a model file says about how it is prompted, from flat <c>modelspec.prompt_*</c> keys in its safetensors header (the ModelSpec convention core already reads for other fields). Any tool that
/// makes the file may write them; the extension only reads, never depends on who wrote them. Every field is optional: unset means "not stated", never "no". Values outside the known vocabulary are dropped,
/// so a file cannot make a style do something unexpected.</summary>
/// <param name="Format"><c>modelspec.prompt_format</c>: <see cref="PromptStyle.FormatText"/>, tags or json, or null.</param>
/// <param name="Negative"><c>modelspec.prompt_negative</c>: none, separate or inline, or null.</param>
/// <param name="Supports"><c>modelspec.prompt_supports</c>: a comma list from <see cref="PromptStyle.KnownSupports"/>, or null when the key is absent (an empty list means none).</param>
/// <param name="Boxes"><c>modelspec.prompt_boxes</c>: axis order and scale such as <c>yxyx-1000</c>, or null.</param>
/// <param name="Encoders"><c>modelspec.prompt_encoder</c>: a comma list from clip, t5, llm, vlm, or null.</param>
public sealed record ModelPromptFacts(string Format, string Negative, string[] Supports, string Boxes, string[] Encoders)
{
    /// <summary>The header keys this reads.</summary>
    public const string KeyFormat = MetadataKeys.PromptFormat, KeyNegative = MetadataKeys.NegativeMode, KeySupports = MetadataKeys.PromptCapability,
        KeyBoxes = MetadataKeys.BoxOrder, KeyEncoder = MetadataKeys.TextEncoder;

    private static readonly string[] PromptKeys = [KeyFormat, KeyNegative, KeySupports, KeyBoxes, KeyEncoder];

    /// <summary>The text encoder kinds a file may name.</summary>
    public static readonly string[] KnownEncoders = ["clip", "t5", "llm", "vlm"];

    /// <summary>The longest value read from one key.</summary>
    public const int MaxValueChars = MetadataKeys.MaxPromptChars;

    /// <summary>Reads the facts from a header's <c>__metadata__</c> map, or returns null when it has none of the keys (or is null).</summary>
    public static ModelPromptFacts FromMetadata(JObject metadata)
    {
        if (metadata is null)
        {
            return null;
        }
        // A header may also contain a large thumbnail or private vendor metadata.
        Dictionary<string, string> declarations = new(StringComparer.Ordinal);
        foreach (string key in PromptKeys)
        {
            if (metadata[key] is JValue { Type: JTokenType.String, Value: string text } && text.Trim() is { Length: <= MaxValueChars } value)
            {
                declarations[key] = value;
            }
        }
        if (declarations.Count == 0)
        {
            return null;
        }
        PromptFacts facts = ModelSpecDocument.FromHeader(declarations).Prompt;
        if (facts.Format is null && facts.Negative is null && facts.Supports is null && facts.Boxes is null && facts.Encoders is null)
        {
            return null;
        }
        // The extension's existing style documents and HTTP responses use lower-case strings.
        return new ModelPromptFacts(facts.Format?.ToString().ToLowerInvariant(), facts.Negative?.ToString().ToLowerInvariant(),
            facts.Supports?.Select(item => item == PromptCapability.TextRendering ? "text-rendering" : item.ToString().ToLowerInvariant()).ToArray(),
            facts.Boxes is null ? null : declarations[KeyBoxes].ToLowerInvariant(),
            facts.Encoders?.Select(item => item.ToString().ToLowerInvariant()).ToArray());
    }

    /// <summary>Whether the model's header says it takes <paramref name="capability"/> (an entry of <see cref="PromptStyle.KnownSupports"/>). False when the header does not say.</summary>
    public bool Has(string capability) => Supports is not null && Supports.Contains(capability, StringComparer.OrdinalIgnoreCase);
}
