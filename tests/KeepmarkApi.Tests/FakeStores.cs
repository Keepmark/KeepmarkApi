using KeepmarkApi.Stores;

namespace KeepmarkApi.Tests;

/// <summary>In-memory fakes with Mongo-equivalent semantics:
/// no upsert (missing → null), Touch only bumps lastAccessed.</summary>
public sealed class FakeBookmarkStore : IBookmarkStore
{
    public readonly Dictionary<string, StoredBookmark> Docs = new();
    public bool ThrowOnCount { get; set; }
    public int CountCalls { get; private set; }
    public readonly List<string> Touched = [];

    private static string Key(byte[] id) => Convert.ToHexString(id);

    /// <summary>Seeds a pre-1.2 document: revision 0, no hash/size/createdAt.</summary>
    public void SeedLegacy(StoredBookmark doc) => Docs[Key(doc.Id)] = doc;

    public Task InsertAsync(StoredBookmark doc, CancellationToken ct)
    {
        Docs[Key(doc.Id)] = doc;
        return Task.CompletedTask;
    }

    public Task<StoredBookmark?> FindByIdAsync(byte[] id, CancellationToken ct)
        => Task.FromResult(Docs.TryGetValue(Key(id), out var d) ? d : null);

    public Task<StoredBookmark?> TouchAsync(byte[] id, DateTime now, CancellationToken ct)
    {
        if (!Docs.TryGetValue(Key(id), out var d))
        {
            return Task.FromResult<StoredBookmark?>(null);
        }

        Touched.Add(Key(id));
        var updated = d with { LastAccessed = now };
        Docs[Key(id)] = updated;
        return Task.FromResult<StoredBookmark?>(updated);
    }

    private static StoredBookmark WithWrite(StoredBookmark d, string bookmarks, string? version, DateTime now)
        => KeepmarkApi.Stores.BookmarkWrites.ApplyWrite(d, bookmarks, version, now);

    public Task<StoredBookmark?> UpdateDataAsync(byte[] id, string bookmarks, DateTime now, CancellationToken ct)
    {
        if (!Docs.TryGetValue(Key(id), out var d))
        {
            return Task.FromResult<StoredBookmark?>(null);
        }

        var updated = WithWrite(d, bookmarks, d.Version, now);
        Docs[Key(id)] = updated;
        return Task.FromResult<StoredBookmark?>(updated);
    }

    public Task<StoredBookmark?> UpdateDataV2Async(byte[] id, string bookmarks, string? version, DateTime now, CancellationToken ct)
    {
        if (!Docs.TryGetValue(Key(id), out var d))
        {
            return Task.FromResult<StoredBookmark?>(null);
        }

        var updated = WithWrite(d, bookmarks, version, now);
        Docs[Key(id)] = updated;
        return Task.FromResult<StoredBookmark?>(updated);
    }

    public Task<(StoredBookmark? Updated, StoredBookmark? Current)> CompareAndSwapAsync(
        byte[] id, string bookmarks, string? version, DateTime baseTime, DateTime now, CancellationToken ct)
    {
        if (!Docs.TryGetValue(Key(id), out var d))
        {
            return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((null, null));
        }

        if (Time.SyncTime.TruncateToMs(d.LastUpdated) != Time.SyncTime.TruncateToMs(baseTime))
        {
            return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((null, d));
        }

        var updated = WithWrite(d, bookmarks, version, now);
        Docs[Key(id)] = updated;
        return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((updated, updated));
    }

    public Task<(StoredBookmark? Updated, StoredBookmark? Current)> CompareAndSwapByRevisionAsync(
        byte[] id, string bookmarks, string? version, long baseRevision, DateTime now, CancellationToken ct)
    {
        if (!Docs.TryGetValue(Key(id), out var d))
        {
            return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((null, null));
        }

        if (!KeepmarkApi.Stores.BookmarkMeta.MatchesBaseRevision(d, baseRevision))
        {
            return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((null, d));
        }

        var updated = WithWrite(d, bookmarks, version, now);
        Docs[Key(id)] = updated;
        return Task.FromResult<(StoredBookmark?, StoredBookmark?)>((updated, updated));
    }

    public Task<bool> DeleteAsync(byte[] id, CancellationToken ct)
        => Task.FromResult(Docs.Remove(Key(id)));

    public Task<long> CountAsync(CancellationToken ct)
    {
        CountCalls++;
        if (ThrowOnCount)
        {
            throw new InvalidOperationException("db down");
        }

        return Task.FromResult((long)Docs.Count);
    }
}

public sealed class FakeSyncLogStore : ISyncLogStore
{
    public readonly List<(string Ip, DateTime ExpiresAt, DateTime Created)> Logs = [];

    public Task AddAsync(string ip, DateTime expiresAt, DateTime created, CancellationToken ct)
    {
        Logs.Add((ip, expiresAt, created));
        return Task.CompletedTask;
    }

    public Task<long> CountByIpAsync(string ip, CancellationToken ct)
        => Task.FromResult((long)Logs.Count(l => l.Ip == ip));
}

/// <summary>Handoff fake with the Mongo filters' semantics (live = not
/// expired and attempts below the cap; auth null = voucher without code).</summary>
public sealed class FakeHandoffStore : IHandoffStore
{
    public readonly Dictionary<string, StoredHandoff> Docs = new();

    private bool IsLive(StoredHandoff h, int maxAttempts, DateTime now) => h.ExpiresAt > now && h.Attempts < maxAttempts;

    public Task<bool> InsertAsync(StoredHandoff handoff, CancellationToken ct)
        => Task.FromResult(Docs.TryAdd(handoff.Key, handoff));

    public Task<long> CountActiveAsync(byte[] syncId, DateTime now, CancellationToken ct)
        => Task.FromResult((long)Docs.Values.Count(h => h.SyncId.SequenceEqual(syncId) && h.ExpiresAt > now));

    public Task<StoredHandoff?> TakeAsync(string key, string? authHash, int maxAttempts, DateTime now, CancellationToken ct)
    {
        if (Docs.TryGetValue(key, out var h) && IsLive(h, maxAttempts, now) && h.AuthHash == authHash)
        {
            Docs.Remove(key);
            return Task.FromResult<StoredHandoff?>(h);
        }

        return Task.FromResult<StoredHandoff?>(null);
    }

    public Task<int?> RecordFailureAsync(string key, int maxAttempts, DateTime now, CancellationToken ct)
    {
        if (Docs.TryGetValue(key, out var h) && IsLive(h, maxAttempts, now) && h.AuthHash is not null)
        {
            Docs[key] = h with { Attempts = h.Attempts + 1 };
            return Task.FromResult<int?>(h.Attempts + 1);
        }

        return Task.FromResult<int?>(null);
    }

    public Task DeleteExhaustedAsync(string key, int maxAttempts, CancellationToken ct)
    {
        if (Docs.TryGetValue(key, out var h) && h.Attempts >= maxAttempts)
        {
            Docs.Remove(key);
        }

        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string key, byte[] syncId, DateTime now, CancellationToken ct)
        => Task.FromResult(Docs.TryGetValue(key, out var h) && h.SyncId.SequenceEqual(syncId) && h.ExpiresAt > now && Docs.Remove(key));

    public Task<long> DeleteBySyncAsync(byte[] syncId, CancellationToken ct)
    {
        var keys = Docs.Where(kv => kv.Value.SyncId.SequenceEqual(syncId)).Select(kv => kv.Key).ToList();
        keys.ForEach(k => Docs.Remove(k));
        return Task.FromResult((long)keys.Count);
    }
}
