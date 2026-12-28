using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.Utils;
using SwarmUI.WebAPI;
using Hartsy.Extensions.LLMAssistant.LLMs;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>Routes the LLM backend cards under Server &gt; Backends use to fill their dropdowns (see Assets/llm-backend-cards.js).</summary>
public static class BackendCardAPI
{
    /// <summary>Longest a card waits for a model list, so an offline server cannot hold it for the server's full connect timeout.</summary>
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Registers the card routes. Viewing the backends list is enough, since they change nothing.</summary>
    public static void Register()
    {
        API.RegisterAPICall(LLMAssistantListGpus, false, Permissions.ViewBackendsList);
        API.RegisterAPICall(LLMAssistantListBackendModels, false, Permissions.ViewBackendsList);
    }

    /// <summary>Restricted lists name configured selectors, without probing GPUs outside the list.</summary>
    public static Task<JObject> LLMAssistantListGpus(Session session, string device = "auto", string allowed_gpus = "")
    {
        if (!string.IsNullOrWhiteSpace(allowed_gpus))
        {
            // Startup validates the whole policy even when CPU is selected.
            IReadOnlyList<string> keys;
            try
            {
                keys = LocalMemory.Policy(new() { AllowedGpus = allowed_gpus }).Devices;
            }
            catch (ArgumentException)
            {
                return Task.FromResult(new JObject { ["reason"] = "Use distinct cuda:N or vulkan:N entries in Allowed GPUs." });
            }
            string requested = LocalDeviceChoices.RequestedKind(device);
            if (requested != "cpu")
            {
                return Task.FromResult(RestrictedGpus(requested, keys));
            }
        }
        (string kind, IReadOnlyList<LocalDeviceChoices.Choice> choices) = LocalDeviceChoices.ForDevice(device);
        return Task.FromResult(new JObject
        {
            ["kind"] = kind,
            ["values"] = new JArray(choices.Select(c => c.Value)),
            ["names"] = new JArray(choices.Select(c => c.Name))
        });
    }

    private static JObject RestrictedGpus(string kind, IReadOnlyList<string> keys)
    {
        // Auto matches the first permitted key at an ordinal. Zero is a selector, not a pin,
        // for both Auto and Vulkan. Explicit CUDA 0, in contrast, must be permitted itself.
        Dictionary<string, string> choices = new();
        foreach (string key in keys)
        {
            if (kind != "auto" && !key.StartsWith(kind + ":", StringComparison.Ordinal)) continue;
            if (kind != "cuda") choices.TryAdd("0", key);
            choices.TryAdd(key[(key.IndexOf(':') + 1)..], key);
        }
        if (choices.Count == 0)
        {
            return new JObject { ["reason"] = $"Allowed GPUs contains no {kind} device. Change Device or Allowed GPUs." };
        }
        return new JObject
        {
            ["values"] = new JArray(choices.Keys),
            ["names"] = new JArray(choices.Select(c => c.Key == "0" && kind != "cuda" ? $"Auto (first choice {c.Value})" : c.Value)),
            ["kinds"] = new JArray(choices.Values.Select(key => key.Split(':')[0])),
            ["allows_cuda_split"] = LocalMemory.AllowsCudaSplit(keys)
        };
    }

    /// <summary>Default Model choices for one remote LLM backend, asked with the viewer's own key: the server's list, sorted, or Anthropic's in
    /// its own order (newest first).</summary>
    /// <remarks>An empty list carries its cause in <c>reason</c>, not <c>error</c>, which core would log on every Backends tab visit.</remarks>
    public static async Task<JObject> LLMAssistantListBackendModels(Session session, int backend_id)
    {
        if (!Program.Backends.AllBackends.TryGetValue(backend_id, out BackendHandler.BackendData data))
        {
            return new JObject { ["error"] = $"No backend with ID {backend_id}." };
        }
        using CancellationTokenSource cts = new(ListTimeout);
        try
        {
            if (data.AbstractBackend is RemoteOpenAILLMProvider openai)
            {
                ExtendedLLMInput asUser = new() { RequestSession = session };
                if (openai.IsAnthropic && string.IsNullOrWhiteSpace(openai.GetUserKey(asUser)) && string.IsNullOrWhiteSpace(openai.Settings.AuthorizationHeader))
                {
                    return ModelChoices([], "Set your own Anthropic key in the User tab to list Anthropic's models.");
                }
                IEnumerable<(string Id, string Name)> listed = (await openai.ListModelsAs(asUser, cts.Token)).Select(m => (m.Id, m.Name));
                return ModelChoices(openai.IsAnthropic ? listed : listed.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase));
            }
            return ModelChoices([]);
        }
        catch (OperationCanceledException)
        {
            return ModelChoices([], "The server did not answer in time.");
        }
        catch (Exception ex)
        {
            // Best effort: any failure leaves the card's own list or text box in place.
            Logs.Debug($"[LLMAssistant] Could not list models for backend {backend_id}: {ex.Message}");
            return ModelChoices([], ex.Message);
        }
    }

    /// <summary>The <c>{values, names}</c> a card dropdown takes: each model once, labeled "Name (id)" when the name differs.</summary>
    internal static JObject ModelChoices(IEnumerable<(string Id, string Name)> models, string reason = null)
    {
        JArray values = [];
        JArray names = [];
        HashSet<string> seen = [];
        foreach ((string id, string name) in models)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                continue;
            }
            values.Add(id);
            names.Add(string.IsNullOrWhiteSpace(name) || name == id ? id : $"{name} ({id})");
        }
        JObject result = new() { ["values"] = values, ["names"] = names };
        if (reason is not null)
        {
            result["reason"] = reason;
        }
        return result;
    }
}
