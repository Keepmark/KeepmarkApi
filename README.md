<p align="center">
  <img src="docs/img/keepmark.png" width="128" height="128" alt="Keepmark" />
</p>

<h1 align="center">Keepmark Server</h1>

<p align="center">
  <b>The sync service behind Keepmark: zero-knowledge storage, atomic writes, revisions.</b><br />
  Self-host it in one Compose file; existing xBrowserSync apps keep working.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512bd4" alt=".NET 10" />
  <img src="https://img.shields.io/badge/MongoDB-7-47a248" alt="MongoDB" />
  <img src="https://img.shields.io/badge/xBrowserSync%20API-1.1.13%20%2B%201.2-243878" alt="xBrowserSync API 1.1.13 + 1.2" />
  <img src="https://img.shields.io/badge/license-AGPL--3.0--only-4a5170" alt="AGPL-3.0-only" />
  <a href="https://hub.docker.com/r/keepmark/keepmark-api"><img src="https://img.shields.io/badge/Docker%20Hub-keepmark%2Fkeepmark--api-1d63ed?logo=docker&logoColor=white" alt="Docker Hub: keepmark/keepmark-api" /></a>
</p>

<p align="center">
  <img src="docs/img/ecosystem.png" alt="Keepmark in a browser and on Android: the same encrypted bookmarks everywhere" />
</p>

---

Keepmark Server stores the encrypted bookmark syncs of Keepmark for browsers
and Keepmark for Android. It never sees plaintext: clients encrypt before
upload, the server stores ciphertext only. Each of a user's syncs (work,
home, family…) is an independent encrypted collection, and every write is an
atomic compare-and-swap, so two devices can never silently overwrite each
other.

It also speaks the exact xBrowserSync API v1.1.13 contract, so it can replace
an existing xBrowserSync service with no user migration, and adds an opt-in
v1.2 contract (revisions, cheap change checks, deletion) that Keepmark clients
use automatically.

## Why run it

- **Nothing changes for your users.** Same endpoints, same error codes, same
  MongoDB layout, byte-identical v1.1 responses. No user migration, ever.
- **No silent overwrites.** Every conditional write is an atomic
  compare-and-swap. Two clients pushing on the same base get one `200` and
  one `409`, where the original service returns `200` twice and silently
  loses one sync.
- **Easy to operate.** Docker Compose with API, MongoDB and rolling backups.
  Healthchecks, auto-created indexes, rotating file logs and log verbosity
  you can change on the fly, without a restart.
- **Built to be public.** Per-IP throttling with `Retry-After`, a daily
  new-sync quota, an origin allow-list, security headers, sync IDs
  truncated in every log line, and optional deletion of syncs left unused
  for N days (`SyncExpiryDays`).
- **Small and auditable.** One runtime dependency (`MongoDB.Driver`), about
  2k lines of logic, 228 unit tests plus live contract scripts.

## What v1.2 adds

Clients opt in with `Accept-Version: ^1.2.0`; everyone else gets v1.1.

- **Revisions** on every sync (`revision`, `hash`, `size`, `createdAt`) and
  revision-based conflict detection.
- **Cheap "anything new?" checks:** `HEAD` and conditional `GET` with `304`.
- **Delete a sync** from the server (`DELETE`).
- **One-time handoffs:** a device can leave an end-to-end encrypted,
  single-use voucher (10 minutes by default, optional 6-digit code) so another
  device joins the sync from a link that stops working once used.
- **Capabilities** advertised in `/info`, so clients pick features safely,
  including how many days an unused sync is kept (`syncExpiryDays`, `0` = forever).

Keepmark for browsers and Keepmark for Android use supported v1.2 features
automatically when advertised. Server deletion is currently exposed by the
browser manager, on the active sync's row.

Several saved syncs are a client feature: each remains an independent encrypted
collection, identified by its service URL and sync ID. Switching devices or
activating a different saved sync needs no server migration. Clients save the
outgoing sync first, block a switch on conflict or failed save, and keep safety
backups locally; the service neither merges collections nor stores those backups.
Browser sync is automatic; Android syncs while visible, with **Sync now** on both.

## Quick start

The image is published on Docker Hub as
**[`keepmark/keepmark-api`](https://hub.docker.com/r/keepmark/keepmark-api)**
(`1.2.2`, `latest`). The bundled Compose stack runs it with MongoDB 7:

```sh
git clone https://github.com/Keepmark/KeepmarkApi.git keepmark-server && cd keepmark-server
cp .env.example .env && chmod 600 .env   # set the four passwords
docker compose up -d                     # pulls the image; --build builds from source
curl localhost:8080/info
```

Expected: `{"location":"","maxSyncSize":1048576,"message":"Welcome to my Keepmark service!","status":1,"version":"1.2.0"}`.
Then set your server URL in the xBrowserSync or Keepmark app.

No clone needed: the [Docker Hub page](https://hub.docker.com/r/keepmark/keepmark-api)
has a self-contained `docker-compose.yml` and a `docker run` against an
existing MongoDB. The [developer guide](docs/DEVELOPMENT.md#docker) covers
TLS, backups and log levels.

## Configuration

### Docker Compose (`.env`)

Set these in `.env` (copied from `.env.example`) before `docker compose up`.

| Variable | Default | What it does |
|---|---|---|
| `MONGO_ROOT_USER` / `MONGO_ROOT_PASSWORD` | — (required) | MongoDB admin account, created on the first start only |
| `XBROWSERSYNC_DB_USER` / `XBROWSERSYNC_DB_PWD` | — (required) | Least-privilege account the API uses to connect |
| `API_PORT` | `8080` | Host port the API is published on |
| `LOG_LEVEL` | `info` | `trace`, `debug`, `info`, `warn`, `error` or `fatal` |
| `DAILY_NEW_SYNCS_LIMIT` | `3` | New syncs allowed per IP per UTC day, `0` = no limit |
| `SYNC_EXPIRY_DAYS` | `0` | Delete syncs not read or written for this many days, `0` = never |
| `HANDOFF_ENABLED` | `true` | One-time handoff links for Keepmark clients, `false` = off |

### Every setting

All settings live in `src/KeepmarkApi/appsettings.json`, with the same names
as the xBrowserSync `settings.json`. Override any of them with an environment
variable, using `__` for nested keys (`Status__Message`, `Throttle__MaxRequests`),
either in the `environment:` block of `docker-compose.yml` or in your shell.

| Setting | Default | What it does |
|---|---|---|
| `AllowedOrigins` | `[]` | Allowed `Origin` values (exact strings), empty = any; as env: `AllowedOrigins__0`, `AllowedOrigins__1`, … |
| `DailyNewSyncsLimit` | `3` | New syncs per IP per UTC day, `0` = no limit |
| `Db__Host` / `Db__Port` / `Db__Name` | `127.0.0.1` / `27017` / `xbrowsersync` | MongoDB location (`mongo` in Docker) |
| `Db__Username` / `Db__Password` | empty | Empty = use `XBROWSERSYNC_DB_USER` / `XBROWSERSYNC_DB_PWD` |
| `Db__AuthSource` | `admin` | Database that holds the user |
| `Db__ConnTimeout` | `30000` | Connection timeout, ms |
| `Db__UseSrv` / `Db__Ssl` | `false` | `mongodb+srv://` URL / TLS to MongoDB |
| `Handoff__Enabled` | `true` | One-time encrypted handoffs (v1.2); `false` hides them from `/info` and their routes answer `404` |
| `Handoff__DefaultTtlSeconds` / `Handoff__MaxTtlSeconds` | `600` / `3600` | Voucher lifetime when the client sends none / the most it may ask (60–86400) |
| `Handoff__MaxActivePerSync` | `5` | Live vouchers per sync (1–100) |
| `Handoff__MaxAttempts` | `3` | Wrong codes before a code-protected voucher is deleted (1–10) |
| `Handoff__MaxPayloadBytes` | `4096` | Max encrypted voucher payload (256–65536) |
| `Location` | empty | Two-letter country code shown in `/info` |
| `Log__Stdout__Enabled` / `Log__Stdout__Level` | `true` / `info` | Console log |
| `Log__File__Enabled` / `Log__File__Level` | `true` / `info` | File log |
| `Log__File__Path` | `/var/log/xBrowserSync/api.log` | Log file (`/app/logs/api.log` in Docker) |
| `Log__File__RotationPeriod` / `Log__File__RotatedFilesToKeep` | `1d` / `5` | Log rotation |
| `MaxSyncs` | `5242` | Total syncs before new ones are refused, `0` = unlimited |
| `MaxSyncSize` | `1048576` | Max sync size in bytes (1 MB) |
| `Server__Port` | `8080` | Listening port (all interfaces) |
| `Server__RelativePath` | `/` | Base path when served under a sub-path (e.g. `/api`) |
| `Server__Host` | `127.0.0.1` | Informational only, not a bind address: restrict exposure with a firewall or proxy |
| `Server__BehindProxy` | `false` | Trust `X-Forwarded-For`; enable **only** behind your own proxy |
| `Server__Https__Enabled` / `CertPath` / `KeyPath` | `false` | Serve HTTPS directly with PEM cert and key |
| `Status__Online` | `true` | `false` = service reported offline, requests refused |
| `Status__AllowNewSyncs` | `true` | `false` = existing syncs work, new ones refused |
| `Status__Message` | empty | Message shown to users in `/info` (markdown) |
| `SyncExpiryDays` | `0` | Delete syncs not read or written for N days, `0` = never ([details](docs/DEVELOPMENT.md#inactive-sync-expiry)) |
| `Throttle__MaxRequests` / `Throttle__TimeWindow` | `1000` / `300000` | Requests per IP per window (ms), `0` = off |

Only the log level changes without a restart (edit `appsettings.Local.json`);
everything else applies at startup.

## Upgrading

From any earlier Keepmark API image (or 1.2.x to 1.2.2):

```sh
docker compose pull && docker compose up -d
```

No data migration: the existing `bookmarks` and `newsynclogs` stay as they are.
1.2.1 added one-time handoffs (1.2.2 updates the .NET runtime and MongoDB driver); at startup it creates the `handoffs` collection
with its `expiresAt` TTL index, which sweeps expired vouchers. Check that they
are on (absent when `Handoff__Enabled=false`):

```sh
curl -s -H 'Accept-Version: 1.2.0' localhost:8080/info
# ... "capabilities":{ ..., "handoff":{"defaultTtlSeconds":600,"maxTtlSeconds":3600,...} }
```

`/info` keeps reporting `"version":"1.2.0"`: that is the API contract version
clients negotiate, not the image tag. Out-of-range `Handoff__*` values stop the
container at startup with the reason in `docker logs`.

## Already running xBrowserSync?

Switching takes about ten minutes with no data conversion: Keepmark Server
uses your xBrowserSync MongoDB database as it is, your users change nothing,
and going back means starting Node again. In short:

```sh
docker pull keepmark/keepmark-api:1.2.2
sudo systemctl stop xbrowsersync
docker run -d --name keepmark-server --restart unless-stopped --network host \
  -e Db__Host=127.0.0.1 -e XBROWSERSYNC_DB_USER=xbrowsersyncdb \
  -e XBROWSERSYNC_DB_PWD='your-db-password' -e Log__File__Enabled=false \
  keepmark/keepmark-api:1.2.2
```

Read the **[migration guide](docs/migration.md)** before switching: backup,
settings mapping, the optional sync expiry, checks and rollback.

## The Keepmark family

| | |
|---|---|
| **Keepmark Server** | This service (ASP.NET Core on .NET 10, MongoDB) |
| **Keepmark for browsers** | Extension for Firefox and Chromium-based browsers (Chrome, Edge, Brave), with QR linking to the phone: [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/keepmark/), [Chrome Web Store](https://chromewebstore.google.com/detail/jaaekkbgpeiikepahjelfbkfgpjphbhb), [latest release](https://github.com/Keepmark/KeepmarkApp/releases/latest) |
| **Keepmark for Android** | Android 10+ app with search, share-to-Keepmark and app lock, linking to the browser by QR: [Google Play](https://play.google.com/store/apps/details?id=com.keepmark.mobile), [latest release](https://github.com/Keepmark/KeepmarkMobile/releases/latest) |

Project home: <https://github.com/Keepmark>.

## Documentation

- [Docker Hub page](https://hub.docker.com/r/keepmark/keepmark-api): image tags,
  standalone Compose file, `docker run`, every environment variable.
- [Migration guide](docs/migration.md): move from xBrowserSync API, step by step.
- [Operator guide](docs/operators.md): why switch, FAQ.
- [Developer and operations guide](docs/DEVELOPMENT.md): layout, API
  contracts, configuration, Docker, logging, backups, testing, security notes.
- [Verification spec](docs/verification-spec.md): behavioural requirements
  for code review.
- [Contributing](CONTRIBUTING.md).

## Feedback

Questions, bug reports and ideas: [open an issue](../../issues).

## License

Copyright (C) 2026 Yari Melzani. Free software: you can redistribute it
and/or modify it under the terms of the **GNU Affero General Public License,
version 3 only** (AGPL-3.0-only) — see [`LICENSE.md`](LICENSE.md).
Distributed without any warranty. If you run a modified version as a network
service, you must offer its source code to the users of that service
(AGPL §13).

Contributions require signing the [CLA](CLA.md) — see
[`CONTRIBUTING.md`](CONTRIBUTING.md).

Independent implementation, written from scratch; compatible with the
xBrowserSync protocol. Not affiliated with or endorsed by xBrowserSync.
