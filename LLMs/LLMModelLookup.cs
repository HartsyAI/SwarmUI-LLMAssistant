using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.LLMAssistant.Services;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.LLMs;

/// <summary>TTL cache around walking the registered <see cref="ILLMProvider"/>s to resolve a model id.
/// <para>Why this exists: <see cref="LLMModelMatcher"/>'s richer kinds (Family/Provider/Tag) need the full
/// <see cref="LLMModelInfo"/>, and the dispatcher needs to know which provider owns a model — but the only
/// source is each provider's <c>ListModels()</c>, which hits the network for remote providers. Calling that
/// on every chat request is unacceptable on a hot path, so the per-provider roster is cached.</para>
/// <para>The picker lists uncached and publishes its results for the next send.</para></summary>
public static class LLMModelLookup
{
    /// <summary>How long a provider's cached model roster stays valid before it's re-listed.</summary>
    private static readonly TimeSpan TTL = TimeSpan.FromMinutes(5);
    /// <summary>Bound on a single provider's listing, so a cache-miss on the hot path (eg picking the
    /// owning provider for a send) can't stall on an unresponsive remote endpoint.</summary>
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(8);
    /// <summary>One cached provider roster: the models it advertised and when that expires.</summary>
    private record ProviderEntry(DateTime Expires, List<LLMModelInfo> Models);

    // A restarted provider may reuse an ID with different credentials or a different server.
    private static readonly ConditionalWeakTable<ILLMProvider, ConcurrentDictionary<string, ProviderEntry>> ProviderCache = new();

    private static string RosterKey(ILLMProvider provider, Session session) =>
        provider.ModelsVaryByUser && session?.User is not null ? $"user:{session.User.UserID}" : "";

    /// <summary>Publish a successful full listing, including a genuinely empty roster. Local
    /// indexes already supply live ownership and can be much larger than the picker page.</summary>
    internal static void RecordListing(ILLMProvider provider, Session session, List<LLMModelInfo> models)
    {
        if (provider is not IIndexedModelProvider && models is not null)
        {
            ProviderCache.GetOrCreateValue(provider)[RosterKey(provider, session)] = new(DateTime.UtcNow + TTL, models);
        }
    }

    /// <summary>Returns the provider's models as <paramref name="session"/>'s user sees them (with their own key, on a provider
    /// whose models vary by user), cached. Never throws — a provider that fails to list (eg an unreachable remote endpoint)
    /// yields an empty list, so it can't block the hot path.</summary>
    private static async Task<List<LLMModelInfo>> GetModelsCached(ILLMProvider provider, Session session)
    {
        ConcurrentDictionary<string, ProviderEntry> cache = ProviderCache.GetOrCreateValue(provider);
        string key = RosterKey(provider, session);
        if (cache.TryGetValue(key, out ProviderEntry entry) && entry.Expires > DateTime.UtcNow)
        {
            return entry.Models;
        }
        List<LLMModelInfo> models;
        using CancellationTokenSource cts = new(ListTimeout);
        try
        {
            models = await (key.Length > 0 ? provider.ListModelsFor(session, cts.Token) : provider.ListModels(cts.Token)) ?? [];
        }
        catch
        {
            models = [];
        }
        // A picker refresh can finish during this lookup. Keep the fresh roster even if
        // the older request comes back empty or times out.
        ProviderEntry result = new(DateTime.UtcNow + TTL, models);
        bool stored = entry is null ? cache.TryAdd(key, result) : cache.TryUpdate(key, result, entry);
        return stored ? models : cache[key].Models;
    }

    /// <summary>Readiness needs only the total and whether a preference exists. Never materialize the local library here.</summary>
    public static async Task<(int Providers, int Count, bool PreferredFound)> SummaryAsync(Session session, bool refresh, string preferred)
    {
        int count = 0;
        bool found = string.IsNullOrWhiteSpace(preferred);
        IReadOnlyCollection<ILLMProvider> providers = LLMProviderRegistry.All;
        foreach (ILLMProvider provider in providers)
        {
            if (provider is IIndexedModelProvider indexed)
            {
                (int total, bool match) = indexed.Summary(preferred);
                count += total;
                found |= match;
                continue;
            }
            using CancellationTokenSource cts = new(ListTimeout);
            try
            {
                List<LLMModelInfo> models = refresh ? await provider.ListModelsFor(session, cts.Token) : await GetModelsCached(provider, session);
                if (refresh) RecordListing(provider, session, models);
                count += models.Count;
                found |= models.Any(m => string.Equals(m.Id, preferred, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                // A remote provider that does not answer offers nothing this time.
            }
        }
        return (providers.Count, count, found);
    }

    /// <summary>The first model any registered provider advertises, or null when none does. For callers
    /// that cannot name a model because there is no one to pick one — a voice satellite sends an
    /// utterance and nothing else. Uses the same cached rosters as the lookups above, so it costs
    /// nothing on the hot path. Pass the caller's <paramref name="session"/> so a provider whose models
    /// depend on each user's own key (Claude) lists that user's models.</summary>
    public static async Task<LLMModelInfo> GetFirstAvailableAsync(Session session = null)
    {
        foreach (ILLMProvider provider in LLMProviderRegistry.All)
        {
            if (provider is IIndexedModelProvider indexed)
            {
                if (indexed.Find(null, true) is { } first)
                {
                    return first;
                }
                continue;
            }
            List<LLMModelInfo> models = await GetModelsCached(provider, session);
            if (models.Count > 0)
            {
                return models[0];
            }
        }
        return null;
    }

    /// <summary>The id of the model that will answer a request that names <paramref name="model"/> (as given, or empty for none): the same one when it is named; otherwise the default one for
    /// <paramref name="session"/>'s user (see <see cref="DefaultModelIdAsync"/>, with the <c>preferredModel</c> of their settings and the model they last picked in the chat). Empty when there is none. Read-only: uses
    /// the cached rosters and changes nothing.</summary>
    public static async Task<string> ResolveEffectiveModelIdAsync(string model, Session session = null)
    {
        if (!string.IsNullOrWhiteSpace(model))
        {
            return model.Trim();
        }
        string preferred = null, picked = null;
        if (session?.User is not null)
        {
            preferred = SettingsService.GetMergedSettings(session.User)["preferredModel"]?.ToString();
            // The chat's model picker keeps its choice in the user's own session state.
            picked = SessionStateService.Get(session.User)["currentModel"]?.ToString();
        }
        return await DefaultModelIdAsync(preferred, session, picked);
    }

    /// <summary>The default model: <paramref name="preferred"/>, else <paramref name="picked"/>, when a provider offers it to <paramref name="session"/>'s user; else the model the dispatcher's provider answers with
    /// by default (the first registered provider, as <see cref="LLMDispatcher.GetProvider"/> chooses); else the first model any provider lists. Empty when there is none.</summary>
    internal static async Task<string> DefaultModelIdAsync(string preferred, Session session = null, string picked = null)
    {
        foreach (string choice in new[] { preferred, picked })
        {
            if (!string.IsNullOrWhiteSpace(choice) && await GetAvailableModelAsync(choice.Trim(), session) is LLMModelInfo offered)
            {
                return offered.Id;
            }
        }
        ILLMProvider first = LLMProviderRegistry.All.FirstOrDefault();
        string defaultId = first?.DefaultModelId;
        if (!string.IsNullOrWhiteSpace(defaultId))
        {
            return defaultId.Trim();
        }
        return (await GetFirstAvailableAsync(session))?.Id ?? "";
    }

    /// <summary>Returns the <see cref="LLMModelInfo"/> for the given model id, or null if no registered
    /// provider advertises it to <paramref name="session"/>'s user (null: the server's own view). Tolerates a null/empty id (returns null).</summary>
    public static Task<LLMModelInfo> GetByIdAsync(string modelId, Session session = null)
        => FindModelAsync(modelId, session, details: true, CancellationToken.None);

    /// <summary>Before skipping a scheduled run, child session or saved preference, allow an active scan
    /// to reach that name. Check every advertised provider first and never probe local file metadata here.</summary>
    internal static Task<LLMModelInfo> GetAvailableModelAsync(string modelId, Session session, CancellationToken ct = default)
        => FindModelAsync(modelId, session, details: false, ct);

    private static async Task<LLMModelInfo> FindModelAsync(string modelId, Session session, bool details, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return null;
        }
        IReadOnlyCollection<ILLMProvider> providers = LLMProviderRegistry.All;
        foreach (ILLMProvider provider in providers)
        {
            ct.ThrowIfCancellationRequested();
            LLMModelInfo match = provider is IIndexedModelProvider indexed
                ? indexed.Find(modelId, details)
                : (await GetModelsCached(provider, session).WaitAsync(ct)).FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }
        if (details)
        {
            return null;
        }
        // The local index grows incrementally. Return as soon as the requested name is visible,
        // even if an unrelated folder stalls. Stopping a waiter never cancels the shared scan.
        IIndexedModelProvider[] local = [.. providers.OfType<IIndexedModelProvider>()];
        long deadline = Environment.TickCount64 + (long)ListTimeout.TotalMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool scanning = false;
            foreach (IIndexedModelProvider provider in local)
            {
                // Check the worker first so a final publication cannot race the last lookup.
                scanning |= provider.IsDiscovering;
                if (provider.Find(modelId, false) is { } found)
                {
                    return found;
                }
            }
            if (!scanning || Environment.TickCount64 >= deadline)
            {
                return null;
            }
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Returns an advertised owner, a pending local backend during discovery, or null. Cached, so this is safe
    /// to call on every generation request without re-hitting remote endpoints.</summary>
    public static async Task<ILLMProvider> GetOwningProviderAsync(string modelId) => await GetOwningProviderAsync(modelId, -1);

    /// <summary>Returns the provider that advertises the given model id on the given backend instance.
    /// When <paramref name="backendId"/> is &gt;= 0, only a provider advertising the model with that exact
    /// backend id matches. A missing pin returns null, since another provider can have different
    /// devices and memory permissions. -1 = any backend. Models are listed as
    /// <paramref name="session"/>'s user sees them (null: the server's own view).</summary>
    public static async Task<ILLMProvider> GetOwningProviderAsync(string modelId, int backendId, Session session = null)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return null;
        }
        ILLMProvider pendingLocal = null;
        foreach (ILLMProvider provider in LLMProviderRegistry.All)
        {
            LLMModelInfo match;
            if (provider is IIndexedModelProvider indexed)
            {
                if (backendId >= 0 && indexed.BackendId != backendId)
                {
                    continue;
                }
                // A partial index cannot rule out local ownership. Keep the cancellable wait in
                // generation, and never send a pending local request to an arbitrary remote backend.
                bool scanning = indexed.IsDiscovering;
                match = indexed.Find(modelId, false);
                if (match is null && scanning)
                {
                    if (backendId >= 0)
                    {
                        return provider;
                    }
                    pendingLocal ??= provider;
                }
            }
            else
            {
                List<LLMModelInfo> models = await GetModelsCached(provider, session);
                match = models.FirstOrDefault(m => (backendId < 0 || m.BackendId == backendId)
                    && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            }
            if (match is null)
            {
                continue;
            }
            if (backendId < 0 || match.BackendId == backendId)
            {
                return provider;
            }
        }
        return pendingLocal;
    }
}
