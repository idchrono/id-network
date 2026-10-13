---
type: feature
status: completed
created: 2026-10-08
updated: 2026-10-11
---

# Client Self-Updates via Server Download Endpoint (auto update)

## Status: Completed (2026-10-11 — cc26ad3)

## Summary

Let the server host client artifacts and let clients check for, download, install and — when opted in — automatically apply new versions. Delivery is **hybrid ("variant C")**: files are served over a NEW public HTTP endpoint on their own port (`/downloads`, default 8789), while the version announcement + per-artifact SHA-256 travel through the already-authenticated control channel (an optional field added to `registered`). A client therefore trusts only hashes it received under PSK/node-key authentication: a MITM can swap files on the public endpoint but cannot forge the authenticated answer, so any tamper is caught by the hash check and aborted. The server keeps the last 3 released versions for manual rollback; humans get a browsable download page plus an admin-UI card. Android (APK) support is planned in phase 3.

## Context

- Precedent: this exact feature existed as **in-band** control-channel updates (`UpdateStore`, `UpdateOffer`/`UpdateRequest`/`UpdateData` chunk streaming, `/api/updates`) and was removed wholesale on 2026-09-24 (see [archive/tasks/remove-online-client-updates.md](../archive/tasks/remove-online-client-updates.md)). This plan re-introduces the capability with a different delivery model: no binary over the control channel at all — only a small JSON announcement. `AppVersion.Compare` was deleted in that cleanup and must be re-added (or replaced by stamp comparison).
- Version stamps are already shared infrastructure: `scripts/build.sh` stamps one `InformationalVersion` (`YYYY.MM.DD.HHMMSS`, lexicographically sortable) into every artifact of a release; `AppVersion.Current` reads it back (src/IdNet.Core/AppVersion.cs). The control plane already exchanges versions — clients send `Register.ClientVersion`, servers answer with `Registered.ServerVersion` (src/IdNet.Core/Protocol/Control.cs:61,72) and the client already surfaces it (`Engine.ServerVersion`, src/IdNet.Client.Core/Tunnel/Engine.cs:229).
- **Constraint:** the server web UI binds 127.0.0.1 only by design (src/IdNet.Server/Web/WebServer.cs:42, "never binds a public or mesh interface"). There is currently NO public HTTP surface on the server — this feature adds exactly one narrow one (static files under `/downloads`), as a separate Kestrel app so no admin route can leak onto it.
- Backups tar the WHOLE data dir (`BackupService`, "a full credential dump") → artifacts must live OUTSIDE `<data>` or every scheduled backup balloons by hundreds of MB.
- Client service installs run privileged and auto-connect at start: Linux unit `User=root` default + `Restart=always` + `ExecStart=<bin> --config …` (scripts/install-service-linux.sh); macOS LaunchDaemon as root; Windows LocalSystem Automatic (`idnet-client-win`). "Auto-reconnect after update" is therefore nearly free for service installs.
- `ClientConfig` carries no download port — the announcement must carry everything a client needs, so existing stored configs need zero migration (src/IdNet.Core/Coordination/ClientConfig.cs).

## Scope

**In scope:**
1. Server hosts artifacts: deploy uploads all desktop client binaries (+ APK when toolchain present) to a dedicated downloads dir; last 3 versions retained.
2. Public `/downloads` endpoint on its own port (default **8789**, `--dl [PORT]` / env `IDNET_DL`, `IDNET_DL_PORT`; dir via `--dl-dir DIR` / `IDNET_DL_DIR`, default sibling of the data dir named `idnet-downloads`): browsable index page, `manifest.json`, versioned files.
3. Admin web UI "Downloads" card (loopback as today) listing published versions/artifacts + SHA-256.
4. Protocol: optional `registered.update` announcement {version, baseUrl, per-platform sha256}. Old clients/servers interoperate unchanged (unknown fields ignored — existing evolution rule in PROTOCOL.md).
5. Client update check after registration; "update available" state surfaced in the client web UI with an **Update** button (manual apply: download → verify SHA-256 against the authenticated announcement → atomic binary replace → service restart / re-exec).
6. `autoUpdate` setting (client web UI toggle + CLI/env for services, default OFF): when on and connected, a newer version is applied automatically; after restart the client reconnects by itself (service mode: free via unit config; interactive mode: persisted "was connected" flag triggers one auto-connect).
7. Android APK flow in phase 3 (download via same endpoint + PackageInstaller intent; "auto" = pre-download + install prompt, no silent install).

**Out of scope:**
- TLS on the download endpoint (integrity comes from authenticated-channel hashes instead), any auth on `/downloads` (artifacts are not secret), downgrade offers (only strictly-newer stamps trigger updates), in-band binary transfer over the control channel (explicitly rejected — that was the removed design).

## Acceptance Criteria

Phase 1 — server + scripts:
- [x] `scripts/build.sh` can produce all desktop client artifacts for one release stamp (linux-x64, linux-arm64, osx-arm64, win-x64; APK when toolchain present) and `deploy-server.sh` uploads them to `<dl-dir>/<version>/` on the target with a generated root `manifest.json` {latest, versions[{version, artifacts[{platform,file,sha256,size}]}]}; re-deploy prunes remote versions beyond 3.
- [x] Server starts a second listener bound to all interfaces ONLY when enabled (`--dl [PORT]`, default port 8789), serving exclusively `/downloads/*` (index page, manifest.json, files with correct bytes/Content-Length); no admin API route is reachable on that port; disabled by default in manual runs, enabled by the installer/deploy.
- [x] Admin UI shows a Downloads card: versions present, per-artifact platform/file/sha256/latest marker (loopback-only surface unchanged).
- [x] `dotnet test` green incl. new tests for manifest generation/parsing and the download endpoint (ephemeral-port e2e: page + manifest + file bytes + 404 on unknown version).

Phase 2 — client check + manual update (Linux, macOS, Windows):
- [x] After registration into a server with published artifacts, `registered.update` carries {version, baseUrl, sha256 per platform}; the client picks its own RID entry; absent field / no matching artifact → silently up-to-date. Old clients ignore the new field; old servers (no field) leave new clients up-to-date — both directions covered by framing tests.
- [x] Client web UI shows current version, server's latest version and state (up to date / update available); **Update** button runs: HTTP download from `baseUrl<version>/<file>` → SHA-256 verified against the ANNOUNCEMENT hash (not the manifest) → mismatch aborts with a visible error and leaves the installed binary untouched.
- [ ] Verified artifact is atomically replaced at the install path on all three desktop platforms (Linux/macOS: write-new + rename over; Windows: rename old aside, copy new under original name, leftover `.old` cleaned on next start) and the process restarts itself (systemd `restart`, launchd kickstart / re-exec, Windows service restart or interactive relaunch).
- [x] Non-root/non-service installs that cannot write the install path get a clear actionable error; manual fallback remains via the public `/downloads` page.

Phase 3 — auto update + Android:
- [x] `autoUpdate` toggle in client web UI persisted to `~/.config/idnet/update-settings.json` (0600, atomic like sibling stores) + CLI flag/env for service installs (`--auto-update on|off`, `IDNET_AUTO_UPDATE`); default off.
- [ ] With auto update on and a session connected: newer version → download/verify/install/restart without user action; after restart the client is connected again (service mode via existing unit behavior; interactive mode via persisted was-connected flag consumed once at start).
- [ ] Android: APK listed in manifest + announcement (`android` platform key); update check works from the app; apply = PackageInstaller intent with a pre-downloaded APK ("auto" pre-downloads and shows an install prompt — no silent install).

## Approach

### Phase 1 — server artifact hosting (requirements 1–2)

**Scripts.**
- `scripts/build.sh`: keep single-RID semantics for the server+linux pair; add nothing breaking. Deploy drives two invocations sharing one `$VERSION` stamp: `-r linux-x64 --no-android` and `-r linux-arm64 --no-macos --no-windows --android?`; collect all outputs into a staging dir `artifacts/release-<version>/`.
- `scripts/deploy-server.sh`: new default-on step (opt-out `--no-clients`) after the server binary sync: rsync staged artifacts to `$TARGET:<dl-dir>/<version>/`, compute SHA-256 locally (`sha256sum`), write root `manifest.json` in staging and upload it, then prune remote version dirs beyond 3 (sorted by name = chronological). Installer gains `--dl [PORT]` / `--dl-dir DIR` passthrough; the systemd unit gets `Environment=IDNET_DL=1 IDNET_DL_PORT=<port> IDNET_DL_DIR=/var/lib/idnet-downloads`; installer creates + chowns the dir to the service user. `--firewall` opens `<dl-port>/tcp`.
- Layout on disk: `<dl-dir>/<version-stamp>/idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe [ | idnet-android.apk ]`; root `manifest.json`. Version dir name = the stamp (the only place a version identifier lives on disk — file names stay unversioned as today).

**Server code (`src/IdNet.Server`).**
- New `Web/Downloads.cs` (+ static page under `Web/static/downloads.html`, embedded like the rest): a minimal second `WebApplication` bound to `AnyIP:<port>` mapping ONLY `/downloads/` (index), `/downloads/manifest.json`, and `/downloads/{version}/{file}` served from disk with path-traversal guards; no other routes, no admin wiring. Exposed via new `Program.cs` flags/env (`--dl [PORT]`, `IDNET_DL=1`, `IDNET_DL_PORT`, `--dl-dir DIR`, `IDNET_DL_DIR`; default dir = sibling of data dir named `idnet-downloads`).
- New small read model (e.g. `DownloadsCatalog`) that scans the dir + manifest: used by both the public endpoint and a new admin API area (`GET /api/downloads` → versions/artifacts/latest) rendered as the **Downloads** card in the existing loopback UI.
- Wire the catalog into registration announcements via an interface consumed by `CoordinationServer` (nullable — null when disabled/no artifacts): see phase 2 for the wire shape.

### Phase 2 — client check + manual update (requirements 3–4)

**Protocol (`src/IdNet.Core/Protocol/Control.cs`).** Add to `Registered`:
```jsonc
"update": { "version": "2026.10.08-153000",
            "baseUrl": "http://<public-ip>:8789/downloads/",
            "artifacts": { "linux-x64": "<sha256>", "osx-arm64": "<sha256>", … } }
```
Optional, omitted when the server has no published artifacts or `--dl` is off. All platforms included (a few hundred bytes) so NO change to `Register` is needed — the client selects its own RID key (`linux-x64|linux-arm64|osx-arm64|win-x64`, derived from OS + arch). Update PROTOCOL.md's `registered` description and evolution note; add the field to `KnownTypes`-adjacent docs only (no new discriminator — it is a field, not a message type). Re-add stamp comparison (`AppVersion.Compare` or equivalent) with unit tests.

**Client core (`src/IdNet.Client.Core`).**
- New `UpdateService` (OS-neutral): receives the announcement from the engine's registered event; exposes state `{UpToDate | UpdateAvailable(version, sha256, url) | Error(msg)}` + current/latest versions to `DesktopApp`; runs the download pipeline: HTTP GET → stream to temp file while hashing → compare with ANNOUNCEMENT hash (mismatch = abort, delete temp, surface error).
- New `IClientPlatform` member for install+restart, e.g. `Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct)` (null = ok):
  - Linux: target = current executable path; write `<path>.new`, chmod 0755, rename over; restart via `systemctl restart <basename>.service` when that unit is active, else re-exec self with the same args.
  - macOS: same replace pattern at `/usr/local/bin/idnet-client-mac`; restart via `launchctl kickstart -k system/<label>` (label per install-service-macos.sh convention), fallback re-exec.
  - Windows: rename running exe → `<name>.exe.old`, copy staged under original name, then service restart (`idnet-client-win`) or interactive relaunch; startup code deletes a leftover `.old`.
- Web UI: new **Updates** card in the client SPA (current version, latest, state line) + `GET /api/update` and `POST /api/update/run` endpoints following existing endpoint-mapper conventions.

### Phase 3 — auto update + Android (requirement 5)

- Settings store `~/.config/idnet/update-settings.json` `{ "autoUpdate": bool }`, same 0600 atomic-write pattern as routing.json; CLI/env for services (`--auto-update on|off`, `IDNET_AUTO_UPDATE`) so a service install can opt in at deploy time.
- Auto path: after registration, when enabled and state = UpdateAvailable → run the phase-2 pipeline unattended (log every step to AppLog). Reconnect: service installs reconnect for free (`Restart=always` + `--config … connect immediately`); interactive mode persists a was-connected flag on update-triggered exit and auto-connects once at next start.
- Android: manifest/announcement gain an `android` entry; app downloads the APK to its files dir, verifies hash, installs via PackageInstaller intent (user confirms system dialog). "Auto" = pre-download while connected + persistent install prompt — silent APK install is not possible without special permissions and is deliberately out of scope.

**Tests.** Unit: stamp comparison; manifest parse/serialize/prune-to-3; UpdateService state machine against a local `HttpListener` fixture (hash match, hash mismatch aborts). Protocol: `registered.update` round-trip through `ControlFraming`; deserialization into the pre-feature record shape ignores the field (old-client simulation); old-server frames leave new clients up-to-date. Server e2e: ephemeral-port download app — index/manifest/file bytes + 404s; admin `/api/downloads`. Integration: extend the in-process two-node harness with a temp downloads dir so registration delivers a real announcement end to end.

**Docs (knowledge-base, per repo convention).** New `features/client-updates/` group: server download endpoint page + client self-update/auto-update page; update `server/server.md`, `guides/deploy-run.md` (new port in firewall notes, artifact upload behavior, rollback = re-deploy an older retained version), PROTOCOL.md.

## Risks & Open Questions

- **Public surface:** a new internet-facing port exists for the first time. Mitigations: separate Kestrel app with only static-file routes; no secrets served (artifacts are public by nature); integrity anchored to the authenticated control channel, not TLS. Operator must open `<dl-port>/tcp` in cloud firewalls too — documented + `--firewall` covers local ufw/firewalld.
- **Privilege:** self-replace only works where the process can write its install path (standard installs: root/LocalSystem). Non-root user installs get an explicit error and fall back to manual download from `/downloads`. Decision made: no setuid helpers, no per-user prefix in v1 — revisit if it bites.
- **Windows running-exe constraint** handled by the rename-aside pattern; a crash between copy and restart leaves `.old` behind (cleaned at next start) but never a broken install path.
- **Backup bloat avoided** only while artifacts stay outside `<data>` — keep them there if the data dir layout ever changes.
- Decided defaults to confirm during review: port 8789; `IDNET_DL` off by default for manual runs, on in installer-managed units; auto update OFF by default (explicit opt-in per requirement wording).

## Implementation Result

**Status:** completed · **Date:** 2026-10-11 · **Commit:** `cc26ad3` (+ docs `4047331`; two runs: 2026-10-09/10 and the 2026-10-11 resume)

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Downloads manifest model + catalog | done | camelCase `DownloadsManifest` + disk-cross-checking read-only `DownloadsCatalog`; prune helper deferred to deploy (dead code in C# avoided). |
| 2 | Public /downloads endpoint on its own port | done | Separate Kestrel app (`--dl [PORT]`, default 8789, off unless enabled), index/manifest/files with traversal guards; no admin route reachable there. |
| 3 | Admin UI Downloads card (GET /api/downloads) | done | Loopback-only card listing versions/artifacts/sha256/latest marker. |
| 4 | build.sh staging + deploy-server.sh upload/prune/installer passthrough | done | Third attempt, orchestrator-implemented after two silent subagent deaths and a third agent's poll-loop: default-on artifact publishing (opt-out `--no-clients`), one shared stamp staged via the plan's TWO build passes into `artifacts/release-<stamp>/`, rsync to `<dl-dir>/<version>/`, prune beyond 3, **merged** root manifest.json (retained older versions stay visible — catalog only serves listed ones); local-only `--publish-clients DIR` mode; env `CLIENT_RIDS` + jq requirement for constrained hosts. Verified with a real full-RID staging (all five artifacts) incl. independent sha256 cross-check and prune/merge demo. |
| 5 | Protocol: registered.update announcement field | done | Optional `Update?` on `Registered`; old↔new interop framing tests; PROTOCOL.md updated. Deviation: PascalCase wire names per golden-vector convention (not the plan's lowercase sketch). |
| 6 | AppVersion.Compare stamp comparison re-added | done | Lexicographic stamp ordering, "dev" sorts oldest. |
| 7 | Server wires announcement into Registered | done | Null until public address known; announces on next registration without restart. |
| 8 | Client UpdateService state machine + verified download pipeline | done | Streams to temp while hashing against the ANNOUNCEMENT sha256 (not manifest); mismatch aborts and deletes temp. |
| 9 | InstallSelfUpdateAsync per platform | done | Linux/macOS write-new+rename(0755), Windows rename-aside `.old` + copy with rollback; restart via systemd/launchd/sc or re-exec; startup leftover cleanup; resumed a dead agent's code and fixed a real stale-`.old` overwrite bug. |
| 10 | Client web UI Updates card + /api/update endpoints | done | GET state mirror, POST run pipeline (409 while running), React card in the embedded bundle. |
| 11 | autoUpdate settings store (file + CLI/env) | done | `update-settings.json` {autoUpdate} 0600 atomic; `--auto-update on\|off` / `IDNET_AUTO_UPDATE`, precedence flag>env>file; toggle writes file only. |
| 12 | Unattended auto-update path + was-connected reconnect flag | done | Enabled+offer → pipeline runs unattended with AppLog steps, failures keep the session alive; one-shot interactive auto-connect flag in the same store. |
| 13 | Android APK update flow (PackageInstaller intent) | done | Pure hash/intent-spec logic host-tested (`ApkUpdate`); install via `IdnetUpdateProvider` content-provider intent with user dialog, no silent install; reuse of Client.Core rejected and documented (AspNetCore FrameworkReference not consumable from net10.0-android). Droid compiles standalone (not in slnx by design). |
| 14 | Knowledge-base updates | done | New `features/client-updates/` group (downloads endpoint + client self-update pages), wire-protocol/server/deploy-run pages updated, index/log refreshed; claims spot-checked against code. |

**Changed areas:** IdNet.Server (Web: manifest/catalog/downloads app/admin card), IdNet.Core (AppVersion.Compare, Protocol.Registered.Update, CoordinationServer announcement wiring, MeshNode plumbing), IdNet.Client.Core (Updates/: UpdateService + SelfInstall/SelfRestart, Storage/UpdateSettings, Cli options, Web UpdatesEndpoints, DesktopApp wiring, React UI bundle), three desktop platform projects (+ Program.cs leftover cleanup), IdNet.Client.Droid (ApkUpdate flow), scripts/deploy-server.sh + install-service-linux.sh (build.sh unchanged by design), knowledge-base.
**Verification:** `dotnet build IdNet.slnx` green; full suite 837/838 — the single failure (`DesktopWebApiTests.Index_And_Assets_Are_Served_From_The_Binary`) is pre-existing from before this feature (React UI asset swap) and unrelated. ~50 new tests across manifest/catalog, download endpoint e2e, admin card, framing interop, stamp compare, UpdateService state machine + HttpListener hash match/mismatch, install seams per platform, update API incl. 409/502 paths, settings store precedence, auto path with AppLog assertions, Android pure logic; Droid Release build compiles (android workload present).
**Manual checks remaining:** real VPS deploy (`--firewall`, cloud firewall for `<dl-port>/tcp`); rollback by re-deploying/marking an older retained version; self-update + restart end-to-end on real Linux/macOS/Windows machines incl. the Windows crash-between-copy-and-restart `.old` cleanup and non-root actionable-error fallback; interactive-mode auto-connect after update-triggered exit (full process restart); Android device install prompt flow.
