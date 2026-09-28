# Join Links — one-time add-device links + QR

## Status: Completed (2026-09-21 — commit 0e1c325)

Replace the "copy / download the one-time config JSON" flow with a **one-time link**: `http(s)://<server-host>:<web-port>/join/<token>` — a unique random token, valid **10 minutes** after creation, **single-use** (the first import consumes it). The server web UI shows the link + a **QR code** (phone camera → profile in two taps); clients import **from the link** instead of from a JSON file. The config JSON format itself is unchanged — only the delivery channel changes.

## Target flows

**Admin (server web UI)**
1. "Add device" → name (+ dns / stealth / server host) → OK.
2. Server mints the client record + a one-time join link. The response no longer carries the config (the private key never reaches the admin UI / clipboard anymore — a hardening vs. today).
3. Modal shows: the link (copy), a QR code of the link, a live "expires in 09:59" countdown, and the one-time/expiry note.

**Phone (primary)**
1. Camera scans the QR → browser opens `…/join/<token>`.
2. Join page: "Open in idnet app" button (fires `idnet://join?url=<…>/join/<token>/config`), plus fallbacks: "Download config (.json)" and "Copy link".
3. Tap → Android intent filter → app fetches `…/join/<token>/config` → profile created → toast, user presses Connect.
4. Token consumed — the link is dead from then on (also dead after 10 min, or if the device is revoked in the meantime).

**Desktop (Linux) / Mac**
- Browser opens the link → same join page → "Open idnet" fires the `idnet://` scheme → the running app instance imports the profile (or a fresh instance imports + auto-connects, like `--config`).
- Headless / service / Docker: `idnet-desktop --config <link>` — `--config` accepts a URL as well as a file; the client fetches the config over HTTP, imports, connects. `curl` + the old file flow keeps working as the offline fallback.

## Design decisions

- **The token IS the credential** — it hands over the device's private key. Protection: 16 random bytes (base64url, 22 chars), 10-min TTL, single-use with atomic redemption, revocation check at redemption, in-memory only (never persisted, never logged), `Cache-Control: no-store`, cap on pending links.
- **Two public endpoints** (no admin token — the token in the URL is the auth):
  - `GET /join/{token}` — small HTML page (buttons + copy). Never contains the config. Viewing it does **not** consume the link.
  - `GET /join/{token}/config` — the full `ClientConfig` JSON, `Content-Disposition: attachment`. **Consumes** the token atomically; `404` if unknown / expired / already used / client revoked.
- **Deep link**: `idnet://join?url=<config-url>` (the page builds it from its own `location.origin`, so reverse-proxied hosts "just work" client-side).
- **Link URL is built server-side** in the `POST …/clients` response: `{request-scheme}://{serverHost}:{web-port}/join/{token}` — same address resolution as the config: the server's auto-detected WAN address (plan auto-server-address: pin → http echo → observed UDP source), request `Host` as last resort; web port = the resolved listen port. So the admin UI just displays `link`.
- **File-based import stays as a fallback** (headless services, the Docker `node` profile, old servers, offline) — the UI makes the link the primary path. `ClientConfig.Parse` is unchanged.
- **QR**: generated client-side in the admin UI by a small embedded JS QR encoder (`static/qr.js`, MIT-licensed, no build step — same convention as the rest of the UI). QR content = the full join URL.
- **No re-issue**: an expired/used link is gone; the admin revokes the device and adds it again (frees the name). Re-minting keys for an existing record is a possible future extension, out of scope.
- **Pending links don't survive a server restart** (in-memory store; a 10-min link doesn't need persistence).

## Changes by component

### 1. Core (`src/IdNet.Core`)

**`JoinLinks.cs` (new)** — `JoinLinkStore`, same lock/atomicity conventions as `ClientStore`:

```csharp
sealed class JoinLinkStore
{
    // pending: token -> (ClientConfig, networkId, clientId, expiresAtUtc)
    (string Token, DateTime ExpiresAtUtc) Create(ClientConfig cfg, TimeSpan ttl);
    // atomic single-use: returns (cfg, null) once; (null, reason) for unknown/expired/used/revoked.
    (ClientConfig? Cfg, string? Error) Redeem(string token, Func<string, string, bool> clientIsUsable);
    void Sweep(); // drop expired (frees the keys from RAM); runs on a 60 s timer + opportunistically
}
```

- Token: `RandomNumberGenerator.GetBytes(16)` → base64url, no padding.
- `clientIsUsable(networkId, clientId)` = "the record exists and is not revoked" (implemented by the web layer over the existing `IClientAdmin.GetClients` — no interface change).
- Cap: reject `Create` with a clear error when pending count ≥ 1000.
- TTL default 10 min, injectable for tests.

**`ClientConfig.cs`** — add:

```csharp
public static async Task<ClientConfig> FetchAsync(string url, TimeSpan? timeout = null, CancellationToken ct = default)
```

- Normalizes a bare join-page link (`/join/<token>` → appends `/config`), GETs it (20 s timeout), maps `404` → "join link is expired, already used, or unknown — generate a new one in the server web ui", other non-200 → readable error, then `Parse(text)`.
- Reused by Desktop, Mac and Android (Core is referenced by all).

**Tests**: `tests/IdNet.Tests/JoinLinkTests.cs` — create/redeem once, double-redeem fails, expiry (short TTL), revoked client rejected, sweep frees entries, cap, token uniqueness. `ClientConfigTests` — `FetchAsync` URL normalization + error mapping (against a local `HttpListener`).

### 2. Server (`src/IdNet.Server`)

**`Web/WebServer.cs`**
- `WebOptions` gains `JoinLinkStore? JoinLinks` + `TimeSpan JoinLinkTtl = 10 min` (null in tests that don't wire it).
- `POST /api/networks/{id}/clients` — still mints via `IClientAdmin.CreateClient`, then `JoinLinks.Create(cfg, ttl)` and responds `201`:

  ```json
  {
    "client": { "clientId": "c-9f2b7c", "name": "office-phone", "networkId": "default" },
    "joinLink": "http://203.0.113.7:8787/join/AbC…",
    "joinExpiresAtUtc": "2026-09-21T03:41:00Z"
  }
  ```

  (The old response — the raw config — is removed; UI and server ship in one binary, so there is no cross-version pairing to support.)
- `GET /join/{token}` (public) — serves embedded `static/join.html` with the token substituted. Page: "Open in idnet app" button (`idnet://join?url=<location.origin + /join/<token>/config>` built in JS), "Download config (.json)" (`<a href="…/config" download>`), "Copy link", one-time/expiry warning. No admin auth, no config content, no-store.
- `GET /join/{token}/config` (public) — `Redeem` with the revocation check; `200` full config JSON + `Cache-Control: no-store` + `Content-Disposition: attachment; filename="idnet-<name>.json"`; `404 { "error": … }` otherwise. Never logged.
- Routes are more specific than the `/{*file}` catch-all, so no static-file changes are needed for routing.

**`Web/static/`** — new `join.html` (flat, like the rest) + `qr.js` (embedded QR encoder, license header kept).

**`Web/static/app.js`** — the Add-device result modal (`showConfig` → `showLink`): link (monospace, selectable), QR on a `<canvas>`, live countdown from `joinExpiresAtUtc` (at zero: "expired — add the device again"), copy/close buttons, the one-time note. The config JSON is no longer displayed anywhere in the admin UI.

**`Program.cs`** — construct the `JoinLinkStore`, pass it into `WebOptions`; keep the startup banner wording.

**Tests**: `WebApiTests` — POST returns link + no `nodeKeyHex`/`pskHex` in the body; `/join/{token}` 200 HTML (contains the token, no key material); `/config` 200 with a valid config; second `/config` 404; expired 404 (short TTL); revoked-before-redeem 404; no admin token required; unknown token 404.

**Docs**: `knowledge-base/web-api-contract.md` — new endpoints, changed POST response, auth note ("join endpoints: the URL token is the credential; Bearer not accepted").

### 3. Desktop (`src/IdNet.Desktop`)

**`Program.cs`**
- `--config VALUE` (and the bare-argument form): `http://`/`https://` prefix → `await ClientConfig.FetchAsync(value)` instead of `LoadFile`; everything downstream is unchanged.
- Bare argument `idnet://…` → **deep-link mode**: parse the `url` query param → fetch → import → auto-connect (same semantics as `--config URL`).

**Single instance (`DesktopApp.cs` + small helper)** — the largest sub-task; needed because the URL-scheme handler spawns a second process:
- On start, try to bind `~/.config/idnet/ctl.sock`. Bound = this process owns the instance.
- Bind fails (another instance runs): if this process carries a URL (deep link / `--config URL`) → send the URL over the socket and exit 0 ("profile import handed to the running instance"); otherwise exit with a clear "idnet-desktop is already running" error (better than today's TUN/port clash).
- The owning process listens: on a URL message → `FetchAsync` + `ImportConfig` + `AppLog` line (visible live in the web UI's log tail over SSE). No auto-connect on a running instance (never yank a live session).
- Socket unlinked on shutdown. Protocol: one UTF-8 line (the URL, ≤ 4 KB).

**`Web/ClientWebServer.cs`** — `POST /api/import-link { "url": "…" }` → `App.ImportFromUrl(url)` → `201 { profile }`, `400` with the fetch error otherwise. Keeps the existing `POST /api/import` (raw JSON) for the paste fallback.

**`DesktopApp.cs`** — `ImportFromUrl` = `FetchAsync` + existing `ImportConfig` (re-import of the same client id still updates in place).

**`Web/static/app.js`** — import modal: primary field "one-time link (…/join/…)" + import button; the existing JSON textarea + file picker demoted under a collapsed "or paste a config JSON" fallback.

**URL-scheme registration (Linux)** — new `scripts/url-scheme.sh`:
- writes `~/.local/share/applications/idnet.desktop` (`Exec=idnet-desktop %u`, `MimeType=x-scheme-handler/idnet;`, `NoDisplay=true`),
- runs `update-desktop-database` + `xdg-mime default idnet.desktop x-scheme-handler/idnet`.
(Also offered as an `install-service-linux.sh desktop --url-scheme` flag — pick one during implementation; script is the smaller change.)

**Tests**: `DesktopWebApiTests` — `/api/import-link` against a local stub HTTP server (valid config → 201 + profile with node key; 404 stub → 400 with the expiry message); `--config` URL/file dispatch covered by the existing pattern.

### 4. Android (`src/IdNet.Droid`)

- **`AndroidManifest.xml`** — intent filter on a dedicated activity: `VIEW` + `BROWSABLE`/`DEFAULT` + `<data android:scheme="idnet" android:host="join"/>`.
- **`JoinActivity.cs` (new)** — minimal (near-transparent) activity: reads `url` from the intent → `ClientConfig.FetchAsync` on a worker thread → imports → toast "Profile 'name' imported — press Connect" → starts `MainActivity` (with the new profile made active). Errors → toast with the reason (expired/used/offline) → back to `MainActivity`.
- **`ProfileImport.cs` (new helper)** — extract the create-profile logic from `ProfileSettingsActivity.ImportFromUri` (unique name, `ProfileStore.Save`, log) so file import and deep-link import share it.
- **Hostname fix at import**: Android connects by IPv4 literal only (`Connect()` does `IPAddress.TryParse(p.Host)`). At import, if `cfg.Server` is not an IP, resolve it (first A record) and store the IP in the profile; on resolution failure, toast "cannot resolve '<host>' — enter the IPv4 address in Settings". (Otherwise a link with a hostname imports a profile that can never connect.)
- **ProfileSettingsActivity** — add a "Paste link" dialog (for copy-paste from a messenger) alongside the existing file picker; file picker stays (fallback: old servers, offline, headless channels).

### 5. Mac (`src/IdNet.Mac`)

- `--config VALUE` accepts a URL (same `FetchAsync` change as Desktop) — covers headless/launchd and manual use.
- The `idnet://` URL scheme needs a `.app` bundle (Info.plist) which `idnet-mac` (plain binary + launchd) does not have → **out of scope**; Mac users use the join page's "Download .json" fallback. Noted in the plan's open questions.

### 6. Docker / scripts

- `compose.yaml` `node` profile: `IDNET_NODE_CONFIG` already feeds `--config` — a URL now works without compose changes (documented in `knowledge-base/containerization.md`).
- `compose.yaml` / `scripts/container.sh` — no changes (the join endpoints are part of `--web`, on by default in the image).

## Security notes (→ `knowledge-base/security-and-limitations.md`)

- The join link is a **bearer credential** (it delivers the device's private key). Mitigations: ≥ 128 bits entropy, single-use (atomic), 10-min TTL, revocation check at redeem, no persistence, no logging, no-store, pending cap.
- **Transport caveat (the big one)**: like the admin UI, the join endpoints are plain HTTP by default. On an exposed server the hand-over is readable by an on-path attacker unless the web UI sits behind TLS (reverse proxy) — document prominently and keep the roadmap item (optional HTTPS for the web UI). The admin UI no longer displaying the key does not change the in-flight exposure of `/config`.
- The key is held in server RAM for at most 10 min per pending link (freed on redeem/sweep/expiry) — vs. leaving the server immediately in the old flow; accepted for the link UX.
- Brute force is infeasible (128-bit tokens); the MVP has no rate limiting (same as the rest of the API).

## Compatibility / migration

- Config JSON format unchanged → existing profiles, `--config FILE`, the Docker flow, and old clients all keep working.
- New client + old server: `…/join/…` → 404 → the mapped "server is older than this client — update it, or import a config file" error.
- No server migration; `clients.json` unchanged.

## Docs

- `README.md` — "Add a client" section rewritten around link + QR; `--config` accepts a URL.
- `knowledge-base/web-api-contract.md` — as above.
- `knowledge-base/desktop-client.md` — link import, deep link, single instance, URL-scheme script.
- `knowledge-base/android-client.md`, `src/IdNet.Droid/README.md` — camera/QR flow.
- `knowledge-base/deploy-run.md` — step "scan the QR / open the link" instead of "scp the config".
- `knowledge-base/containerization.md` — `IDNET_NODE_CONFIG` as a URL.

## Phases (each independently verifiable; `dotnet build -c Release && dotnet test -c Release` after each)

1. **Core**: `JoinLinkStore` + `ClientConfig.FetchAsync` + tests.
2. **Server backend**: endpoints + changed POST response + `Program.cs` wiring + `WebApiTests`.
3. **Server UI**: `join.html` + `qr.js` + link/QR/countdown modal.
4. **Desktop basic**: `--config URL`, `POST /api/import-link`, import modal, tests.
5. **Desktop deep link**: `idnet://` handling + single-instance socket + `url-scheme.sh`.
6. **Android**: intent filter + `JoinActivity` + `ProfileImport` + hostname-at-import + paste-link dialog (manual QA — no test harness).
7. **Mac**: `--config URL`.
8. **Docs**: README + knowledge-base updates; full build + test run.

## Open questions (decisions made for this plan — adjust before implementing)

1. **File/JSON import kept as fallback** (not removed): headless services, the Docker `node` profile and old servers still need it. UI makes the link primary. *(If the intent is to remove it entirely, phases 4/6 shrink but `--config FILE` + `IDNET_NODE_CONFIG` must go with it.)*
2. **Single-use confirmed** ("одноразовая"): first import burns the link, even within 10 minutes.
3. **Auto-connect**: fresh desktop instance from a deep link auto-connects (like `--config`); an already-running instance only imports (no yanking a live session); Android always imports + prompts (VPN consent needs a tap anyway).
4. **Mac URL scheme out of scope** (needs a .app bundle); Mac gets `--config URL` + the download fallback.
