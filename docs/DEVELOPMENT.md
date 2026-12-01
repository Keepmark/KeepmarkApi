# Keepmark Server — developer and operations guide

Technical reference: layout, v1.1/v1.2 API contracts, configuration,
Docker, logging, operations, testing and security notes.
Product overview: [README](../README.md). Running a public service? Start
with the [operator guide](operators.md).

The reference Node service lives in `../api` of the development checkout.

## Status

- Contract: v1.1.x frozen (Node parity) + v1.2 extended (opt-in, see below).
- Tests: 228 xUnit (no infra) + `scripts/e2e-v1.sh` (26 checks) +
  `scripts/e2e-v12.sh` (20 checks) + `scripts/e2e-handoff.sh` (26 checks)
  against live Mongo.
- Verified compat matrix: new⇄old clients/servers, concurrent-push chaos —
  see [Testing](#testing).
- **Run a public service?** Start with [`operators.md`](operators.md):
  why switch, FAQ. Moving from Node: [`migration.md`](migration.md).

## Layout

- `src/KeepmarkApi` (net10.0, `Microsoft.NET.Sdk.Web`) — hosting + adapters:
  - `Program.cs` — Kestrel (`MaxSyncSize` cap), CORS, per-IP fixed-window throttle
    (+ `Retry-After`), `ForwardedHeaders` iff `BehindProxy`, HSTS iff direct HTTPS,
    security + `no-store` headers, hot verbosity gate, redacted settings dump,
    Mongo index bootstrap.
  - `Controllers/` — `BookmarksController` (CRUD + `HEAD`, conditional `GET`,
    contract shaping legacy/extended), `HandoffsController` (v1.2 handoff
    vouchers), `InfoController` (`/info` + v1.2 `capabilities`),
    `RootController` (landing page with logo, status, credits).
  - `Data/` — `MongoContext` (connection builder, `XBROWSERSYNC_DB_*` fallback,
    TTL + `ipAddress` indexes, `SyncExpiryDays` TTL, `handoffs` TTL) +
    `MongoStores` (timed operations, `MongoHandoffStore`).
  - `Middleware/` — `ErrorHandlerMiddleware` (`XbsException` → status,
    body-too-large → 413, routing 404/405 → 404 shape, rest → 500),
    `OriginGuardMiddleware` (exact-string origins only).
  - `Models/` — `BookmarkDocument` (`_id` = BSON Binary subtype 4, 16 RFC 4122
    bytes — never `Guid`), `NewSyncLogDocument`, `HandoffDocument`.
  - `Logging/` — `LogLevelWatcher` (on-the-fly level switch, no restart).
  - `wwwroot/` — `logo.svg` (stacked logo, 5D tile + white wordmark, landing page), `logo.png`,
    `favicon.png` (from `../KeepmarkMobile/brand`).
- `src/KeepmarkApi.Core` (net10.0, runtime-free — no ASP.NET Core reference):
  `Config` (settings + versions), `Errors` (+ `ErrorMap`), `Uuid/SyncId`,
  `Routing/ApiVersioning`, `Text/HtmlSanitizer`, `Time/SyncTime`, `Stores`
  (contracts, incl. `IHandoffStore`), `Content/BlobMeta`, `Logic` (rules;
  `HandoffLogic` + `HandoffRules` + `HandoffRequests`), `Requests` (body validation),
  `Shaping/ResponseShapes` (legacy freeze), `Logging` (levels, gate, sanitizer,
  rotating file sink).
- `tests/KeepmarkApi.Tests` (xUnit) — in-memory fakes, full rule matrix.
- `scripts/` — `e2e-v1.sh`, `e2e-v12.sh`, `e2e-handoff.sh` (curl contract checks),
  `mongo-backup.sh`.
- `mongo-init/01-create-user.sh` — least-privilege DB user on first init.

## API contracts

Negotiation via the `Accept-Version` header (missing → `1.1.13`, the last legacy
version — never the extended contract).
Error shape is always `{code, message}` with the Node status codes.

| Call | v1.1 | v1.2 (`^1.2.0`) |
|---|---|---|
| `GET /info` | `{location, maxSyncSize, message, status, version}` | + `capabilities {revision, conditionalGet, delete, syncExpiryDays, handoff?}` |
| `POST /bookmarks` | `~1.0.0`: `{bookmarks}` · `^1.1.3`: `{version}` | same, + `meta` in response |
| `GET /bookmarks/:id` | `{bookmarks, version, lastUpdated}` | + `meta`; honors `If-None-Match` → `304` (ignored outside v1.2) |
| `PUT /bookmarks/:id` | v1: blind write · v2: `lastUpdated` base check → `409` | + `baseRevision` (atomic CAS on revision, wins over timestamp) |
| `GET /:id/lastUpdated`, `GET /:id/version` | as Node | unchanged |
| `HEAD /bookmarks/:id` | `404` | `ETag`, `Last-Modified`, `X-Sync-Revision`, `X-Sync-Size` |
| `DELETE /bookmarks/:id` | `404` | `200`, sync removed (its handoffs too) |
| `POST /bookmarks/:id/handoffs` | `404` | offer a handoff voucher → `{expiresAt, codeRequired}` |
| `DELETE /bookmarks/:id/handoffs[/:handoffId]` | `404` | revoke one (`{}`) or all (`{deleted}`) |
| `POST /handoffs/:handoffId/redeem` | `404` | single use → `{payload}` |
| `GET /` | landing page (logo, live status, credits) | same |

`meta = {revision, hash, size, createdAt}`. `revision` starts at 1 and bumps on
**every** write under any contract; `hash` = SHA-256 of the ciphertext (opaque
to the server); old syncs report `revision: 0` with no hash until their next
write (no backfill, by design). Metadata is valid only while `metaStamp`
(the `lastUpdated` of this server's last write) equals `lastUpdated`: a write
by another server on the same database (Node during migration or rollback)
moves `lastUpdated` only, so that sync is served as `revision: 0`, no hash,
until this server writes it again (`BookmarkMeta`). Startup stamps syncs
written before `metaStamp` existed (hash checked against the content). The server reports `1.2.0` in `/info.version`;
legacy clients only enforce the minimum (`1.1.9`), so nothing breaks.

### Sync model and guarantees

- Whole-blob optimistic concurrency. v1 `PUT` has no base check (silent
  last-writer-wins, Node quirk, preserved). v2 checks are **atomic**
  (`findOneAndUpdate` filtered on `_id` + base): concurrent same-base pushes
  resolve to exactly one `200` + one `409` — verified live (`[200,409]` vs
  Node's `[200,200]`).
- Timestamps are millisecond-precision (`toISOString` format). The server
  truncates writes to ms and compares instants, not strings, so equivalent
  spellings (`.87` vs `.870`) agree; unparseable bases conflict.
- `GET` (all forms) refreshes `lastAccessed` (source of the optional
  `SyncExpiryDays` TTL). Missing sync →
  `401 SyncNotFoundException` (Node convention, kept). Malformed ID → `401
  InvalidSyncIdException`.
- `baseRevision: 0` matches any legacy sync (no `revision` field, as written by
  Node, or stale metadata); `baseRevision: N` matches only a current revision N.
  Both are a single atomic filter.
- The server never sees plaintext and cannot merge: conflict resolution is
  always client-side (pull, merge locally, push with fresh base).

### Handoff vouchers

A one-time, short-lived way to hand a sync to another device without a
lasting credential in chats or clipboards (the v1 shared link
`keepmark://sync?v=1&…&k=` carries the derived key itself). The server stores
only ciphertext it cannot open; the secret travels in the link.

**Client protocol** (all HKDF are HKDF-SHA256, empty salt, 32-byte output,
`info` as UTF-8; base64url = unpadded, URL-safe alphabet; base64 = standard
alphabet with padding):

1. Pick random 32 bytes `V` (CSPRNG). Optional 6-digit code `c` (ASCII digits,
   shown apart from the link, e.g. said aloud). `ikm = V` without a code,
   `V ‖ UTF-8(c)` with one.
2. `handoffId = base64url(HKDF(V, info "keepmark-handoff-id"))` — never
   depends on the code, so every wrong code hits the same voucher's counter.
3. `encKey = HKDF(ikm, "keepmark-handoff-enc")`;
   with a code, `auth = base64url(HKDF(ikm, "keepmark-handoff-auth"))` and
   `authHash = hex(SHA-256(raw auth bytes))`, lowercase.
4. `payload = base64url(nonce12 ‖ AES-256-GCM(encKey, plaintext, aad) ‖ tag16)`,
   fresh random 12-byte nonce, 16-byte tag. `plaintext` = UTF-8 JSON
   `{"v":1,"s":serviceUrl,"id":syncId,"k":derivedKey,"l":label?}`: `s` the
   service URL (the same string the link carries, before percent-encoding),
   `id` the sync ID, `k` the 32-byte derived key in base64 (as in the format-2
   QR), `l` an optional display label. `aad = UTF-8("keepmark-handoff-v1|" +
   handoffId + "|" + s)`, so a payload replayed under another service or ID
   does not decrypt.
5. `POST /bookmarks/:id/handoffs {handoffId, payload, ttlSeconds?, authHash?}`,
   then share `keepmark://sync?v=2&s=<EscapeDataString(s)>&t=<base64url V>`
   plus `&c=1` when a code is needed.
6. The receiver parses the link (decoding `s`), recomputes `handoffId`; with
   `c=1` it asks the code **before** calling the server and sends `auth`,
   without `c=1` it sends no `auth` (an `auth` on a voucher without code is a
   `404` and leaves the voucher alive). Then
   `POST /handoffs/:handoffId/redeem {auth?}` (body may be empty), decrypts
   with the same `aad`, checks that the payload's `s` equals the link's, then
   connects with `id` + `k` as with a v1 link.

Client handling of the answers:

- Redeem `200` consumes the voucher: there is no second chance if the
  response is lost (timeout, crash before saving `k`); the sender makes a new
  voucher. Clients must not retry a redeem blindly after a transport error.
- Redeem `403` (`X-Handoff-Attempts-Left`, readable cross-origin): ask the
  code again; `0` means the voucher was deleted. A concurrent miss on the last
  attempt may see `404` instead.
- Redeem `404 HandoffNotFoundException`: used, expired, revoked, locked or
  never there — show one "link no longer valid" message. `404
  NotImplementedException` means the service has no handoffs (legacy contract
  or `Handoff.Enabled = false`).
- Create `409` on a retry after a lost response means the first attempt
  probably landed; to be sure, revoke it and create a fresh one (new `V`).

Reference vector (`HandoffTests.ClientVector_…`, `scripts/e2e-handoff.sh`):
`V` = bytes `00..1f` (`t=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8`), code
`123456` → `handoffId tGggaQeJDZf0F3QGzcz8iro8a28lqeDJlyvuhXEP6ys`,
`encKey 1030d5c1…64f505fe` (no code: `4b96080c…f0c9c692`),
`auth 5MgSvJvzkiItQgb54bdjmJXprBtSWLThiXDGISEiBRc`,
`authHash f00e72cc…198eacdc`. Payload vector: `s = https://sync.example.com/api`,
nonce bytes `a0..ab`, plaintext with `id 0123456789abcdef0123456789abcdef`,
`k` = base64 of bytes `00..1f`, `l "Laptop"` → a 174-byte payload starting
`oKGio6SlpqeoqaqrpzCW`, link
`keepmark://sync?v=2&s=https%3A%2F%2Fsync.example.com%2Fapi&t=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8&c=1`
(full values in the test).

**Server rules** (`HandoffLogic`, extended contract only):

- Create: the sync must exist (`401` otherwise; read-only, no `lastAccessed`
  touch); `ttlSeconds` default `Handoff.DefaultTtlSeconds` (600), range
  60–`MaxTtlSeconds` (3600) else `400 InvalidHandoffRequestException`; payload
  29–`MaxPayloadBytes` (4096) decoded bytes; at most `MaxActivePerSync` (5) live
  vouchers per sync → `406 HandoffLimitExceededException` (soft cap: concurrent
  creates may overshoot by those in flight); same ID twice → `409 HandoffExistsException`
  (also while an expired one waits for the TTL sweep).
- Stored as `_id = hex(SHA-256(handoffId bytes))`, so a database dump holds no
  redeemable ID; logs show only that key truncated (path segments starting
  with 43 base64url characters are redacted too, padded or encoded forms included).
- Redeem is a single atomic `findOneAndDelete` on a live voucher (not expired,
  attempts below `MaxAttempts`, matching `authHash`). A voucher whose sync was
  deleted meanwhile is dropped and answers `404`.
- Code-protected: a wrong **or missing** `auth` is one atomic `$inc` of
  `attempts` → `403 HandoffAuthFailedException` with
  `X-Handoff-Attempts-Left`; at `0` the voucher is deleted. An `auth` sent to a
  voucher without code is a plain `404` (voucher kept). A malformed `auth` or
  a non-object body is `400` and counts no attempt.
- Unknown, malformed, expired, redeemed, revoked and locked vouchers all
  answer `404 HandoffNotFoundException`.
- Revoke: `DELETE /bookmarks/:id/handoffs/:handoffId` (`404` when it is not
  that sync's or no longer live) or all with `DELETE /bookmarks/:id/handoffs`
  (`deleted` counts every stored voucher, expired ones not yet swept included);
  `DELETE /bookmarks/:id` drops the sync's vouchers too. Expired vouchers are
  swept by the `handoffs.expiresAt` TTL index; reads never rely on the sweep.
- `Handoff.Enabled = false`: routes answer the `404` catch-all (checked before
  the sync ID) and `capabilities.handoff` is absent. Clients must check it
  before offering a v2 link.

### Client multi-sync and recovery boundaries

Keepmark clients can save several sync identities (`service URL + sync ID`),
with one active tree per installation. This registry and its labels, wrapped
keys, active selection and safety backups stay on the client; there is no new
multi-sync endpoint, server-side registry, cross-sync transaction or merge.

Before adopting another saved sync, clients save the outgoing one and refuse
activation on conflict or failed save. Android holds its engine gate through
save, live-tree capture and replacement; failed remote adoption restores dirty
state with mirror metadata. The browser binds server deletion and duplicate
cleanup to the identity the user reviewed and rejects stale requests. These are
client guarantees, not additional HTTP preconditions: v1.2 DELETE remains the
existing bearer-ID operation. Keep full sync IDs out of logs.

A normal linked-to-linked switch creates no switch backup. Clients snapshot
explicit destructive replacements and ordinary sync changes affecting more than
10 items; these local backups do not replace operator Mongo backups. A service
expiry or DELETE is reported to clients as the existing `401 SyncNotFoundException`.
The browser's deliberate server delete keeps no recovery copy; Android can keep
an encrypted local copy when the user unlinks a sync removed by the service.

## Configuration

`src/KeepmarkApi/appsettings.json` mirrors `api/config/settings.default.json`
key-for-key. Precedence: `appsettings.json` ← `appsettings.Local.json`
(hot-reloads `Log.Stdout.Level` only — other keys apply at startup) ←
environment (`__` nests, e.g. `Db__Host=mongo`, `Log__Stdout__Level=debug`).
Empty `Db.Username/Password` fall back to `XBROWSERSYNC_DB_USER` /
`XBROWSERSYNC_DB_PWD`. Never put secrets in `appsettings.Local.json`: it is a
tracked `{}` placeholder — credentials belong in `.env` (chmod 600).

| Key | Default | Notes |
|---|---|---|
| `AllowedOrigins` | `[]` (all) | exact strings only (no `RegExp`) |
| `DailyNewSyncsLimit` | `3` | per IP/day, `0` disables |
| `Handoff.*` | on, `600`/`3600` s, `5`, `3`, `4096` | `Enabled`, `DefaultTtlSeconds`, `MaxTtlSeconds` (60–86400), `MaxActivePerSync` (1–100), `MaxAttempts` (1–10), `MaxPayloadBytes` (256–65536); out of range → exit 1 |
| `Db.*` | `127.0.0.1:27017/xbrowsersync`, `authSource=admin` | `UseSrv` for `mongodb+srv://` |
| `Location` | `""` | ISO country code, uppercased in `/info` |
| `Log.Stdout.Level` / `Log.File.*` | `info` / file on | `trace/debug/info/warn/error/fatal` |
| `MaxSyncs` / `MaxSyncSize` | `5242` / `1048576` | `0` = unlimited syncs / 1 MB body cap (official-service parity) |
| `Server.Host/Port/RelativePath` | `127.0.0.1:8080/` | Kestrel binds `AnyIP:Port` |
| `Server.BehindProxy` | `false` | trust `X-Forwarded-For` **only** behind a proxy |
| `Server.Https.*` | disabled | direct HTTPS + HSTS; else terminate at a proxy |
| `Status.*` | online, new syncs ok | `message` supports markdown, scripts stripped |
| `SyncExpiryDays` | `0` (never) | delete syncs not accessed for N days: startup creates/updates/drops the `bookmarks.lastAccessed` TTL index (adopts the manual Node one; `0` drops a TTL) |
| `Throttle.*` | `1000` / 5 min | per IP, `0` disables, `Retry-After` on 429 |

## Run

```sh
# Native (needs the ASP.NET Core runtime + MongoDB):
dotnet run --project src/KeepmarkApi
# Self-contained:
dotnet publish src/KeepmarkApi -r linux-x64 --self-contained
```

MongoDB needs the `xbrowsersyncdb` user (`readWrite` on the app DB);
indexes are auto-created at startup. Native DB user setup:

```sh
mongosh --eval "db.getSiblingDB('admin').createUser({user:'xbrowsersyncdb',pwd:'<pwd>',roles:[{role:'readWrite',db:'xbrowsersync'},{role:'readWrite',db:'xbrowsersynctest'}]})"
```

## Docker

```sh
cp .env.example .env   # set real passwords (chmod 600 .env), set API_PORT if 8080 is taken
# One-time: the backup volume starts root-owned, mongo (uid 999) must write it:
docker run --rm -v keepmarkapi_mongo-dumps:/data alpine chown 999:999 /data
docker compose up -d           # pulls keepmark/keepmark-api:<version> from Docker Hub
docker compose up -d --build   # or: build from this checkout (same tag)
curl localhost:${API_PORT:-8080}/info
docker compose pull && docker compose up -d   # upgrade: no data migration
```

`HANDOFF_ENABLED` (`.env`, default `true`) maps to `Handoff__Enabled`; the
other `Handoff.*` limits are in [Configuration](#configuration). The
`handoffs` collection and its TTL index are created at startup.

The image creates `/app/logs` owned by `app` and sets
`Log__File__Path=/app/logs/api.log`, so a fresh `api-logs` volume is writable
without a manual `chown` (volumes created by images before this change need
`docker run --rm -v keepmarkapi_api-logs:/data alpine chown 1654:1654 /data`).

### Publishing the image

Docker Hub repository: `keepmark/keepmark-api`. The page text lives in
[`dockerhub.md`](dockerhub.md) (short description in its header comment):
paste it into Docker Hub > Overview after every change.

1. Bump `<Version>` in `src/KeepmarkApi/KeepmarkApi.csproj`, then update the
   tag everywhere it is pinned: `docker-compose.yml`, `README.md`,
   `docs/migration.md`, `docs/dockerhub.md` (`grep -rn "keepmark-api:"`).
2. Build and smoke-test. `/info` reports the **protocol** version
   (`XbsVersions.ApiVersion`, still `1.2.0`), not the image version: bump it only
   when the contract changes. Check the image label instead:

   ```sh
   V=1.2.2
   docker build --pull -t keepmark/keepmark-api:$V -t keepmark/keepmark-api:latest \
     --label org.opencontainers.image.version=$V \
     --label org.opencontainers.image.revision=$(git rev-parse --short HEAD) .
   ```

3. Push both tags (`docker login -u keepmark` with a Read & Write token):
   `docker push keepmark/keepmark-api:$V && docker push keepmark/keepmark-api:latest`.

Health: API `HEALTHCHECK` hits `/info`, mongo pings itself; the API waits for
a healthy mongo (`depends_on: service_healthy`). Container stdout is capped
(`max-size 10m`, 3 files per service).

Notes: the API listens on 8080 in-container (mapped via `API_PORT`, default
`8080` — here `8090` to avoid a host clash). Home-directory encryption on some
hosts breaks container **writes** on bind mounts, hence named volumes for logs
and dumps. `appsettings.Local.json` is mounted for hot edits (log level). Optional
inactive-sync expiry: `SYNC_EXPIRY_DAYS` (see
[Inactive sync expiry](#inactive-sync-expiry)).

## Logging & verbosity

Levels mirror bunyan. `info` (default): request summaries, creations, refusals,
conflicts, 5xx. `debug`/`trace`: every decision with values, per-request
details (IP, version header, byte sizes), per-Mongo-op timings, settings dump.
Bodies, keys and full sync IDs are never logged (IDs truncated `ab12…ef`; DB
password excluded from the dump). Console lines (what `docker compose logs`
shows) carry UTC timestamps and are single-line; ASP.NET pipeline chatter is
capped at `warn` so app lines stay visible. Refusals state the cause with
values (e.g. `daily new-sync limit exceeded (ip=… limit=3/day)`).

Change statically (`Log__Stdout__Level=debug` / `LOG_LEVEL` in Docker) or **on
the fly**: edit the watched `appsettings.Local.json`
(`{"Log":{"Stdout":{"Level":"trace"}}}`) — applies in seconds, the change is
logged. Only the log level is hot; throttle and the rest need a restart.

## Operations

### File logs

`log.file` settings honored: path, level, `rotationPeriod` (`1d`, `12h`,
`hourly`…, Node format), `rotatedFilesToKeep` (`api.log` → `.1` → `.2`…).
In Docker: `/app/logs/api.log` (`api-logs` volume); read with
`docker compose exec api cat /app/logs/api.log`. Unwritable path → sink
disables itself with a warning.

### Mongo backup

```sh
./scripts/mongo-backup.sh   # mongodump of xbrowsersync into mongo-dumps, keeps 7
```

Cron: `0 3 * * * cd /path/to/KeepmarkApi && ./scripts/mongo-backup.sh`.
List: `docker compose exec mongo ls /dump`.
Fetch: `docker compose cp mongo:/dump/<stamp> ./restores/`.
Restore (indexes are recreated by the API at startup):

```sh
docker compose exec -T mongo sh -c 'mongorestore -u "$MONGO_INITDB_ROOT_USERNAME" -p "$MONGO_INITDB_ROOT_PASSWORD" --authenticationDatabase admin --drop --db xbrowsersync /dump/<stamp>/xbrowsersync'
```

Set `INCLUDE_TEST_DB=1` to also dump `xbrowsersynctest` (skipped by default).
DB passwords apply at **first init only** (`mongo-init/` runs on empty volumes):
rotating them later needs `db.updateUser()` in mongosh, then a restart.

### TLS

1. **Proxy (recommended):** terminate at Caddy/nginx/Traefik, set
   `Server__BehindProxy=true` so IPs are real. HSTS is the proxy's job.
2. **Direct:** mount cert+key, set `Server__Https__*`; the API emits HSTS itself.

### Inactive sync expiry

Off by default (`SyncExpiryDays: 0`): syncs are kept forever, as on a Node
service without the optional index. Set `SyncExpiryDays` (`SYNC_EXPIRY_DAYS`
in Docker) to delete syncs nobody has read or written for N days; `21`
matches the 3 weeks suggested in `api/README.md`. Mongo's TTL monitor does the
deleting (about once a minute), on the `bookmarks.lastAccessed` index.

Every startup converges that index to the setting:

| Index found | `SyncExpiryDays > 0` | `SyncExpiryDays = 0` |
|---|---|---|
| none | create TTL | nothing |
| TTL, same seconds (e.g. the manual Node one with `21`) | keep | drop (warning logged) |
| TTL, other seconds | drop + recreate | drop (warning logged) |
| plain, no TTL | drop + recreate as TTL | keep (not ours) |

Changes are drop + create (the `readWrite` DB user cannot `collMod`); nothing
expires in between. Out of range (`< 0` or above the int32-seconds cap) →
exit 1. Reads that refresh `lastAccessed`: create, every `GET` (full,
`/lastUpdated`, `/version`) and every write. `HEAD` and `304` conditional GETs
do **not** (REQ-H1); Keepmark clients also call `/lastUpdated` on each poll, so
an active sync never expires. Expired syncs return `401 SyncNotFoundException`
(same as a deleted one). v1.2 clients read the value from
`/info` → `capabilities.syncExpiryDays` (`0` = never) to warn their users.

### Rate limits

Per-IP fixed window, `429 {code:RequestThrottledException}` + `Retry-After`
seconds. Tune `throttle.*`; `0` disables (restart to apply).

## Testing

```sh
dotnet test                                # 228 xUnit, no infra
BASE=http://localhost:8090 ./scripts/e2e-v1.sh    # 26 contract checks, live
BASE=http://localhost:8090 ./scripts/e2e-v12.sh   # 20 v1.2 checks, live
BASE=http://localhost:8090 ./scripts/e2e-handoff.sh  # 26 handoff checks, live
```

`Core` is runtime-free, so the whole rule matrix (quotas, limits, CAS win/lose,
revision lifecycle, legacy shape freeze, levels, redaction, handoff
create/redeem/strike/revoke + client vector) runs against
in-memory fakes. Live-only: real-concurrency races and HTTP middleware — covered
by the scripts plus the chaos harness (`rev-race` → `[200,409]`).

Verified compat matrix:

| | Node 1.1.13 server | KeepmarkApi 1.2.0 |
|---|---|---|
| v1.1 contract (24) | 24/24 | 24/24 |
| .NET client live (6) | 6/6 (legacy fallback) | 6/6 (v1.2 negotiated) |
| v1.2 contract (20) | n/a | 20/20 |
| same-base race | `[200,200]` (upstream bug) | `[200,409]` |

## Security & anonymity notes

- Sync IDs are bearer tokens: truncated in logs, never in error details beyond
  the code/message contract.
- No auth by design (capability URLs); brute force is infeasible (122-bit IDs)
  but IDs must stay secret — URLs leak into proxies/history.
- Passphrase strength is entirely client-side; the server cannot help and
  must stay zero-knowledge (no verifiers stored).
- `OriginNotPermitted` (500) only when `AllowedOrigins` is non-empty and the
  `Origin` mismatches; CORS `AllowAny*` when empty (Node parity).
- Dependencies: `MongoDB.Driver` only (+ test SDK). No Node, no Mongoose.

## Known limitations (deliberate)

- `AllowedOrigins`: exact strings only (Node also accepts `RegExp`).
- `Location` validated via `RegionInfo`, not `country-list`.
- v1 `PUT` has no conflict detection (upstream quirk, frozen).
- No per-sync quota accounting beyond the global body cap.

## License and notices

License, third-party notices and disclaimer: see the [README](../README.md#license).
