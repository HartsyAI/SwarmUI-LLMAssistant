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
        string id = Guid.NewGuid().ToString("N");
        void Log(string label, JToken data) => Logs.Verbose($"[LLMAssistant][{label}][{id}] {data.ToString(Formatting.None)}");
        try
        {
            bool native = local is not null;
            JObject body = native
                ? JObject.FromObject(local, JsonSerializer.Create(new JsonSerializerSettings { Converters = { new StringEnumConverter() } }))
                : (JObject)remote.DeepClone();
            Redact(body);
            string messagesKey = native ? "Messages" : "messages";
            string toolsKey = native ? "Tools" : "tools";
            JArray messages = (JArray)body[messagesKey];
            JArray system = [];
            if (body["SystemPrompt"]?.Type == JTokenType.String)
            {
                system.Add(body["SystemPrompt"]);
            }
            foreach (JToken message in messages)
            {
                if (string.Equals(message.Value<string>(native ? "Role" : "role"), "system", StringComparison.OrdinalIgnoreCase))
                {
                    system.Add(message[native ? "Content" : "content"]);
                }
            }
            Log("Request", new JObject
            {
                ["provider"] = provider, ["backendId"] = backendId, ["model"] = native ? Scrub(model) : body.Value<string>("model"),
                ["engine"] = native ? HartsyLocalLLMProvider.EngineVersion : null
            });
            Log("SystemPrompt", system);
            Log("Messages", messages);
            Log("Tools", body[toolsKey] as JArray ?? new JArray());
            Log("RawRequest", body);
            // Only the private log copy is changed. The remaining fields are the provider's actual settings.
            body.Remove(messagesKey);
            body.Remove(toolsKey);
            body.Remove("SystemPrompt");
            Log("Parameters", body);
        }
        catch (Exception ex)
        {
            // A diagnostic must never block generation or echo a failed serialization's input.
            Logs.Verbose($"[LLMAssistant][Request][{id}] Could not log request ({ex.GetType().Name}).");
        }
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
