using System.IO;
using Entry = Hartsy.Extensions.LLMAssistant.Backends.LocalModelDiscovery.Entry;

namespace Hartsy.Extensions.LLMAssistant.Backends;

/// <summary>One background scan shared by local devices and users. A caller can stop waiting without
/// cancelling discovery. Refresh builds a replacement while the previous catalog remains usable.</summary>
internal sealed class LocalModelCatalog
{
    /// <summary>Append-only during discovery. No filesystem I/O while holding the index lock.</summary>
    internal sealed class Index
    {
        /// <summary>Entries in discovery order, stable across pages of an active scan.</summary>
        private readonly List<Entry> Entries = [];
        /// <summary>Filename ids retain first-root precedence for repeated names.</summary>
        private readonly Dictionary<string, Entry> ById = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Number of inaccessible locations in this scan.</summary>
        public volatile int Skipped;

        internal void Add(Entry entry)
        {
            lock (Entries)
            {
                // A prior root may have only part one. Redirecting this set's other ids to it would load the wrong file.
                if (entry.PartIds?.Any(ById.ContainsKey) == true)
                {
                    foreach (string file in entry.Parts)
                    {
                        Entry separate = new(Path.GetFileName(file), file, Parts: entry.Parts, SeparateId: true);
                        Entries.Add(separate);
                        ById.TryAdd(separate.Id, separate);
                    }
                    return;
                }
                Entries.Add(entry);
                ById.TryAdd(entry.Id, entry);
                if (entry.PartIds is not null)
                {
                    foreach (string id in entry.PartIds)
                    {
                        ById.TryAdd(id, entry);
                    }
                }
            }
        }

        internal int Count
        {
            get
            {
                lock (Entries)
                {
                    return Entries.Count;
                }
            }
        }

        /// <summary>An unnamed request takes the first model already discovered.</summary>
        internal Entry Lookup(string id) => id is null ? Page("", 0, 1).Rows.FirstOrDefault() : Find(id);

        internal Entry Find(string id)
        {
            lock (Entries)
            {
                if (string.IsNullOrEmpty(id))
                {
                    return null;
                }
                if (Path.IsPathRooted(id))
                {
                    // Accept an absolute path only if the scanner actually found it.
                    string path = Path.TrimEndingDirectorySeparator(id.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
                    return Entries.FirstOrDefault(e => e.MatchesPath(path));
                }
                return ById.GetValueOrDefault(id.Replace('\\', '/').TrimEnd('/'));
            }
        }

        /// <summary>Only copy matching rows for this page. The cursor is the next raw index, even for sparse searches.</summary>
        internal (List<Entry> Rows, int Next) Page(string search, int offset, int limit)
        {
            List<Entry> rows = [];
            lock (Entries)
            {
                int i = Math.Max(0, offset);
                while (i < Entries.Count)
                {
                    Entry e = Entries[i++];
                    if (!string.IsNullOrEmpty(search) && !e.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
                        && e.PartIds?.Any(id => id.Contains(search, StringComparison.OrdinalIgnoreCase)) != true)
                    {
                        continue;
                    }
                    if (rows.Count == limit)
                    {
                        return (rows, i - 1);
                    }
                    rows.Add(e);
                }
                return (rows, -1);
            }
        }
    }

    /// <summary>Protects the scan lifetime, never the traversal itself.</summary>
    private readonly object Gate = new();
    /// <summary>Current roots in SwarmUI's configured order.</summary>
    private string[] Roots;
    /// <summary>Visible index, initially the first scan in progress.</summary>
    private Index Current = new();
    /// <summary>Shared worker for the current roots.</summary>
    private Task Worker = Task.CompletedTask;
    /// <summary>Cancelled when paths change or the extension stops.</summary>
    private CancellationTokenSource Lifetime = new();
    /// <summary>Time after which the next lookup schedules a background refresh.</summary>
    private long RefreshAt;
    /// <summary>Traversal supplied separately so tests can pause the scanner without a slow disk.</summary>
    private readonly Func<IEnumerable<string>, CancellationToken, Action<string>, IEnumerable<Entry>> Scan;
    /// <summary>Reports skipped paths to the server log only.</summary>
    private readonly Action<string> Warn;

    internal LocalModelCatalog(Action<string> warn,
        Func<IEnumerable<string>, CancellationToken, Action<string>, IEnumerable<Entry>> scan = null)
    {
        Warn = warn;
        Scan = scan ?? LocalModelDiscovery.Scan;
    }

    /// <summary>Notify the host browser outside the catalog lock once a usable index is ready.</summary>
    internal event Action<string[], Index> Published;

    internal void Invalidate()
    {
        lock (Gate)
        {
            RefreshAt = 0;
        }
    }

    internal void Stop()
    {
        lock (Gate)
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
            Lifetime = new();
            Roots = null;
            Worker = Task.CompletedTask;
            Current = new();
        }
    }

    /// <summary>Initial discovery publishes entries immediately. Repeated calls during a scan share its task.</summary>
    internal (Index Models, Task Completion) Open(string[] roots, bool refresh = false)
    {
        lock (Gate)
        {
            if (Roots is null || !Roots.SequenceEqual(roots))
            {
                Stop();
                Roots = roots;
                RefreshAt = 0;
            }
            if (Worker.IsCompleted && (refresh || RefreshAt == 0 || Environment.TickCount64 >= RefreshAt))
            {
                Index next = new();
                if (Current.Count == 0)
                {
                    Current = next;
                }
                // An invalidation during the walk (for example a completed download) must survive publication.
                RefreshAt = Environment.TickCount64 + 300_000;
                CancellationToken token = Lifetime.Token;
                Worker = Task.Run(() => Populate(next, roots, token), token);
            }
            return (Current, Worker);
        }
    }

    /// <summary>Generation can use a file as soon as the live scan reaches it, even if the next
    /// directory stalls. After a refresh, check the replacement index before declaring a miss.</summary>
    internal async Task<Entry> FindEntryAsync(string[] roots, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task completion = Open(roots).Completion;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool done = completion.IsCompleted;
            Index models;
            lock (Gate)
            {
                if (Roots is null || !Roots.SequenceEqual(roots))
                {
                    return null;
                }
                models = Current;
            }
            Entry entry = models.Lookup(id);
            if (entry is not null || done)
            {
                return entry;
            }
            await Task.WhenAny(completion, Task.Delay(100, ct));
        }
    }

    private void Populate(Index next, string[] roots, CancellationToken token)
    {
        void Skipped(string error)
        {
            if (++next.Skipped <= 5)
            {
                Warn($"[LLMAssistant] Skipped during model discovery: {error}");
            }
        }
        try
        {
            foreach (Entry entry in Scan(roots, token, Skipped))
            {
                token.ThrowIfCancellationRequested();
                next.Add(entry);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Skipped(ex.Message);
        }
        bool publish = false;
        lock (Gate)
        {
            if (!token.IsCancellationRequested)
            {
                if (next.Skipped == 0 || next.Count > 0)
                {
                    Current = next;
                    publish = true;
                }
                else
                {
                    Current.Skipped = next.Skipped;
                }
                if (RefreshAt != 0)
                {
                    RefreshAt = Environment.TickCount64 + 300_000;
                }
            }
        }
        if (publish && !token.IsCancellationRequested)
        {
            try
            {
                Published?.Invoke(roots, next);
            }
            catch (Exception ex)
            {
                Warn($"[LLMAssistant] Could not update the Swarm model browser: {ex.Message}");
            }
        }
    }
}
