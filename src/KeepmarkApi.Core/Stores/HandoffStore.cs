namespace KeepmarkApi.Stores;

/// <summary>One sync handoff voucher (v1.2 extension, see docs/DEVELOPMENT.md
/// "Handoff vouchers"). <see cref="Key"/> is the SHA-256 (lowercase hex) of the
/// client's handoff ID, never the ID itself. <see cref="Payload"/> is opaque
/// client ciphertext; the server cannot read it.</summary>
public sealed record StoredHandoff(
    string Key,
    byte[] SyncId,
    string Payload,
    string? AuthHash,
    int Attempts,
    DateTime CreatedAt,
    DateTime ExpiresAt);

/// <summary>Store contract for handoff vouchers. Every state change is a
/// single atomic operation filtered on the voucher's live state
/// (not expired, attempts below the cap): never read-then-write.</summary>
public interface IHandoffStore
{
    /// <summary>False when a voucher with the same key already exists.</summary>
    Task<bool> InsertAsync(StoredHandoff handoff, CancellationToken ct);

    /// <summary>Live vouchers (expiresAt &gt; now) of one sync.</summary>
    Task<long> CountActiveAsync(byte[] syncId, DateTime now, CancellationToken ct);

    /// <summary>Atomic find-and-delete of a live voucher whose authHash equals
    /// <paramref name="authHash"/> (null: the voucher must have none) and whose
    /// attempts are below <paramref name="maxAttempts"/>. Null when nothing matched.</summary>
    Task<StoredHandoff?> TakeAsync(string key, string? authHash, int maxAttempts, DateTime now, CancellationToken ct);

    /// <summary>Atomic attempts += 1 on a live, code-protected voucher still
    /// below the cap. Returns the new count, or null when no such voucher.</summary>
    Task<int?> RecordFailureAsync(string key, int maxAttempts, DateTime now, CancellationToken ct);

    /// <summary>Deletes the voucher once its attempts reached the cap.</summary>
    Task DeleteExhaustedAsync(string key, int maxAttempts, CancellationToken ct);

    /// <summary>Deletes one live (expiresAt &gt; now) voucher of the given sync.
    /// False when none, so an expired one not yet swept answers 404 like redeem.</summary>
    Task<bool> DeleteAsync(string key, byte[] syncId, DateTime now, CancellationToken ct);

    /// <summary>Deletes every voucher of the given sync; returns how many.</summary>
    Task<long> DeleteBySyncAsync(byte[] syncId, CancellationToken ct);
}
