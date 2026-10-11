---
type: Component
title: Public downloads endpoint (server artifact hosting)
description: The server's one public HTTP surface — a static-only /downloads app on its own port serving client artifacts + manifest.json, published at deploy time with last-3-version retention.
tags: [server, updates, http, deployment]
status: stable
generated: { by: agent/llama-cpp-gmk-128/Qwen3.8-Flash-Next-UD-IQ4_XS, at: 2026-10-11T00:00:00Z }
sources:
  - id: endpoint
    resource: src/IdNet.Server/Web/Downloads.cs
    title: DownloadsServer — the second Kestrel app (routes + traversal guards)
  - id: manifest
    resource: src/IdNet.Server/Web/DownloadsManifest.cs
    title: Root manifest.json read model (camelCase wire shape)
  - id: catalog
    resource: src/IdNet.Server/Web/DownloadsCatalog.cs
    title: Catalog — manifest cross-checked against disk
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: Flag/env resolution (--dl, --dl-dir), announcement provider wiring
  - id: deploy
    resource: scripts/deploy-server.sh
    title: Publish step — staging, sha256sum, upload, prune-to-3, merged manifest
---

# Purpose

Host the client binaries so clients can self-update ([client self-update](client-self-update.md)). This is the server's **one and only public HTTP surface** by design: everything else (the admin UI) binds 127.0.0.1 exclusively and never will change. Artifacts are not secret, there is no auth and no TLS here — integrity for clients comes from the SHA-256 hashes travelling over the authenticated control channel in `registered.Update` ([wire-protocol.md](../../core/wire-protocol.md), normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)), never from this endpoint.

It is a **separate Kestrel app** (`DownloadsServer`, `src/IdNet.Server/Web/Downloads.cs`) — no admin route, middleware or token exists on it, so nothing of the loopback admin plane can leak onto the public port. It maps exactly three routes and nothing else:

| Route | Serves |
|---|---|
| `/downloads/` | embedded browsable index page (`Web/static/downloads.html`, `{{VERSIONS}}` substituted at serve time) listing versions/artifacts/sha256 with a "latest" badge — rendered from the catalog |
| `/downloads/manifest.json` | bytes of `<dl-dir>/manifest.json` verbatim (404 when absent) |
| `/downloads/{version}/{file}` | one artifact: streamed straight from disk with exact Content-Length |

**Path-traversal guard is two-layered:** every route segment must be a single name (no separators, no `.`/`..`, checked on the *decoded* value), and the resolved full path must stay inside `<dl-dir>` (`GetFullPath` containment). A traversal attempt or an unknown version/file answers 404 like anything else — never 500. Note that artifact bytes are served from disk regardless of the manifest (a corrupt/absent `manifest.json` does not stop files that exist); what the catalog gates is the index listing and, through it, the registration announcement — so a client is only ever *offered* versions listed in the manifest **and** surviving on disk.

# Enabling & configuration

Disabled by default for manual runs (no listener at all unless enabled); installer-managed units set `IDNET_DL=1`. Resolution once per start-up (`src/IdNet.Server/Program.cs`), shared by endpoint + admin card + announcement so they can never disagree:

| Setting | Flag | Env | Default |
|---|---|---|---|
| enable + port | `--dl [PORT]` | `IDNET_DL=1`, `IDNET_DL_PORT` | **8789** when enabled via env; off otherwise |
| artifacts dir | `--dl-dir DIR` | `IDNET_DL_DIR` | sibling of the data dir: `<parent-of-data>/idnet-downloads` — deliberately OUTSIDE `<data>` because backups tar the whole data dir |

The unit installed by `scripts/install-service-linux.sh server` carries `Environment=IDNET_DL=1 IDNET_DL_PORT=<port> IDNET_DL_DIR=/var/lib/idnet-downloads`, and the installer creates + chowns that dir to the service user. Open `<dl-port>/tcp` in the host firewall (`deploy-server.sh --firewall` does it) **and** in any cloud-provider firewall — see [deploy-run.md](../../guides/deploy-run.md).

# On-disk layout & manifest shape

```
<dl-dir>/
  manifest.json                      # written by deploy, never at runtime
  <version-stamp>/                   # dir name = release stamp YYYY.MM.DD.HHMMSS (lexicographically sortable)
    idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe [idnet-android.apk]
```

File names stay unversioned; the version dir is the only place a version identifier lives. Root `manifest.json` (camelCase, nulls omitted — repo JSON convention):

```jsonc
{ "latest": "2026.10.08-153000",
  "versions": [ { "version": "2026.10.08-153000",
                  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64",
                                   "sha256": "<hex>", "size": 123 } ] } ] }
```

Platform keys: `linux-x64 | linux-arm64 | osx-arm64 | win-x64 | android`. The sha256 is lowercase hex of the artifact bytes — it also rides in the authenticated announcement.

**`DownloadsCatalog.Load(dir)`** reads that manifest and cross-checks every listed version dir + artifact file against disk: entries whose dir or files are gone drop out (an entry with zero surviving artifacts disappears entirely), hostile names (separators, `.`/`..`) are skipped before any disk access. Missing/corrupt manifest → empty catalog; the constructor never throws. Latest rule: `manifest.latest` wins when that version survives the cross-check — even over a newer stamp on disk; otherwise fall back to the newest surviving stamp by name.

# Publishing & retention (deploy-time, not runtime)

Nothing publishes through the server API — publishing happens at **deploy time** via [`scripts/deploy-server.sh`](../../../scripts/deploy-server.sh), as a default-on step after the server binary sync:

- Builds all desktop artifacts under ONE shared stamp (`CLIENT_RIDS` env narrows the RID set on constrained hosts; unknown RIDs rejected) and rsyncs them to `<dl-dir>/<version>/` on the target. Opt out with `--no-clients`.
- SHA-256 computed locally with `sha256sum`; a **merged** root `manifest.json` is written in staging and uploaded: this release's entry PLUS entries of older releases whose dirs survived pruning — required because only manifest-listed versions are announced, so overwriting would silently drop rollback visibility. A corrupt/absent old manifest degrades to new-entry-only. Merging needs `jq` locally.
- **Retention:** remote version dirs beyond the **3** newest (sorted by name = chronological) are pruned; never the just-uploaded one.

**Rollback:** with last-3 retention and the merged manifest, an older release stays listed on the index page and served from its direct URL — rolling back means making that retained dir the offered version again (re-deploy/mark it as `latest` in `manifest.json`; there is no admin write API). Remember clients never downgrade: only a stamp strictly newer than their own triggers an update offer, so already-updated clients ignore older announcements.

# Admin view

The loopback admin UI has a read-only **Downloads** card (`GET /api/downloads`, Bearer-gated like every `/api` route): `{ enabled, dir, versions:[{ version, latest, artifacts:[{ platform, file, sha256, size }] }] }`, newest-first; when disabled it shows the resolved dir and how to enable. No upload/delete from v1 — publishing is deploy's job.
