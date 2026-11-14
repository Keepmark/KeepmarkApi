using System.Diagnostics;
using KeepmarkApi.Content;
using KeepmarkApi.Logging;
using KeepmarkApi.Models;
using KeepmarkApi.Stores;
using KeepmarkApi.Uuid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace KeepmarkApi.Data;

/// <summary>Mongo implementation of the Core store contracts.
/// Debug logs every operation with timing and redacted IDs (verbose mode).</summary>
public sealed class MongoBookmarkStore(MongoContext mongo, ILogger<MongoBookmarkStore>? logger = null) : IBookmarkStore
{
    private readonly ILogger<MongoBookmarkStore> _log = logger ?? NullLogger<MongoBookmarkStore>.Instance;

    private static FilterDefinition<BookmarkDocument> ById(byte[] id)
        => Builders<BookmarkDocument>.Filter.Eq(x => x.Id, new BsonBinaryData(id, BsonBinarySubType.UuidStandard));

    private static StoredBookmark ToRecord(BookmarkDocument d)
        => new(d.Id.Bytes, d.Bookmarks, d.LastAccessed, d.LastUpdated, d.Version,
            d.Revision, d.Hash, d.Size, d.CreatedAt, d.MetaStamp);

    private static BookmarkDocument ToDocument(StoredBookmark doc)
        => new()
        {
            Id = new BsonBinaryData(doc.Id, BsonBinarySubType.UuidStandard),
            Bookmarks = doc.Bookmarks,
            LastAccessed = doc.LastAccessed,
            LastUpdated = doc.LastUpdated,
            Version = doc.Version,
            Revision = doc.Revision,
            Hash = doc.Hash,
            Size = doc.Size,
            CreatedAt = doc.CreatedAt,
            MetaStamp = doc.MetaStamp,
        };

    /// <summary>v1.2 write payload: data + revision bump + refreshed hash/size.
    /// BSON mirror of Core BookmarkWrites.ApplyWrite (same rule, driver form).</summary>
    private static UpdateDefinition<BookmarkDocument> WriteUpdate(string bookmarks, string? version, DateTime now)
    {
        var update = Builders<BookmarkDocument>.Update
            .Set(x => x.Bookmarks, bookmarks)
            .Set(x => x.LastAccessed, now)
            .Set(x => x.LastUpdated, now)
            .Inc(x => x.Revision, 1)
            .Set(x => x.Hash, BlobMeta.HashOf(bookmarks))
            .Set(x => x.Size, BlobMeta.SizeOf(bookmarks))
            .Set(x => x.MetaStamp, now);
        if (!string.IsNullOrEmpty(version))
        {
            update = update.Set(x => x.Version, version);
        }

        return update;
    }

    private async Task<T> Timed<T>(string op, string? syncId, Func<Task<T>> run)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await run().ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo bookmarks.{Op} id={Id} {Ms}ms", op, LogSanitizer.SyncId(syncId), sw.ElapsedMilliseconds);
        }
    }

    public Task InsertAsync(StoredBookmark doc, CancellationToken ct)
        => Timed<object?>("insert", SyncId.ToString(doc.Id), async () =>
        {
            await mongo.Bookmarks.InsertOneAsync(ToDocument(doc), cancellationToken: ct).ConfigureAwait(false);
            return null;
        });

    public Task<StoredBookmark?> FindByIdAsync(byte[] id, CancellationToken ct)
        => Timed("findById", SyncId.ToString(id),
            async () =>
            {
                var doc = await mongo.Bookmarks.Find(ById(id)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                return doc is null ? null : ToRecord(doc);
            });

    public Task<StoredBookmark?> TouchAsync(byte[] id, DateTime now, CancellationToken ct)
        => Timed("touch", SyncId.ToString(id),
            async () =>
            {
                var doc = await mongo.Bookmarks.FindOneAndUpdateAsync(
                    ById(id),
                    Builders<BookmarkDocument>.Update.Set(x => x.LastAccessed, now),
                    new FindOneAndUpdateOptions<BookmarkDocument> { ReturnDocument = ReturnDocument.After },
                    ct).ConfigureAwait(false);
                return doc is null ? null : ToRecord(doc);
            });

    public Task<StoredBookmark?> UpdateDataAsync(byte[] id, string bookmarks, DateTime now, CancellationToken ct)
        => UpdateAsync(id, bookmarks, null, now, "updateV1", ct);

    public Task<StoredBookmark?> UpdateDataV2Async(byte[] id, string bookmarks, string? version, DateTime now, CancellationToken ct)
        => UpdateAsync(id, bookmarks, version, now, "updateV2", ct);

    private Task<StoredBookmark?> UpdateAsync(
        byte[] id, string bookmarks, string? version, DateTime now, string op, CancellationToken ct)
        => Timed(op, SyncId.ToString(id),
            async () =>
            {
                var doc = await mongo.Bookmarks.FindOneAndUpdateAsync(
                    ById(id), WriteUpdate(bookmarks, version, now),
                    new FindOneAndUpdateOptions<BookmarkDocument> { ReturnDocument = ReturnDocument.After },
                    ct).ConfigureAwait(false);
                return doc is null ? null : ToRecord(doc);
            });

    private async Task<(StoredBookmark? Updated, StoredBookmark? Current)> CasAsync(
        FilterDefinition<BookmarkDocument> match, byte[] id, string bookmarks, string? version, DateTime now,
        string op, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Single atomic operation: matched only while the base still holds.
            var won = await mongo.Bookmarks.FindOneAndUpdateAsync(
                match, WriteUpdate(bookmarks, version, now),
                new FindOneAndUpdateOptions<BookmarkDocument> { ReturnDocument = ReturnDocument.After },
                ct).ConfigureAwait(false);
            if (won is not null)
            {
                return (ToRecord(won), ToRecord(won));
            }

            // Lost or missing: one read to tell conflict apart from not-found.
            var current = await mongo.Bookmarks.Find(ById(id)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return (null, current is null ? null : ToRecord(current));
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo bookmarks.{Op} {Ms}ms", op, sw.ElapsedMilliseconds);
        }
    }

    public Task<(StoredBookmark? Updated, StoredBookmark? Current)> CompareAndSwapAsync(
        byte[] id, string bookmarks, string? version, DateTime baseTime, DateTime now, CancellationToken ct)
        => CasAsync(
            Builders<BookmarkDocument>.Filter.And(
                ById(id), Builders<BookmarkDocument>.Filter.Eq(x => x.LastUpdated, baseTime)),
            id, bookmarks, version, now, "cas", ct);

    /// <summary>BSON mirror of BookmarkMeta.MatchesBaseRevision. "Current" =
    /// revision &gt; 0 and metaStamp == lastUpdated; a missing revision (Node
    /// sync) or metaStamp counts as legacy, so base 0 matches it.</summary>
    private static FilterDefinition<BookmarkDocument> BaseRevisionFilter(long baseRevision)
    {
        var stampCurrent = new BsonDocument("$eq", new BsonArray { "$lastUpdated", "$metaStamp" });
        if (baseRevision == 0)
        {
            return new BsonDocument("$expr", new BsonDocument("$or", new BsonArray
            {
                new BsonDocument("$lte", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$revision", 0 }), 0 }),
                new BsonDocument("$not", new BsonArray { stampCurrent }),
            }));
        }

        return Builders<BookmarkDocument>.Filter.And(
            Builders<BookmarkDocument>.Filter.Eq(x => x.Revision, baseRevision),
            new BsonDocument("$expr", stampCurrent));
    }

    public Task<(StoredBookmark? Updated, StoredBookmark? Current)> CompareAndSwapByRevisionAsync(
        byte[] id, string bookmarks, string? version, long baseRevision, DateTime now, CancellationToken ct)
        => CasAsync(
            Builders<BookmarkDocument>.Filter.And(ById(id), BaseRevisionFilter(baseRevision)),
            id, bookmarks, version, now, "casRev", ct);

    /// <summary>Startup, once per sync: stamps syncs written before metaStamp
    /// existed (revision &gt; 0, no stamp) — see BookmarkMeta.BackfillStamp.
    /// Filtered on the lastUpdated just read, so a concurrent write wins.</summary>
    public async Task<(long Current, long Stale)> BackfillMetaStampsAsync(CancellationToken ct)
    {
        var f = Builders<BookmarkDocument>.Filter;
        var pending = f.And(f.Gt(x => x.Revision, 0), f.Exists(x => x.MetaStamp, false));
        long current = 0, stale = 0;
        using var cursor = await mongo.Bookmarks.FindAsync(pending, cancellationToken: ct).ConfigureAwait(false);
        while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
        {
            foreach (var doc in cursor.Current)
            {
                var stamp = BookmarkMeta.BackfillStamp(ToRecord(doc));
                var res = await mongo.Bookmarks.UpdateOneAsync(
                    f.And(f.Eq(x => x.Id, doc.Id), f.Eq(x => x.LastUpdated, doc.LastUpdated), f.Exists(x => x.MetaStamp, false)),
                    Builders<BookmarkDocument>.Update.Set(x => x.MetaStamp, stamp),
                    cancellationToken: ct).ConfigureAwait(false);
                if (res.ModifiedCount > 0)
                {
                    if (stamp == doc.LastUpdated) { current++; } else { stale++; }
                }
            }
        }

        return (current, stale);
    }

    public async Task<bool> DeleteAsync(byte[] id, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await mongo.Bookmarks.DeleteOneAsync(ById(id), ct).ConfigureAwait(false);
            return res.DeletedCount > 0;
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo bookmarks.delete {Ms}ms", sw.ElapsedMilliseconds);
        }
    }

    public async Task<long> CountAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await mongo.Bookmarks.EstimatedDocumentCountAsync(cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo bookmarks.count {Ms}ms", sw.ElapsedMilliseconds);
        }
    }
}

public sealed class MongoSyncLogStore(MongoContext mongo, ILogger<MongoSyncLogStore>? logger = null) : ISyncLogStore
{
    private readonly ILogger<MongoSyncLogStore> _log = logger ?? NullLogger<MongoSyncLogStore>.Instance;

    public async Task AddAsync(string ip, DateTime expiresAt, DateTime created, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await mongo.NewSyncLogs.InsertOneAsync(new NewSyncLogDocument
            {
                ExpiresAt = expiresAt,
                IpAddress = ip,
                SyncCreated = created,
            }, cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo newsynclogs.insert {Ms}ms", sw.ElapsedMilliseconds);
        }
    }

    public async Task<long> CountByIpAsync(string ip, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await mongo.NewSyncLogs.CountDocumentsAsync(x => x.IpAddress == ip, cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo newsynclogs.countByIp {Ms}ms", sw.ElapsedMilliseconds);
        }
    }
}

/// <summary>Mongo handoff store. Every change is one atomic operation filtered
/// on the live state (expiresAt &gt; now, attempts &lt; cap).</summary>
public sealed class MongoHandoffStore(MongoContext mongo, ILogger<MongoHandoffStore>? logger = null) : IHandoffStore
{
    private readonly ILogger<MongoHandoffStore> _log = logger ?? NullLogger<MongoHandoffStore>.Instance;
    private static FilterDefinitionBuilder<HandoffDocument> F => Builders<HandoffDocument>.Filter;

    private static BsonBinaryData Bin(byte[] syncId) => new(syncId, BsonBinarySubType.UuidStandard);

    private static FilterDefinition<HandoffDocument> Live(string key, int maxAttempts, DateTime now)
        => F.And(F.Eq(x => x.Id, key), F.Gt(x => x.ExpiresAt, now), F.Lt(x => x.Attempts, maxAttempts));

    private async Task<T> Timed<T>(string op, string? key, Func<Task<T>> run)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await run().ConfigureAwait(false);
        }
        finally
        {
            sw.Stop();
            _log.LogDebug("mongo handoffs.{Op} handoff={Key} {Ms}ms", op, LogSanitizer.SyncId(key), sw.ElapsedMilliseconds);
        }
    }

    public Task<bool> InsertAsync(StoredHandoff h, CancellationToken ct)
        => Timed("insert", h.Key, async () =>
        {
            try
            {
                await mongo.Handoffs.InsertOneAsync(new HandoffDocument
                {
                    Id = h.Key,
                    SyncId = Bin(h.SyncId),
                    Payload = h.Payload,
                    AuthHash = h.AuthHash,
                    Attempts = h.Attempts,
                    CreatedAt = h.CreatedAt,
                    ExpiresAt = h.ExpiresAt,
                }, cancellationToken: ct).ConfigureAwait(false);
                return true;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                return false;
            }
        });

    public Task<long> CountActiveAsync(byte[] syncId, DateTime now, CancellationToken ct)
        => Timed("countActive", null, () => mongo.Handoffs.CountDocumentsAsync(
            F.And(F.Eq(x => x.SyncId, Bin(syncId)), F.Gt(x => x.ExpiresAt, now)), cancellationToken: ct));

    public Task<StoredHandoff?> TakeAsync(string key, string? authHash, int maxAttempts, DateTime now, CancellationToken ct)
        => Timed("take", key, async () =>
        {
            var auth = authHash is null ? F.Exists(x => x.AuthHash, false) : F.Eq(x => x.AuthHash, authHash);
            var d = await mongo.Handoffs.FindOneAndDeleteAsync(F.And(Live(key, maxAttempts, now), auth), cancellationToken: ct)
                .ConfigureAwait(false);
            return d is null
                ? null
                : new StoredHandoff(d.Id, d.SyncId.Bytes, d.Payload, d.AuthHash, d.Attempts, d.CreatedAt, d.ExpiresAt);
        });

    public Task<int?> RecordFailureAsync(string key, int maxAttempts, DateTime now, CancellationToken ct)
        => Timed("recordFailure", key, async () =>
        {
            var d = await mongo.Handoffs.FindOneAndUpdateAsync(
                F.And(Live(key, maxAttempts, now), F.Exists(x => x.AuthHash)),
                Builders<HandoffDocument>.Update.Inc(x => x.Attempts, 1),
                new FindOneAndUpdateOptions<HandoffDocument> { ReturnDocument = ReturnDocument.After },
                ct).ConfigureAwait(false);
            return d?.Attempts;
        });

    public Task DeleteExhaustedAsync(string key, int maxAttempts, CancellationToken ct)
        => Timed<object?>("deleteExhausted", key, async () =>
        {
            await mongo.Handoffs.DeleteOneAsync(F.And(F.Eq(x => x.Id, key), F.Gte(x => x.Attempts, maxAttempts)), ct)
                .ConfigureAwait(false);
            return null;
        });

    public Task<bool> DeleteAsync(string key, byte[] syncId, DateTime now, CancellationToken ct)
        => Timed("delete", key, async () =>
        {
            var res = await mongo.Handoffs.DeleteOneAsync(
                    F.And(F.Eq(x => x.Id, key), F.Eq(x => x.SyncId, Bin(syncId)), F.Gt(x => x.ExpiresAt, now)), ct)
                .ConfigureAwait(false);
            return res.DeletedCount > 0;
        });

    public Task<long> DeleteBySyncAsync(byte[] syncId, CancellationToken ct)
        => Timed("deleteBySync", null, async () =>
        {
            var res = await mongo.Handoffs.DeleteManyAsync(F.Eq(x => x.SyncId, Bin(syncId)), ct).ConfigureAwait(false);
            return res.DeletedCount;
        });
}
