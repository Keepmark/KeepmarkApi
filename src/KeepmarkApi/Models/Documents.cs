using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace KeepmarkApi.Models;

/// <summary>Mirrors api/src/models/bookmarks.model.ts. _id is BSON Binary
/// subtype 4 (UUID) holding the 16 RFC 4122 bytes — never a Guid struct.</summary>
[BsonIgnoreExtraElements]
public sealed class BookmarkDocument
{
    [BsonId]
    public BsonBinaryData Id { get; set; } = null!;

    [BsonElement("bookmarks")]
    public string? Bookmarks { get; set; }

    [BsonElement("lastAccessed")]
    public DateTime LastAccessed { get; set; }

    [BsonElement("lastUpdated")]
    public DateTime LastUpdated { get; set; }

    [BsonElement("version")]
    [BsonIgnoreIfNull]
    public string? Version { get; set; }

    // v1.2 metadata (optional — absent on syncs written by older servers).
    [BsonElement("revision")]
    [BsonDefaultValue(0L)]
    public long Revision { get; set; }

    [BsonElement("hash")]
    [BsonIgnoreIfNull]
    public string? Hash { get; set; }

    [BsonElement("size")]
    [BsonDefaultValue(0L)]
    public long Size { get; set; }

    [BsonElement("createdAt")]
    [BsonIgnoreIfNull]
    public DateTime? CreatedAt { get; set; }

    // lastUpdated of this server's last write; differs when another server wrote since.
    [BsonElement("metaStamp")]
    [BsonIgnoreIfNull]
    public DateTime? MetaStamp { get; set; }
}

/// <summary>Mirrors api/src/models/newSyncLogs.model.ts (collection newsynclogs).</summary>
[BsonIgnoreExtraElements]
public sealed class NewSyncLogDocument
{
    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    [BsonElement("ipAddress")]
    public string? IpAddress { get; set; }

    [BsonElement("syncCreated")]
    public DateTime SyncCreated { get; set; }
}

/// <summary>v1.2 handoff voucher (collection handoffs). _id = SHA-256 hex of
/// the client's handoff ID; syncId = the sync's 16 bytes, Binary subtype 4
/// like bookmarks._id. payload is opaque client ciphertext.</summary>
[BsonIgnoreExtraElements]
public sealed class HandoffDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("syncId")]
    public BsonBinaryData SyncId { get; set; } = null!;

    [BsonElement("payload")]
    public string Payload { get; set; } = string.Empty;

    [BsonElement("authHash")]
    [BsonIgnoreIfNull]
    public string? AuthHash { get; set; }

    [BsonElement("attempts")]
    public int Attempts { get; set; }

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; }

    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }
}
