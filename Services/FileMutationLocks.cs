using System.IO;
using System.Threading;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Bounded process-wide locks for workspace file mutations, shared across chats and users.</summary>
internal static class FileMutationLocks
{
    private static readonly SemaphoreSlim[] Stripes = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Resolve aliases to the same physical path before choosing a lock.</summary>
    internal static SemaphoreSlim ForPath(string path)
    {
        string canonical = PathSandbox.RealPath(Path.GetFullPath(path));
        // Case-insensitive filesystems are also common on macOS. A conservative collision
        // on a case-sensitive filesystem only serializes unrelated writes.
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(canonical);
        return Stripes[(int)((uint)hash % (uint)Stripes.Length)];
    }

    /// <summary>Wait for a file lock without allowing a canceled tool to write later.</summary>
    internal static IDisposable Acquire(string path, CancellationToken ct)
    {
        SemaphoreSlim stripe = ForPath(path);
        stripe.Wait(ct);
        if (ct.IsCancellationRequested)
        {
            stripe.Release();
            ct.ThrowIfCancellationRequested();
        }
        return new HeldLock(stripe);
    }

    internal static async Task<IDisposable> AcquireAsync(string path, CancellationToken ct)
    {
        SemaphoreSlim stripe = ForPath(path);
        await stripe.WaitAsync(ct);
        if (ct.IsCancellationRequested)
        {
            stripe.Release();
            ct.ThrowIfCancellationRequested();
        }
        return new HeldLock(stripe);
    }

    private sealed class HeldLock(SemaphoreSlim stripe) : IDisposable
    {
        public void Dispose() => stripe.Release();
    }

    /// <summary>Reverting a journal may touch many paths. Acquire in order, before taking the journal lock.</summary>
    internal static IDisposable AcquireAll(CancellationToken ct = default) => new AllLocks(ct);

    private sealed class AllLocks : IDisposable
    {
        private int held;
        internal AllLocks(CancellationToken ct)
        {
            try
            {
                for (; held < Stripes.Length; held++) Stripes[held].Wait(ct);
                ct.ThrowIfCancellationRequested();
            }
            catch
            {
                Dispose();
                throw;
            }
        }
        public void Dispose()
        {
            while (held > 0) Stripes[--held].Release();
        }
    }
}
