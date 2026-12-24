using System.Collections.Concurrent;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.LLMs;

/// <summary>The single seam between the extension and whatever actually runs an LLM.
/// <para>Everything in the stable extension core (chat, threads, tools, companion, T2I) talks only
/// to this interface and the extension's own DTOs; it never names a concrete backend or SwarmUI's
/// <c>AbstractLLMBackend</c>. The concrete implementations live in the removable <c>Backends/</c>
/// pack and register themselves via <see cref="LLMProviderRegistry"/>.</para>
/// <para>When SwarmUI ships a rich native LLM API, delete the pack and add one thin
/// <c>ILLMProvider</c> that adapts the native backend; nothing else changes.</para></summary>
public interface ILLMProvider
{
    /// <summary>Stable provider id (eg <c>"hartsy-local"</c>, <c>"openai"</c>).</summary>
    string Id { get; }

    /// <summary>Human-facing provider name.</summary>
    string DisplayName { get; }

    /// <summary>Lists every model this provider can currently serve. Implementations that make a
    /// network call must honor <paramref name="ct"/> so callers can bound an unresponsive endpoint
    /// (eg the model dropdown) instead of waiting out the full connection timeout.</summary>
    Task<List<LLMModelInfo>> ListModels(CancellationToken ct = default);

    /// <summary>Whether <see cref="ListModelsFor"/> can answer differently per user (each user brings their own API key), so a
    /// cached list must be kept per user.</summary>
    bool ModelsVaryByUser => false;

    /// <summary>The model this provider answers with when a request names none (for example the default model set on its backend), or null when it does not say. Lets a caller that needs to know which
    /// model will answer (to choose model-specific prompting) do so without guessing.</summary>
    string DefaultModelId => null;

    /// <summary>Whether a chat's title is asked of this provider's model after the first reply (true, the default), or taken from the user's first message with no
    /// model call. A local engine that keeps one conversation's state per model answers false by default: a title request in between makes the chat's next turn
    /// prefill everything again.</summary>
    bool TitlesFromModel => true;

    /// <summary>Lists the models <paramref name="session"/>'s user can reach. The default ignores the session.</summary>
    Task<List<LLMModelInfo>> ListModelsFor(Session session, CancellationToken ct = default) => ListModels(ct);

    /// <summary>Generates a full (non-streamed) response. Implementations must honor <paramref name="ct"/>
    /// the same way <see cref="GenerateLive"/> does.</summary>
    Task<string> Generate(ExtendedLLMInput input, CancellationToken ct = default);

    /// <summary>Generates a full response with the reasoning apart from the answer and why it stopped (<c>stop</c> or <c>length</c>); a
    /// failure throws. The default, for a provider that returns only text, is its whole text as the answer with a natural stop.</summary>
    async Task<LLMGenerateResult> GenerateDetailed(ExtendedLLMInput input, CancellationToken ct = default)
        => LLMGenerateResult.FromText(await Generate(input, ct));

    /// <summary>Generates with live chunks. Implementations must <c>await onChunk(...)</c> (consumer
    /// backpressure) and honor <paramref name="ct"/> (the chat UI's Stop button).</summary>
    Task GenerateLive(ExtendedLLMInput input, string batchId, Func<JObject, Task> onChunk, CancellationToken ct);

    /// <summary>Exact token count for the given text, or null if this provider can't tokenize cheaply
    /// (the caller then falls back to a chars/4 heuristic). Implementations must never block on a
    /// model load; return null instead.</summary>
    int? CountTokens(string text);

    /// <summary>Unloads any resident model(s) to free VRAM/RAM (eg to make room for an image model).
    /// Returns true if something was actually freed. A no-op for providers that hold nothing locally
    /// (remote/cloud). The next request lazily reloads.</summary>
    Task<bool> Unload();


    /// <summary>The model turn as engine chunks (text, native tool calls, stop reason). The default adapts
    /// <see cref="GenerateLive"/>'s frames; a provider with a native chunk stream overrides it.</summary>
    IAsyncEnumerable<HartsyInference.Engine.Requests.TextChunk> StreamAsync(ExtendedLLMInput input, CancellationToken ct)
        => LLMChunkStream.FromFrames((frame, token) => GenerateLive(input, "0", frame, token), ct);
}

/// <summary>Optional fast path for a shared local library. Counts and ownership checks need no model metadata.</summary>
internal interface IIndexedModelProvider
{
    (int Count, bool Found) Summary(string id);
    /// <summary>True while the published snapshot may still gain names.</summary>
    bool IsDiscovering { get; }
    /// <summary>Identifies a selected device even before its model is indexed.</summary>
    int BackendId { get; }
    /// <summary>Search the published snapshot only. Routing must never wait for the directory walk.</summary>
    LLMModelInfo Find(string id, bool details);
}

/// <summary>In-memory registry of the LLM providers supplied by the removable backend pack.
/// <para>Empty until the pack calls <see cref="Register"/> from extension init. With an empty
/// registry the dispatcher simply reports "no LLM backend running", exactly as before.</para></summary>
public static class LLMProviderRegistry
{
    /// <summary>Registered providers, keyed by <see cref="ILLMProvider.Id"/>.</summary>
    private static readonly ConcurrentDictionary<string, ILLMProvider> Providers = new();

    /// <summary>Registers (or replaces) a provider by its <see cref="ILLMProvider.Id"/>.</summary>
    public static void Register(ILLMProvider provider)
    {
        if (provider is not null && !string.IsNullOrEmpty(provider.Id))
        {
            Providers[provider.Id] = provider;
        }
    }

    /// <summary>Removes a provider by id (used when a pack is torn down).</summary>
    public static void Unregister(string id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            Providers.TryRemove(id, out _);
        }
    }

    /// <summary>All registered providers.</summary>
    public static IReadOnlyCollection<ILLMProvider> All => Providers.Values.ToList();

    /// <summary>Gets a provider by id, or null.</summary>
    public static ILLMProvider Get(string id) => id is not null && Providers.TryGetValue(id, out ILLMProvider p) ? p : null;
}
