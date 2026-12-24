using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.LLMAssistant.Services.Sessions;

/// <summary>Coordinates short synchronous session creation, start and deletion decisions.</summary>
internal static class SessionLifecycle
{
    // Lock order: Lifecycle → background queue (when needed) → thread store. Never hold this gate while awaiting a stop.
    internal static readonly object Gate = new();
    private static readonly Dictionary<User, List<Deletion>> Deletions = new(ReferenceEqualityComparer.Instance);

    /// <summary>A deletion reservation held across asynchronous stops; the monitor is not held by this object.</summary>
    internal sealed class Deletion : IDisposable
    {
        internal readonly User User;
        internal readonly HashSet<string> Ids;
        internal readonly List<string> Descendants;

        internal Deletion(User user, string root, List<string> descendants)
        {
            User = user;
            Descendants = descendants;
            Ids = [root, .. descendants];
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (Deletions.TryGetValue(User, out List<Deletion> active))
                {
                    active.Remove(this);
                    if (active.Count == 0) Deletions.Remove(User);
                }
            }
        }
    }

    /// <summary>Caller holds <see cref="Gate"/>. Deleting threads cannot spawn or accept background work.</summary>
    internal static bool IsDeleting(User user, string threadId)
        => user is not null && Deletions.TryGetValue(user, out List<Deletion> deletions) && deletions.Any(deletion => deletion.Ids.Contains(threadId));

    /// <summary>Reserve a whole subtree before stopping it. Disjoint deletions can proceed in parallel.</summary>
    internal static (Deletion Reservation, string Error) BeginDeletion(User user, string threadId)
    {
        if (user is null || string.IsNullOrWhiteSpace(threadId)) return (null, "Chat not found.");
        lock (Gate)
        {
            return ThreadStorageService.WithIndexLock<(Deletion Reservation, string Error)>(user, (index, error) =>
            {
                if (error is not null) return (null, error);
                bool indexed = index.OfType<JObject>().Any(row => row.Value<string>("id") == threadId);
                if (!indexed && ThreadStorageService.GetThread(user, threadId) is null) return (null, "Chat not found.");
                List<string> descendants = SessionManager.DescendantIds(index, threadId);
                Deletion reservation = new(user, threadId, descendants);
                if (!Deletions.TryGetValue(user, out List<Deletion> active)) Deletions[user] = active = [];
                if (active.Any(existing => existing.Ids.Overlaps(reservation.Ids))) return (null, "This chat or one of its sessions is already being deleted.");
                active.Add(reservation);
                return (reservation, null);
            });
        }
    }
}
