using System.Net.WebSockets;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using Hartsy.Extensions.LLMAssistant.Backends;
using Hartsy.Extensions.LLMAssistant.LLMs;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.LLMAssistant.WebAPI;

/// <summary>Model listing endpoints for LLM models.
/// Delegates to the registered <see cref="ILLMProvider"/>s (supplied by the removable backend pack)
/// so all available LLM models are included.</summary>
public static class ModelEndpoints
{
    /// <summary>Per-provider listing bound for the interactive dropdown — a single unresponsive backend
    /// shouldn't hold up the whole model list (which it would under its full connection timeout).</summary>
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(8);

    /// <summary>All full listings retain their individual deadlines. Local discovery outlives any one request.
    /// Omitting localLimit preserves the detailed response for existing API consumers.</summary>
    public static async Task<JObject> LLMAssistantGetModels(Session session, int localLimit = 0, int localOffset = 0,
        string search = "", string selected = "", string compare = "", bool localOnly = false, bool refresh = false)
    {
        List<ILLMProvider> providers = LLMProviderRegistry.All.ToList();
        JArray models = [], warnings = [];
        string selectedLocalId = null, compareLocalId = null;
        int next = -1;
        bool scanning = false;
        // Full listings run concurrently, including local providers on the compatibility path.
        bool paged = localLimit > 0;
        Task<(ILLMProvider Provider, List<LLMModelInfo> Models, string Error)[]> listings = Task.WhenAll(providers
            .Where(p => p is HartsyLocalLLMProvider ? !paged : !localOnly).Select(p => ListWithTimeout(p, session)));
        // Share one wait budget across local devices. This token never cancels the catalog scan.
        using CancellationTokenSource deadline = new(ListTimeout);
        List<HartsyLocalLLMProvider> localPages = paged ? [.. providers.OfType<HartsyLocalLLMProvider>()] : [];
        if (localPages.Count > 0)
        {
            try
            {
                var page = await HartsyLocalLLMProvider.PickerPageAsync(localPages.Select(local => local.ActiveCatalog),
                    HartsyLocalLLMProvider.StreamingCatalog, HartsyLocalLLMProvider.ModelFolders(), search, localOffset,
                    Math.Min(localLimit, 250), selected, compare, refresh && session.User.HasPermission(Permissions.ControlModelRefresh));
                next = page.Next;
                scanning = page.Scanning;
                // A saved chat can name any part. Send only the canonical id, never the local paths.
                selectedLocalId = page.Rows.FirstOrDefault(e => e.Parts is not null && e.MatchesId(selected))?.Id;
                compareLocalId = page.Rows.FirstOrDefault(e => e.Parts is not null && e.MatchesId(compare))?.Id;
                if (page.Skipped > 0)
                {
                    warnings.Add(page.Skipped == 1
                        ? "Skipped 1 inaccessible model location. See the server log."
                        : $"Skipped {page.Skipped} inaccessible model locations. See the server log.");
                }
                foreach (HartsyLocalLLMProvider local in localPages)
                {
                    try
                    {
                        var result = await local.ModelPageAsync(page.Rows, search, localOffset, selected, compare, deadline.Token);
                        if (result.DetailsTimedOut)
                        {
                            warnings.Add($"{local.DisplayName} timed out reading model details. Showing names only.");
                        }
                        Append(result.Models);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"{local.DisplayName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Local models: {ex.Message}");
            }
        }
        foreach ((ILLMProvider provider, List<LLMModelInfo> providerModels, string error) in await listings)
        {
            if (error is not null)
            {
                warnings.Add($"{provider.DisplayName}: {error}");
                continue;
            }
            Append(providerModels);
        }
        return new JObject
        {
            ["success"] = true,
            ["models"] = models,
            ["warnings"] = warnings,
            ["selectedLocalId"] = selectedLocalId,
            ["compareLocalId"] = compareLocalId,
            ["nextLocalOffset"] = next,
            ["scanning"] = scanning
        };

        void Append(List<LLMModelInfo> items)
        {
            foreach (LLMModelInfo model in items)
            {
                JObject entry = model.ToJson();
                entry["title"] = entry["name"];
                models.Add(entry);
            }
        }
    }

    /// <summary>Answers a typed-decision request (state plus choice / score / true-false questions) with Cloudflare Clef
    /// through the local HartsyInference backend. The body is the Jev / SystemOne request; the response is its answer body.</summary>
    public static async Task<JObject> LLMAssistantDecide(Session session, JObject input)
    {
        HartsyLocalLLMProvider provider = LLMProviderRegistry.All.OfType<HartsyLocalLLMProvider>().FirstOrDefault();
        if (provider is null)
        {
            return new JObject { ["success"] = false, ["error"] = "The local HartsyInference LLM backend is not available." };
        }
        return await DecisionResponse(() => provider.DecideAsync(input.ToString(), CancellationToken.None));
    }

    /// <summary>Return engine policy refusals in the same response as invalid decision requests.</summary>
    internal static async Task<JObject> DecisionResponse(Func<Task<string>> decide)
    {
        try
        {
            string answer = await decide();
            JObject result = JObject.Parse(answer);
            result["success"] = true;
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or SwarmReadableErrorException or NotSupportedException)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
    }

    /// <summary>Downloads a variant of a downloadable local model (today <c>moss-vl-realtime</c>: <c>gguf-q4k</c>, <c>bf16</c>, <c>nf4</c>,
    /// <c>fp8</c>) into the Swarm LLM model folder, streaming progress. Request: <c>{"model":"moss-vl-realtime","variant":"nf4"}</c>.
    /// Frames out: <c>{"progress":{"file":"…","fraction":0.42}}</c> per file, then the returned <c>{"success":true,"path":"…","model":"…"}</c> (<c>model</c> is the id to chat with) (or
    /// <c>{"success":false,"error":"…"}</c>). The client closing the socket cancels the download; files already finished are kept.
    /// Admin only: a download is gigabytes of disk and bandwidth.</summary>
    public static async Task<JObject> LLMAssistantDownloadModel(WebSocket socket, Session session, JObject input)
    {
        string model = input.Value<string>("model");
        string variant = input.Value<string>("variant");
        if (string.IsNullOrWhiteSpace(variant))
        {
            variant = "gguf-q4k";
        }
        if (!HartsyLocalLLMProvider.IsDownloadableModel(model, variant, out _, out string refusal))
        {
            return new JObject { ["success"] = false, ["error"] = refusal };
        }
        using CancellationTokenSource cancel = new();
        // The client closing its socket stops the download; the receive loop ends when it does.
        _ = ChatEndpoints.WatchForDisconnectAsync(socket, () => cancel.Cancel());
        // Progress callbacks run as the download streams; one reader sends them in order so frames never interleave on the socket.
        System.Threading.Channels.Channel<JObject> frames = System.Threading.Channels.Channel.CreateUnbounded<JObject>();
        Task sender = Task.Run(async () =>
        {
            await foreach (JObject frame in frames.Reader.ReadAllAsync())
            {
                if (socket.State != WebSocketState.Open)
                {
                    continue;
                }
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(frame.ToString(Newtonsoft.Json.Formatting.None));
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        });
        Dictionary<string, double> lastSent = [];
        try
        {
            string path = await HartsyLocalLLMProvider.DownloadModelAsync(model, variant, (asset, fraction) =>
            {
                // At most a frame per percent per file, so a multi-gigabyte shard does not flood the socket.
                lock (lastSent)
                {
                    if (lastSent.TryGetValue(asset.FileName, out double last) && fraction < 1.0 && fraction - last < 0.01)
                    {
                        return;
                    }
                    lastSent[asset.FileName] = fraction;
                }
                frames.Writer.TryWrite(new JObject { ["progress"] = new JObject { ["file"] = asset.FileName, ["fraction"] = fraction } });
            }, cancel.Token);
            // "model" is the id to chat with (what the model list shows); "path" is where it landed.
            return new JObject { ["success"] = true, ["path"] = path, ["model"] = HartsyLocalLLMProvider.ChatModelIdFor(path) };
        }
        catch (OperationCanceledException)
        {
            return new JObject { ["success"] = false, ["error"] = "The download was cancelled. Files that finished are kept." };
        }
        catch (SwarmReadableErrorException ex)
        {
            return new JObject { ["success"] = false, ["error"] = ex.Message };
        }
        finally
        {
            frames.Writer.TryComplete();
            await sender;
        }
    }

    /// <summary>Unloads every registered LLM provider's resident model to free VRAM/RAM (eg to make room for
    /// an image model). Remote/cloud providers are no-ops. Returns how many providers actually freed something
    /// so the UI can tell the user whether anything was loaded.</summary>
    public static async Task<JObject> LLMAssistantUnloadModels(Session session)
    {
        bool[] freed = await Task.WhenAll(LLMProviderRegistry.All.Select(async p =>
        {
            try { return await p.Unload(); }
            catch { return false; }
        }));
        return new JObject
        {
            ["success"] = true,
            ["freed"] = freed.Count(f => f),
            ["providers"] = freed.Length
        };
    }

    /// <summary>Lists one provider's models under <see cref="ListTimeout"/>, turning a timeout/error into a
    /// human-readable message instead of a thrown exception so one bad backend can't fail the whole call.</summary>
    private static async Task<(ILLMProvider, List<LLMModelInfo>, string)> ListWithTimeout(ILLMProvider provider, Session session)
    {
        using CancellationTokenSource cts = new(ListTimeout);
        try
        {
            // A warm local index can start synchronous header reads before ListModelsFor returns a task.
            CancellationToken token = cts.Token;
            Task<List<LLMModelInfo>> listing = provider is HartsyLocalLLMProvider
                ? Task.Run(() => provider.ListModelsFor(session, token), token)
                : provider.ListModelsFor(session, token);
            List<LLMModelInfo> models = await listing.WaitAsync(token);
            LLMModelLookup.RecordListing(provider, session, models);
            return (provider, models ?? [], null);
        }
        catch (OperationCanceledException)
        {
            return (provider, null, $"did not respond within {ListTimeout.TotalSeconds:0}s (backend unreachable?)");
        }
        catch (Exception ex)
        {
            return (provider, null, ex.Message);
        }
    }
}
