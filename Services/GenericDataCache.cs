using FreneticUtilities.FreneticExtensions;
using SwarmUI.Accounts;
using System.Runtime.CompilerServices;

namespace Hartsy.Extensions.LLMAssistant.Services;

/// <summary>Write-through cache over <see cref="User.GetGenericData"/> so hot paths skip the LiteDB read (and its global DBLock).
/// <para>Only for small keys this extension alone writes, never thread blobs (unbounded) or API keys (written by core).</para>
/// <para>Entries belong to the current User object, so a recreated account cannot inherit the old account's cache.</para></summary>
public static class GenericDataCache
{
    /// <summary>Weak user keys allow old account caches to be collected after sessions and in-flight requests release them.</summary>
    private static readonly ConditionalWeakTable<User, ConcurrentDictionary<string, string>> Cache = new();

    /// <summary>Serializes miss-population against writes so a slow read can't overwrite a newer save.</summary>
    private static readonly object Lock = new();

    /// <summary>Cache key within one user's generic-data entries.</summary>
    private static string Key(string dataName, string name) => $"{dataName}///{name.ToLowerFast()}";

    /// <summary>Returns the generic-data value, or null if not found. Reads the DB at most once per key.</summary>
    public static string Get(User user, string dataName, string name)
    {
        if (!user.MayCreateSessions) return null;
        ConcurrentDictionary<string, string> entries = Cache.GetValue(user, _ => new());
        string key = Key(dataName, name);
        if (entries.TryGetValue(key, out string cached))
        {
            return cached;
        }
        lock (Lock)
        {
            if (entries.TryGetValue(key, out cached))
            {
                return cached;
            }
            // Core deletes/recreates accounts under this lock. Never populate an old user's
            // cache from the new account's DB record after the old user has been disabled.
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return null;
                string data = user.GetGenericData(dataName, name);
                entries[key] = data;
                return data;
            }
        }
    }

    /// <summary>Saves the generic-data value to the DB and the cache.</summary>
    public static void Save(User user, string dataName, string name, string data)
    {
        lock (Lock)
        {
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return;
                user.SaveGenericData(dataName, name, data);
                Cache.GetValue(user, _ => new())[Key(dataName, name)] = data;
            }
        }
    }

    /// <summary>Deletes the generic-data value from the DB and caches it as not found. Returns whether the DB had it.</summary>
    public static bool Delete(User user, string dataName, string name)
    {
        lock (Lock)
        {
            // Core's delete lacks SaveGenericData's deleted-user guard. Hold its DB lock across
            // the check and delete so an old request cannot erase a recreated account's data.
            lock (user.SessionHandlerSource.DBLock)
            {
                if (!user.MayCreateSessions) return false;
                bool deleted = user.DeleteGenericData(dataName, name);
                Cache.GetValue(user, _ => new())[Key(dataName, name)] = null;
                return deleted;
            }
        }
    }
}
