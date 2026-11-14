using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using KeepmarkApi.Config;
using KeepmarkApi.Errors;
using KeepmarkApi.Logging;
using KeepmarkApi.Services;
using KeepmarkApi.Stores;
using KeepmarkApi.Uuid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace KeepmarkApi.Logic;

/// <summary>Wire formats and limits of handoff vouchers. Pure, unit-tested.
/// The client derives every value from a random 32-byte secret V that only
/// travels in the link (docs/DEVELOPMENT.md "Handoff vouchers"); the server
/// sees the handoff ID, the ciphertext and, for a code-protected voucher, the
/// SHA-256 of the auth value — never V, the code or the sync key.</summary>
public static partial class HandoffRules
{
    public const int MinTtlSeconds = 60;
    public const int MaxTtlCapSeconds = 86400;
    /// <summary>AES-GCM nonce (12) + tag (16) + at least one byte.</summary>
    public const int MinPayloadBytes = 29;

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex Base64UrlRegex();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex HashRegex();

    /// <summary>Handoff ID / auth value: 32 bytes as unpadded base64url (43 chars).</summary>
    public static bool IsToken(string? value)
        => value is not null && TokenRegex().IsMatch(value) && TryDecode(value, out var b) && b.Length == 32;

    public static bool IsAuthHash(string? value) => value is not null && HashRegex().IsMatch(value);

    /// <summary>Store key: SHA-256 of the decoded handoff ID, lowercase hex.
    /// A database dump therefore holds no redeemable ID.</summary>
    public static string KeyOf(string handoffId)
        => Convert.ToHexString(SHA256.HashData(Decode(handoffId))).ToLowerInvariant();

    /// <summary>What a redeemer's auth value is compared against.</summary>
    public static string AuthHashOf(string auth)
        => Convert.ToHexString(SHA256.HashData(Decode(auth))).ToLowerInvariant();

    /// <summary>Opaque ciphertext: unpadded base64url, decoded size in range.</summary>
    public static bool IsPayload(string? value, int maxBytes)
        => value is not null
            && value.Length <= (maxBytes * 4 + 2) / 3
            && Base64UrlRegex().IsMatch(value)
            && TryDecode(value, out var b)
            && b.Length >= MinPayloadBytes
            && b.Length <= maxBytes;

    /// <summary>Startup check; null when the settings are usable.</summary>
    public static string? Validate(XbsSettings.HandoffSettings s)
    {
        if (s.MaxTtlSeconds < MinTtlSeconds || s.MaxTtlSeconds > MaxTtlCapSeconds)
        {
            return $"Handoff.MaxTtlSeconds must be {MinTtlSeconds}-{MaxTtlCapSeconds}";
        }

        if (s.DefaultTtlSeconds < MinTtlSeconds || s.DefaultTtlSeconds > s.MaxTtlSeconds)
        {
            return $"Handoff.DefaultTtlSeconds must be {MinTtlSeconds}-Handoff.MaxTtlSeconds";
        }

        if (s.MaxActivePerSync < 1 || s.MaxActivePerSync > 100)
        {
            return "Handoff.MaxActivePerSync must be 1-100";
        }

        if (s.MaxAttempts < 1 || s.MaxAttempts > 10)
        {
            return "Handoff.MaxAttempts must be 1-10";
        }

        if (s.MaxPayloadBytes < 256 || s.MaxPayloadBytes > 65536)
        {
            return "Handoff.MaxPayloadBytes must be 256-65536";
        }

        return null;
    }

    private static byte[] Decode(string value)
        => TryDecode(value, out var bytes) ? bytes : throw new InvalidHandoffRequestException();

    private static bool TryDecode(string value, out byte[] bytes)
    {
        bytes = [];
        // Canonical unpadded base64url only: length % 4 == 1 is never valid,
        // and the unused low bits of the last character must be zero.
        if (value.Length % 4 == 1)
        {
            return false;
        }

        var b64 = value.Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
        try
        {
            bytes = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return false;
        }

        var canonical = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Equals(canonical, value, StringComparison.Ordinal);
    }
}

/// <summary>Request-body validation for the handoff routes. Strict: fields
/// must be JSON strings/integers (no Node-style coercion, these routes are new).</summary>
public static class HandoffRequests
{
    public sealed record CreateRequest(string HandoffId, string Payload, int? TtlSeconds, string? AuthHash);

    public static CreateRequest ParseCreate(JsonElement body, int maxPayloadBytes)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new RequiredDataNotFoundException();
        }

        var handoffId = String(body, "handoffId") ?? throw new RequiredDataNotFoundException();
        var payload = String(body, "payload") ?? throw new RequiredDataNotFoundException();
        if (!HandoffRules.IsToken(handoffId) || !HandoffRules.IsPayload(payload, maxPayloadBytes))
        {
            throw new InvalidHandoffRequestException();
        }

        int? ttl = null;
        if (body.TryGetProperty("ttlSeconds", out var t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out var n))
            {
                throw new InvalidHandoffRequestException();
            }

            ttl = n;
        }

        string? authHash = null;
        if (body.TryGetProperty("authHash", out var a) && a.ValueKind != JsonValueKind.Null)
        {
            authHash = a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (!HandoffRules.IsAuthHash(authHash))
            {
                throw new InvalidHandoffRequestException();
            }
        }

        return new CreateRequest(handoffId, payload, ttl, authHash);
    }

    /// <summary>Redeem body: optional <c>auth</c> (43-char base64url). Empty
    /// body, absent or null = no code; a non-object body or any other malformed
    /// <c>auth</c> is a 400 (and never counts as an attempt).</summary>
    public static string? ParseRedeem(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidHandoffRequestException();
        }

        if (!body.TryGetProperty("auth", out var a) || a.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var auth = a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        return HandoffRules.IsToken(auth) ? auth : throw new InvalidHandoffRequestException();
    }

    private static string? String(JsonElement body, string name)
        => body.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(el.GetString())
            ? el.GetString()
            : null;
}

/// <summary>Handoff voucher rules: create (sync must exist, per-sync cap,
/// TTL bounds), single-use redeem (atomic take; wrong codes counted
/// atomically, voucher deleted at the cap), revoke one / all. Redeem answers
/// one 404 for unknown, expired, used, revoked and locked vouchers.
/// Handoff IDs are bearer-like: logs show the truncated store key only.</summary>
public sealed class HandoffLogic(
    IHandoffStore handoffs,
    IBookmarkStore bookmarks,
    XbsSettings settings,
    ILogger<HandoffLogic>? logger = null)
{
    private readonly ILogger<HandoffLogic> _log = logger ?? NullLogger<HandoffLogic>.Instance;
    private XbsSettings.HandoffSettings Cfg => settings.Handoff;

    public bool Enabled => Cfg.Enabled;

    /// <summary>/info capabilities.handoff; null when the feature is off.</summary>
    public static HandoffCapability? Capability(XbsSettings settings)
        => settings.Handoff.Enabled
            ? new HandoffCapability
            {
                DefaultTtlSeconds = settings.Handoff.DefaultTtlSeconds,
                MaxTtlSeconds = settings.Handoff.MaxTtlSeconds,
                MaxActivePerSync = settings.Handoff.MaxActivePerSync,
                MaxAttempts = settings.Handoff.MaxAttempts,
                MaxPayloadBytes = settings.Handoff.MaxPayloadBytes,
            }
            : null;

    private void CheckAvailable()
    {
        if (!Cfg.Enabled)
        {
            throw new RouteNotImplementedException();
        }

        if (!settings.Status.Online)
        {
            throw new ServiceNotAvailableException();
        }
    }

    public async Task<HandoffCreatedResponse> CreateAsync(string syncId, JsonElement body, DateTime now, CancellationToken ct = default)
    {
        // Feature gate first: with Handoff.Enabled = false every route is the
        // 404 catch-all, whatever the sync ID looks like.
        CheckAvailable();
        var idBytes = SyncId.Parse(syncId);
        var req = HandoffRequests.ParseCreate(body, Cfg.MaxPayloadBytes);
        var ttl = req.TtlSeconds ?? Cfg.DefaultTtlSeconds;
        if (ttl < HandoffRules.MinTtlSeconds || ttl > Cfg.MaxTtlSeconds)
        {
            _log.LogDebug("Handoff refused: ttl={Ttl}s outside {Min}-{Max}s", ttl, HandoffRules.MinTtlSeconds, Cfg.MaxTtlSeconds);
            throw new InvalidHandoffRequestException();
        }

        // Read-only check: offering a handoff does not count as using the sync.
        if (await bookmarks.FindByIdAsync(idBytes, ct).ConfigureAwait(false) is null)
        {
            _log.LogDebug("Handoff refused: sync not found id={Id}", LogSanitizer.SyncId(syncId));
            throw new SyncNotFoundException();
        }

        // Soft cap: concurrent creates may overshoot by the number in flight.
        var active = await handoffs.CountActiveAsync(idBytes, now, ct).ConfigureAwait(false);
        if (active >= Cfg.MaxActivePerSync)
        {
            _log.LogInformation("Handoff refused: limit reached id={Id} active={Active} limit={Limit}",
                LogSanitizer.SyncId(syncId), active, Cfg.MaxActivePerSync);
            throw new HandoffLimitExceededException();
        }

        var key = HandoffRules.KeyOf(req.HandoffId);
        var expiresAt = Time.SyncTime.TruncateToMs(now.AddSeconds(ttl));
        var created = new StoredHandoff(key, idBytes, req.Payload, req.AuthHash, 0, Time.SyncTime.TruncateToMs(now), expiresAt);
        if (!await handoffs.InsertAsync(created, ct).ConfigureAwait(false))
        {
            _log.LogInformation("Handoff refused: duplicate handoff={Key}", LogSanitizer.SyncId(key));
            throw new HandoffExistsException();
        }

        _log.LogInformation("Handoff created id={Id} handoff={Key} ttl={Ttl}s code={Code}",
            LogSanitizer.SyncId(syncId), LogSanitizer.SyncId(key), ttl, req.AuthHash is not null);
        return new HandoffCreatedResponse { ExpiresAt = expiresAt, CodeRequired = req.AuthHash is not null };
    }

    public async Task<HandoffRedeemedResponse> RedeemAsync(string handoffId, JsonElement body, DateTime now, CancellationToken ct = default)
    {
        CheckAvailable();
        if (!HandoffRules.IsToken(handoffId))
        {
            // Malformed IDs can never exist: same answer as a missing voucher.
            throw new HandoffNotFoundException();
        }

        var auth = HandoffRequests.ParseRedeem(body);
        var key = HandoffRules.KeyOf(handoffId);
        var authHash = auth is null ? null : HandoffRules.AuthHashOf(auth);
        var taken = await handoffs.TakeAsync(key, authHash, Cfg.MaxAttempts, now, ct).ConfigureAwait(false);
        if (taken is not null)
        {
            if (await bookmarks.FindByIdAsync(taken.SyncId, ct).ConfigureAwait(false) is null)
            {
                _log.LogInformation("Handoff dropped: its sync no longer exists handoff={Key}", LogSanitizer.SyncId(key));
                throw new HandoffNotFoundException();
            }

            _log.LogInformation("Handoff redeemed handoff={Key}", LogSanitizer.SyncId(key));
            return new HandoffRedeemedResponse { Payload = taken.Payload };
        }

        // No match: either no live voucher, or a code-protected one with a
        // wrong/missing code. Only the latter counts an attempt.
        var attempts = await handoffs.RecordFailureAsync(key, Cfg.MaxAttempts, now, ct).ConfigureAwait(false);
        if (attempts is null)
        {
            _log.LogDebug("Handoff redeem: not found handoff={Key}", LogSanitizer.SyncId(key));
            throw new HandoffNotFoundException();
        }

        var left = Math.Max(0, Cfg.MaxAttempts - attempts.Value);
        if (left == 0)
        {
            await handoffs.DeleteExhaustedAsync(key, Cfg.MaxAttempts, ct).ConfigureAwait(false);
            _log.LogInformation("Handoff locked after {Max} wrong codes, deleted handoff={Key}", Cfg.MaxAttempts, LogSanitizer.SyncId(key));
        }
        else
        {
            _log.LogInformation("Handoff redeem: wrong code handoff={Key} attemptsLeft={Left}", LogSanitizer.SyncId(key), left);
        }

        throw new HandoffAuthFailedException(left);
    }

    public async Task RevokeAsync(string syncId, string handoffId, DateTime now, CancellationToken ct = default)
    {
        // Feature gate first: with Handoff.Enabled = false every route is the
        // 404 catch-all, whatever the sync ID looks like.
        CheckAvailable();
        var idBytes = SyncId.Parse(syncId);
        await RequireSyncAsync(idBytes, syncId, ct).ConfigureAwait(false);
        if (!HandoffRules.IsToken(handoffId)
            || !await handoffs.DeleteAsync(HandoffRules.KeyOf(handoffId), idBytes, now, ct).ConfigureAwait(false))
        {
            throw new HandoffNotFoundException();
        }

        _log.LogInformation("Handoff revoked id={Id} handoff={Key}",
            LogSanitizer.SyncId(syncId), LogSanitizer.SyncId(HandoffRules.KeyOf(handoffId)));
    }

    public async Task<HandoffRevokedResponse> RevokeAllAsync(string syncId, CancellationToken ct = default)
    {
        // Feature gate first: with Handoff.Enabled = false every route is the
        // 404 catch-all, whatever the sync ID looks like.
        CheckAvailable();
        var idBytes = SyncId.Parse(syncId);
        await RequireSyncAsync(idBytes, syncId, ct).ConfigureAwait(false);
        var deleted = await handoffs.DeleteBySyncAsync(idBytes, ct).ConfigureAwait(false);
        _log.LogInformation("Handoffs revoked id={Id} count={Count}", LogSanitizer.SyncId(syncId), deleted);
        return new HandoffRevokedResponse { Deleted = deleted };
    }

    private async Task RequireSyncAsync(byte[] idBytes, string syncId, CancellationToken ct)
    {
        if (await bookmarks.FindByIdAsync(idBytes, ct).ConfigureAwait(false) is null)
        {
            _log.LogDebug("Handoff: sync not found id={Id}", LogSanitizer.SyncId(syncId));
            throw new SyncNotFoundException();
        }
    }
}
