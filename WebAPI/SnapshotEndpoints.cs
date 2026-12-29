using System.Buffers.Binary;
using System.IO;
using System.Net.WebSockets;
using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>A single previewed frame. Keep it out of uploads, chat history, memory, tools and provider fallback.</summary>
public static class SnapshotEndpoints
{
    /// <summary>Ask the selected local vision backend one question. Closing the socket stops inference.</summary>
    public static async Task<JObject> LLMAssistantSnapshotWS(WebSocket socket, Session session, JObject rawInput)
    {
        if (session?.User?.HasPermission(LLMAssistantAPI.PermToolVision) != true)
        {
            return new JObject { ["error"] = "Vision tool permission is required." };
        }
        string model = rawInput["model"]?.ToString();
        string question = rawInput["question"]?.ToString().Trim();
        if (string.IsNullOrWhiteSpace(model) || Path.IsPathRooted(model)
            || !int.TryParse(rawInput["backend_id"]?.ToString(), out int backendId) || backendId < 0
            || string.IsNullOrEmpty(question) || question.Length > 2000 || !TryFrame(rawInput["image"]?.ToString(), out string data))
        {
            return new JObject { ["error"] = "Choose a local model, one PNG up to 1280 pixels per side and a question up to 2000 characters." };
        }
        // The general dispatcher can fall back to a remote provider when a backend disappears.
        HartsyLocalLLMProvider local = LLMProviderRegistry.All.OfType<HartsyLocalLLMProvider>()
            .FirstOrDefault(candidate => ((IIndexedModelProvider)candidate).BackendId == backendId);
        LLMModelInfo selected = ((IIndexedModelProvider)local)?.Find(model, true);
        if (!Matches(selected, model, backendId))
        {
            return new JObject { ["error"] = "The selected local vision model is unavailable." };
        }
        using CancellationTokenSource turn = new(TimeSpan.FromMinutes(5));
        ChatEndpoints.CancelToolTurnOnClose(socket, turn, runsTools: true);
        ExtendedLLMInput input = new() { Model = selected.Id, BackendId = backendId, RequestSession = session, UserMessage = question, MaxTokens = 1024 };
        input.Messages.Add(new LLMMessage
        {
            Role = LLMRoles.User,
            Content = question,
            Media = [new LLMMediaAttachment { Type = "base64", MediaType = "image/png", Data = data }]
        });
        try
        {
            string answer = await local.Generate(input, turn.Token);
            return string.IsNullOrWhiteSpace(answer)
                ? new JObject { ["error"] = "The model returned no answer." }
                : new JObject { ["answer"] = answer.Trim() };
        }
        catch (OperationCanceledException)
        {
            return socket.State == WebSocketState.Open ? new JObject { ["error"] = "Snapshot request cancelled or timed out." } : null;
        }
        catch (Exception)
        {
            return new JObject { ["error"] = "The local model could not answer. Check available memory, the vision projector and the Swarm server log." };
        }
    }

    internal static bool Matches(LLMModelInfo info, string model, int backendId)
        => info?.Provider == "hartsy-local" && info.BackendId == backendId && info.Metadata?.GetValueOrDefault("vision") == "true"
            && (info.Id == model || info.GgufPartIds?.Contains(model, StringComparer.Ordinal) == true);

    /// <summary>Bound the encoded size and PNG dimensions before the provider decodes the image.</summary>
    internal static bool TryFrame(string uri, out string data)
    {
        const string Prefix = "data:image/png;base64,";
        data = null;
        if (uri is null || uri.Length > 9_000_000 || !uri.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        data = uri[Prefix.Length..];
        byte[] bytes = new byte[data.Length / 4 * 3];
        return Convert.TryFromBase64String(data, bytes, out int length) && length >= 33
            && bytes[0] == 0x89 && bytes.AsSpan(1, 15).SequenceEqual("PNG\r\n\u001a\n\0\0\0\rIHDR"u8)
            && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is > 0 and <= 1280
            && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is > 0 and <= 1280;
    }
}
