using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KeepmarkApi.Config;
using KeepmarkApi.Errors;
using KeepmarkApi.Logging;
using KeepmarkApi.Logic;
using KeepmarkApi.Stores;
using KeepmarkApi.Uuid;

namespace KeepmarkApi.Tests;

public sealed class HandoffTests
{
    private static readonly DateTime Now = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);

    // Reference vector for clients (docs/DEVELOPMENT.md "Handoff vouchers"):
    // V = bytes 0x00..0x1f, code "123456".
    private const string LinkSecret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    private const string VectorId = "tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6ys";
    private const string VectorKey = "48561ad6873ea3b31437dd70f9ef92909cc6f1d2f895dc95d07b87c87db04bf5";
    private const string VectorEncKey = "1030d5c122b6aa162a6c7661491fe21f7d1506e1f5906ef4267f02d864f505fe";
    private const string VectorEncKeyNoCode = "4b96080ce8f6b3acf759b2d7521fa391c123675a31bef4be967a503df0c9c692";
    private const string VectorAuth = "5MgSvJvzkiItQgb54bdjmJXprBtSWLThiXDGISEiBRc";
    private const string VectorAuthHash = "f00e72ccdcc85e56bacee9e012694482fd1b5abaf8d5b0f6d93e34b6198eacdc";

    // Full payload vector (code "123456"): fixed nonce a0..ab, service URL as
    // decoded from the link's s parameter, derived key = bytes 00..1f.
    private const string VectorService = "https://sync.example.com/api";
    private const string VectorPlaintext =
        "{\"v\":1,\"s\":\"https://sync.example.com/api\",\"id\":\"0123456789abcdef0123456789abcdef\","
        + "\"k\":\"AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=\",\"l\":\"Laptop\"}";
    private const string VectorPayload =
        "oKGio6SlpqeoqaqrpzCWtg5_WbR5gSWr_KBfQOO5mQ6CE_s-xiw9HZFjd7L4k_payhKpkeDsu8Tx7EU-CtiiLM-Pzlc0uB4jNhlXHXoxrHof0iF4e-aDwKJ5OIl1N4OgA7cLZvgRboF3IYHKdvMhUKdXf06pB9w1HlOC5_7ju0ORthRTbWS2MYYpNBJ4U9wo7Kz639Ku2eBWKk7n4-vI_ptRCBZDOsGtfENv8KgI";
    private const string VectorLink =
        "keepmark://sync?v=2&s=https%3A%2F%2Fsync.example.com%2Fapi&t=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8&c=1";

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string NewToken() => B64Url(RandomNumberGenerator.GetBytes(32));

    private static string Payload(int bytes = 64) => B64Url(RandomNumberGenerator.GetBytes(bytes));

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    private sealed record Rig(HandoffLogic Logic, FakeHandoffStore Handoffs, FakeBookmarkStore Bookmarks, string SyncId, XbsSettings Settings);

    private static Rig Make(Action<XbsSettings>? tweak = null)
    {
        var s = new XbsSettings();
        tweak?.Invoke(s);
        var bookmarks = new FakeBookmarkStore();
        var id = SyncId.New();
        bookmarks.SeedLegacy(new StoredBookmark(id, "blob", Now, Now, "1.8.0"));
        var handoffs = new FakeHandoffStore();
        return new Rig(new HandoffLogic(handoffs, bookmarks, s), handoffs, bookmarks, SyncId.ToString(id), s);
    }

    private static Task<KeepmarkApi.Services.HandoffCreatedResponse> Create(Rig r, string handoffId, string? authHash = null, int? ttl = null, string? payload = null)
        => r.Logic.CreateAsync(r.SyncId, Json(new { handoffId, payload = payload ?? Payload(), ttlSeconds = ttl, authHash }), Now);

    // ---- client derivation vector ----

    [Fact]
    public void ClientVector_DerivesWithHkdfSha256AndMatchesServerRules()
    {
        var v = Convert.FromBase64String(LinkSecret + "=");
        Assert.Equal(Enumerable.Range(0, 32).Select(i => (byte)i), v);
        var id = HKDF.DeriveKey(HashAlgorithmName.SHA256, v, 32, [], Encoding.UTF8.GetBytes("keepmark-handoff-id"));
        var ikm = v.Concat(Encoding.UTF8.GetBytes("123456")).ToArray();
        var enc = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, [], Encoding.UTF8.GetBytes("keepmark-handoff-enc"));
        var encNoCode = HKDF.DeriveKey(HashAlgorithmName.SHA256, v, 32, [], Encoding.UTF8.GetBytes("keepmark-handoff-enc"));
        var auth = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, [], Encoding.UTF8.GetBytes("keepmark-handoff-auth"));

        Assert.Equal(VectorId, B64Url(id));
        Assert.Equal(VectorEncKey, Convert.ToHexString(enc).ToLowerInvariant());
        Assert.Equal(VectorEncKeyNoCode, Convert.ToHexString(encNoCode).ToLowerInvariant());
        Assert.Equal(VectorAuth, B64Url(auth));
        Assert.True(HandoffRules.IsToken(VectorId));
        Assert.Equal(VectorKey, HandoffRules.KeyOf(VectorId));
        Assert.Equal(VectorAuthHash, HandoffRules.AuthHashOf(VectorAuth));
    }

    [Fact]
    public void ClientVector_PayloadIsAesGcmWithBoundAad()
    {
        var enc = Convert.FromHexString(VectorEncKey);
        var nonce = Enumerable.Range(0xa0, 12).Select(i => (byte)i).ToArray();
        var aad = Encoding.UTF8.GetBytes("keepmark-handoff-v1|" + VectorId + "|" + VectorService);
        var pt = Encoding.UTF8.GetBytes(VectorPlaintext);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(enc, 16))
        {
            gcm.Encrypt(nonce, pt, ct, tag, aad);
        }

        Assert.Equal(VectorPayload, B64Url([.. nonce, .. ct, .. tag]));
        Assert.True(HandoffRules.IsPayload(VectorPayload, 4096));
        Assert.Equal(VectorLink,
            "keepmark://sync?v=2&s=" + Uri.EscapeDataString(VectorService) + "&t=" + LinkSecret + "&c=1");
    }

    // ---- rules ----

    [Theory]
    [InlineData(VectorId, true)]
    [InlineData("tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6ys=", false)] // padded
    [InlineData("tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6y", false)]  // 42 chars
    [InlineData("tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6yt", false)] // non-zero tail bits
    [InlineData("tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6y+", false)] // standard alphabet
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsToken_AcceptsCanonical32ByteBase64UrlOnly(string? value, bool ok)
        => Assert.Equal(ok, HandoffRules.IsToken(value));

    [Fact]
    public void IsPayload_EnforcesSizeAndAlphabet()
    {
        Assert.True(HandoffRules.IsPayload(Payload(HandoffRules.MinPayloadBytes), 4096));
        Assert.False(HandoffRules.IsPayload(Payload(HandoffRules.MinPayloadBytes - 1), 4096));
        Assert.True(HandoffRules.IsPayload(Payload(4096), 4096));
        Assert.False(HandoffRules.IsPayload(Payload(4097), 4096));
        Assert.False(HandoffRules.IsPayload(Payload() + "=", 4096));
        Assert.False(HandoffRules.IsPayload("not base64!", 4096));
    }

    [Fact]
    public void Validate_DefaultsPassAndBoundsFail()
    {
        Assert.Null(HandoffRules.Validate(new XbsSettings.HandoffSettings()));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { DefaultTtlSeconds = 30 }));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { DefaultTtlSeconds = 7200 }));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { MaxTtlSeconds = 90000 }));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { MaxActivePerSync = 0 }));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { MaxAttempts = 0 }));
        Assert.NotNull(HandoffRules.Validate(new XbsSettings.HandoffSettings { MaxPayloadBytes = 100 }));
    }

    [Fact]
    public void LogPath_RedactsHandoffIdSegments()
    {
        var path = LogSanitizer.Path($"/handoffs/{VectorId}/redeem");
        Assert.DoesNotContain(VectorId, path);
        Assert.Equal("/handoffs/tGgg…ys/redeem", path);
        var sync = "0123456789abcdef0123456789abcdef";
        Assert.Equal("/bookmarks/0123…ef/handoffs/tGgg…ys", LogSanitizer.Path($"/bookmarks/{sync}/handoffs/{VectorId}"));
        // A padded or encoded ID is refused by the route but must not leak either.
        Assert.Equal("/handoffs/tGgg…ys=/redeem", LogSanitizer.Path($"/handoffs/{VectorId}=/redeem"));
        Assert.Equal("/handoffs/tGgg…ys%3D/redeem", LogSanitizer.Path($"/handoffs/{VectorId}%3D/redeem"));
    }

    // ---- create ----

    [Fact]
    public async Task Create_StoresHashedKeyDefaultTtlAndNoCode()
    {
        var r = Make();
        var res = await Create(r, VectorId);
        Assert.Equal(Now.AddSeconds(600), res.ExpiresAt);
        Assert.False(res.CodeRequired);
        var stored = Assert.Single(r.Handoffs.Docs.Values);
        Assert.Equal(VectorKey, stored.Key);
        Assert.DoesNotContain(r.Handoffs.Docs.Keys, k => k == VectorId);
        Assert.Null(stored.AuthHash);
        Assert.Empty(r.Bookmarks.Touched); // offering does not count as using the sync
    }

    [Fact]
    public async Task Create_WithCodeAndCustomTtl()
    {
        var r = Make();
        var res = await Create(r, NewToken(), VectorAuthHash, 3600);
        Assert.True(res.CodeRequired);
        Assert.Equal(Now.AddHours(1), res.ExpiresAt);
    }

    [Theory]
    [InlineData(59)]
    [InlineData(3601)]
    public async Task Create_TtlOutOfRange_400(int ttl)
    {
        var r = Make();
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => Create(r, NewToken(), ttl: ttl));
    }

    [Fact]
    public async Task Create_ValidatesBody()
    {
        var r = Make();
        await Assert.ThrowsAsync<RequiredDataNotFoundException>(() => r.Logic.CreateAsync(r.SyncId, Json(new { payload = Payload() }), Now));
        await Assert.ThrowsAsync<RequiredDataNotFoundException>(() => r.Logic.CreateAsync(r.SyncId, Json(new { handoffId = NewToken() }), Now));
        await Assert.ThrowsAsync<RequiredDataNotFoundException>(() => r.Logic.CreateAsync(r.SyncId, Json(new { handoffId = 42, payload = Payload() }), Now));
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => Create(r, "short"));
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => Create(r, NewToken(), authHash: "ABC"));
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => Create(r, NewToken(), payload: Payload(5000)));
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() =>
            r.Logic.CreateAsync(r.SyncId, Json(new { handoffId = NewToken(), payload = Payload(), ttlSeconds = "600" }), Now));
        Assert.Empty(r.Handoffs.Docs);
    }

    [Fact]
    public async Task Create_UnknownOrMalformedSync_401()
    {
        var r = Make();
        await Assert.ThrowsAsync<SyncNotFoundException>(() =>
            r.Logic.CreateAsync(SyncId.ToString(SyncId.New()), Json(new { handoffId = NewToken(), payload = Payload() }), Now));
        await Assert.ThrowsAsync<InvalidSyncIdException>(() =>
            r.Logic.CreateAsync("nope", Json(new { handoffId = NewToken(), payload = Payload() }), Now));
    }

    [Fact]
    public async Task Create_PerSyncCap_406_ExpiredDoNotCount()
    {
        var r = Make(s => s.Handoff.MaxActivePerSync = 2);
        await Create(r, NewToken());
        await Create(r, NewToken());
        await Assert.ThrowsAsync<HandoffLimitExceededException>(() => Create(r, NewToken()));
        var old = r.Handoffs.Docs.Keys.First();
        r.Handoffs.Docs[old] = r.Handoffs.Docs[old] with { ExpiresAt = Now };
        await Create(r, NewToken());
    }

    [Fact]
    public async Task Create_DuplicateId_409()
    {
        var r = Make();
        await Create(r, VectorId);
        await Assert.ThrowsAsync<HandoffExistsException>(() => Create(r, VectorId));
    }

    [Fact]
    public async Task Disabled_404_AndOffline_503()
    {
        var off = Make(s => s.Handoff.Enabled = false);
        await Assert.ThrowsAsync<RouteNotImplementedException>(() => Create(off, NewToken()));
        await Assert.ThrowsAsync<RouteNotImplementedException>(() => off.Logic.RedeemAsync(NewToken(), Json(new { }), Now));
        Assert.Null(HandoffLogic.Capability(off.Settings));
        // The gate comes before the sync ID check: no 401 leaks the route.
        await Assert.ThrowsAsync<RouteNotImplementedException>(() =>
            off.Logic.CreateAsync("nope", Json(new { handoffId = NewToken(), payload = Payload() }), Now));
        await Assert.ThrowsAsync<RouteNotImplementedException>(() => off.Logic.RevokeAsync("nope", NewToken(), Now));
        await Assert.ThrowsAsync<RouteNotImplementedException>(() => off.Logic.RevokeAllAsync("nope"));
        var down = Make(s => s.Status.Online = false);
        await Assert.ThrowsAsync<ServiceNotAvailableException>(() => Create(down, NewToken()));
    }

    // ---- redeem ----

    [Fact]
    public async Task Redeem_NoCode_ReturnsPayloadOnce()
    {
        var r = Make();
        var payload = Payload();
        await Create(r, VectorId, payload: payload);
        var res = await r.Logic.RedeemAsync(VectorId, Json(new { }), Now);
        Assert.Equal(payload, res.Payload);
        Assert.Empty(r.Handoffs.Docs);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { }), Now));
    }

    [Fact]
    public async Task Redeem_Expired_UnknownOrMalformed_404()
    {
        var r = Make();
        await Create(r, VectorId, ttl: 60);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { }), Now.AddSeconds(60)));
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(NewToken(), Json(new { }), Now));
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync("bad", Json(new { }), Now));
    }

    [Fact]
    public async Task Redeem_WithCode_RightCodeWins()
    {
        var r = Make();
        await Create(r, VectorId, VectorAuthHash);
        var res = await r.Logic.RedeemAsync(VectorId, Json(new { auth = VectorAuth }), Now);
        Assert.NotEmpty(res.Payload);
    }

    [Fact]
    public async Task Redeem_WrongOrMissingCode_CountsDownThenDeletes()
    {
        var r = Make();
        await Create(r, VectorId, VectorAuthHash);
        var e1 = await Assert.ThrowsAsync<HandoffAuthFailedException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = NewToken() }), Now));
        Assert.Equal(2, e1.AttemptsLeft);
        var e2 = await Assert.ThrowsAsync<HandoffAuthFailedException>(() => r.Logic.RedeemAsync(VectorId, Json(new { }), Now));
        Assert.Equal(1, e2.AttemptsLeft);
        var e3 = await Assert.ThrowsAsync<HandoffAuthFailedException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = NewToken() }), Now));
        Assert.Equal(0, e3.AttemptsLeft);
        Assert.Empty(r.Handoffs.Docs);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = VectorAuth }), Now));
    }

    [Fact]
    public async Task Redeem_ExhaustedVoucherCannotBeTakenEvenBeforeDeletion()
    {
        var r = Make();
        await Create(r, VectorId, VectorAuthHash);
        r.Handoffs.Docs[VectorKey] = r.Handoffs.Docs[VectorKey] with { Attempts = 3 };
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = VectorAuth }), Now));
    }

    [Fact]
    public async Task Redeem_CodeOnUnprotectedVoucher_404_VoucherKept()
    {
        var r = Make();
        await Create(r, VectorId);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = VectorAuth }), Now));
        Assert.Single(r.Handoffs.Docs);
    }

    [Fact]
    public async Task Redeem_MalformedAuth_400()
    {
        var r = Make();
        await Create(r, VectorId, VectorAuthHash);
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => r.Logic.RedeemAsync(VectorId, Json(new { auth = "123456" }), Now));
        Assert.Equal(0, r.Handoffs.Docs[VectorKey].Attempts);
    }

    [Fact]
    public async Task Redeem_NonObjectBody_400_NoAttempt()
    {
        var r = Make();
        await Create(r, VectorId, VectorAuthHash);
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => r.Logic.RedeemAsync(VectorId, Json(new[] { 1 }), Now));
        await Assert.ThrowsAsync<InvalidHandoffRequestException>(() => r.Logic.RedeemAsync(VectorId, Json("x"), Now));
        Assert.Equal(0, r.Handoffs.Docs[VectorKey].Attempts);
    }

    [Fact]
    public async Task Redeem_SyncDeletedMeanwhile_404()
    {
        var r = Make();
        await Create(r, VectorId);
        r.Bookmarks.Docs.Clear();
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RedeemAsync(VectorId, Json(new { }), Now));
        Assert.Empty(r.Handoffs.Docs);
    }

    // ---- revoke ----

    [Fact]
    public async Task Revoke_OneThenAll()
    {
        var r = Make();
        await Create(r, VectorId);
        await Create(r, NewToken());
        await Create(r, NewToken());
        await r.Logic.RevokeAsync(r.SyncId, VectorId, Now);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RevokeAsync(r.SyncId, VectorId, Now));
        Assert.Equal(2, (await r.Logic.RevokeAllAsync(r.SyncId)).Deleted);
        Assert.Equal(0, (await r.Logic.RevokeAllAsync(r.SyncId)).Deleted);
    }

    [Fact]
    public async Task Revoke_ExpiredNotYetSwept_404()
    {
        var r = Make();
        await Create(r, VectorId, ttl: 60);
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RevokeAsync(r.SyncId, VectorId, Now.AddSeconds(60)));
    }

    [Fact]
    public async Task Revoke_OtherSyncsVoucher_404_AndUnknownSync_401()
    {
        var r = Make();
        await Create(r, VectorId);
        var other = SyncId.New();
        r.Bookmarks.SeedLegacy(new StoredBookmark(other, "b", Now, Now, "1.8.0"));
        await Assert.ThrowsAsync<HandoffNotFoundException>(() => r.Logic.RevokeAsync(SyncId.ToString(other), VectorId, Now));
        Assert.Single(r.Handoffs.Docs);
        await Assert.ThrowsAsync<SyncNotFoundException>(() => r.Logic.RevokeAllAsync(SyncId.ToString(SyncId.New())));
    }

    [Fact]
    public async Task DeletingTheSync_DropsItsHandoffs()
    {
        var r = Make();
        await Create(r, VectorId);
        var bookmarks = new BookmarksLogic(r.Bookmarks, new FakeSyncLogStore(), r.Settings, null, r.Handoffs);
        await bookmarks.DeleteAsync(r.SyncId);
        Assert.Empty(r.Handoffs.Docs);
    }

    // ---- capabilities ----

    [Fact]
    public async Task Info_ExtendedAdvertisesHandoffLimits_LegacyUntouched()
    {
        var r = Make();
        var info = new InfoLogic(new BookmarksLogic(r.Bookmarks, new FakeSyncLogStore(), r.Settings), r.Settings);
        var ext = await info.GetInfoAsync(default, extended: true);
        Assert.Equal(600, ext.Capabilities!.Handoff!.DefaultTtlSeconds);
        Assert.Equal(3600, ext.Capabilities.Handoff.MaxTtlSeconds);
        Assert.Equal(3, ext.Capabilities.Handoff.MaxAttempts);
        var legacy = await info.GetInfoAsync(default, extended: false);
        Assert.Null(legacy.Capabilities);
        var json = JsonSerializer.Serialize(ext.Capabilities);
        Assert.Contains("\"handoff\":{\"defaultTtlSeconds\":600", json);
    }
}
