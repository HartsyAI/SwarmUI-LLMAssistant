using System.Text.RegularExpressions;
using HartsyInference.Engine.Requests;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Log the final generation request at the provider boundary. Never pass HTTP headers, backend settings or a session here.</summary>
internal static class LLMRequestLog
{
    internal static void Remote(int? backendId, bool anthropic, JObject body)
        => Write(backendId, anthropic ? "anthropic" : "openai", null, body, null);

    internal static void Local(int? backendId, string model, TextRequest request)
        => Write(backendId, "hartsy-local", model, null, request);

    private static void Write(int? backendId, string provider, string model, JObject remote, TextRequest local)
    {
        // Swarm tracks messages in memory even below the console threshold. Gate before touching the payload.
        if (Logs.MinimumLevel != Logs.LogLevel.Verbose)
        {
            return;
        }
        string id = Guid.NewGuid().ToString("N")[..12];
        void Log(string label, string text) => Logs.Verbose($"[LLMAssistant][{label}][{id}] {text}");
        try
        {
            bool native = local is not null;
            JObject body = native
                ? JObject.FromObject(local, JsonSerializer.Create(new JsonSerializerSettings { Converters = { new StringEnumConverter() } }))
                : (JObject)remote.DeepClone();
            Redact(body);
            // Preserve the compact provider payload before formatting the private copy for people.
            string raw = body.ToString(Formatting.None);
            string messagesKey = native ? "Messages" : "messages";
            string toolsKey = native ? "Tools" : "tools";
            JArray messages = body[messagesKey] as JArray ?? [];
            JArray tools = body[toolsKey] as JArray ?? [];
            List<string> system = [];
            if (body["SystemPrompt"]?.Type == JTokenType.String)
            {
                system.Add(body.Value<string>("SystemPrompt"));
            }
            List<string> turns = [];
            foreach (JObject message in messages.OfType<JObject>())
            {
                string role = message.Value<string>(native ? "Role" : "role") ?? "unknown";
                string content = Content(message[native ? "Content" : "content"]);
                if (role.Equals("system", StringComparison.OrdinalIgnoreCase))
                {
                    system.Add(content);
                    content = $"(see SystemPrompt #{system.Count})";
                }
                string turn = $"{turns.Count + 1:00}  {role.ToUpperInvariant()}";
                if (content.Length > 0)
                {
                    turn += Block(content);
                }
                // Include tool calls, results' call IDs and attachment metadata without empty native fields.
                JObject extra = new(message.Properties().Where(p => p.Name is not ("role" or "Role" or "content" or "Content")
                    && p.Value.Type != JTokenType.Null));
                if (extra.Count > 0)
                {
                    turn += Block(extra.ToString(Formatting.Indented));
                }
                turns.Add(turn);
            }
            string modelName = native ? Scrub(model) : body.Value<string>("model");
            string engine = native ? $"  |  HartsyInference {HartsyLocalLLMProvider.EngineVersion}" : "";
            Log("Request", $"{JsonConvert.ToString(modelName)}  |  {provider}  |  backend {backendId?.ToString() ?? "unknown"}{engine}");
            Log("Parameters", Parameters(body));
            Log("SystemPrompt", system.Count == 0 ? "None" : system.Count == 1 ? "#1" + Block(system[0]) : Block(
                string.Join("\n\n", system.Select((s, i) => $"#{i + 1}\n{s}"))));
            Log("Messages", $"{messages.Count} total" + Block(string.Join("\n\n", turns)));
            Log("Tools", tools.Count == 0 ? "None" : Block(FormatTools(tools, native)));
            Log("RawRequest", raw);
        }
        catch (Exception ex)
        {
            // A diagnostic must never block generation or echo a failed serialization's input.
            Logs.Verbose($"[LLMAssistant][Request][{id}] Could not log request ({ex.GetType().Name}).");
        }
    }

    /// <summary>Indent every continuation line. Keep terminal controls in prompt text inert in both Swarm's log viewer and console.</summary>
    private static string Block(string text) => "\n    " + Regex.Replace(text.ReplaceLineEndings("\n    "),
        @"[\x00-\x08\x0b-\x1f\x7f-\x9f]", match => $"\\u{(int)match.Value[0]:x4}");

    private static string Content(JToken content) => content switch
    {
        JArray parts => string.Join("\n", parts.Select(part => part is JObject obj && (string)obj["type"] == "text"
            ? obj.Value<string>("text") : part.ToString(Formatting.Indented))),
        { Type: JTokenType.String } => content.Value<string>(),
        _ => ""
    };

    /// <summary>Leave unset engine defaults in RawRequest and group the supplied settings into short rows.</summary>
    private static string Parameters(JObject body)
    {
        List<string> fields = [];
        foreach (JProperty p in body.Properties())
        {
            if (p.Value.Type != JTokenType.Null && p.Name is not ("model" or "Messages" or "messages" or "Tools" or "tools" or "SystemPrompt"))
            {
                fields.Add($"{p.Name}={p.Value.ToString(Formatting.None)}");
            }
        }
        return fields.Count == 0 ? "Defaults" : Block(string.Join("\n", fields.Chunk(4).Select(row => string.Join("  ", row))));
    }

    /// <summary>HartsyInference carries the JSON schema as a string. Expand it for the Tools entry only.</summary>
    private static string FormatTools(JArray tools, bool native)
    {
        if (native)
        {
            foreach (JObject tool in tools.OfType<JObject>())
            {
                if (tool["JsonSchema"]?.Type == JTokenType.String)
                {
                    try
                    {
                        JObject schema = JObject.Parse(tool.Value<string>("JsonSchema"));
                        Redact(schema);
                        tool["JsonSchema"] = schema;
                    }
                    catch (JsonException)
                    {
                        // Keep a non-object or malformed schema visible as supplied.
                    }
                }
            }
        }
        return tools.ToString(Formatting.Indented);
    }

    // Tool arguments and results can carry JSON encoded as text. Keep the key and replace only the credential.
    private const string SecretKey = @"(?:api[_-]?key|(?:access|refresh)[_-]?token|password|authorization|client[_-]?secret)";
    private static readonly Regex SecretName = new("^" + SecretKey + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveText = new(
        """data:[\w.+/-]+;base64,[\w+/=-]+|\[Attached (?:image|video) URL:[^\r\n]*|Bearer\s+[\w.+/=-]+"""
        + @"|(\b" + SecretKey + """["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*"|'[^']*'|(?:(?:Bearer|Basic)\s+)?[^\s,;&{}\[\]"']+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string Scrub(string text) => text is null ? null : SensitiveText.Replace(text,
        match => match.Groups[1].Success ? match.Groups[1].Value + "\"[redacted]\"" : "[redacted]");

    private static void Redact(JObject body)
    {
        foreach (JValue value in body.Descendants().OfType<JValue>())
        {
            if (value.Value is byte[] bytes)
            {
                value.Value = $"[omitted {bytes.Length} bytes]";
            }
            else if (value.Parent is JProperty { Name: "url", Parent.Parent: JProperty { Name: "image_url" } })
            {
                value.Value = "[omitted media URL]";
            }
            else if (value.Value is string text)
            {
                value.Value = value.Parent is JProperty field && SecretName.IsMatch(field.Name) ? "[redacted]" : Scrub(text);
            }
        }
    }
}
