---
type: Reference
title: Secrets at rest and in logs
description: The house rules for anything that writes or logs a credential — one atomic 0600 secret writer, 0700 state dirs, load-time self-heal, redacted join-URL errors, argv-token warnings, and the Android join confirmation gate.
tags: [security, secrets, file-modes, redaction]
status: stable

generated: { by: agent/qwen4-35b-a3b, at: 2026-12-25T02:14:00+05:00 }
sources:
  - id: spec-442
    resource: https://github.com/idchrono/id-network/issues/442
    title: "Install: the secret-file writer shares one temp name and never fsyncs — unique temp per write, flush to disk before the rename"
  - id: spec-277
    resource: https://github.com/idchrono/id-network/issues/277
    title: "Full-project review 2026-11-20 A: credential files — Windows token ACL, proxy password fail-open, 0644 restore, join token in service units"
  - id: windows-secret-acl
    resource: ../src/IdNet.Client.Core/App/WindowsSecretAcl.cs
    title: "WindowsSecretAcl.Apply — protected DACL (SYSTEM + Administrators only) stripped after every Windows secret write"
  - id: restore-command
    resource: ../src/IdNet.Server/Install/RestoreCommand.cs
    title: "Restore member-type preflight, --no-same-owner/--no-same-permissions extraction, 0700/0600 re-imposition after unpack"
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — the server's --web-token argv flag is gone (env > <data>/web-token file > generated; #211 stays closed) and settings.json gains webHost/publicIpPin/trustProxy/downloadsEnabled/downloadsDir (addresses and toggles, no credentials)"
  - id: spec-220
    resource: https://github.com/idchrono/id-network/issues/220
    title: 'Join/config fetch: reject plain-http URLs to non-private addresses (TLS-or-LAN transport guard)'
  - id: spec-211
    resource: https://github.com/idchrono/id-network/issues/211
    title: "Secrets at rest and in logs: atomic 0600 everywhere, dirs 0700, live join URLs and token leaks closed"
  - id: service-files
    resource: ../src/IdNet.Core/Install/ServiceFiles.cs
    title: "ServiceFiles.WriteSecretFile / EnsureDirectory — the single secret writer"
  - id: client-config
    resource: ../src/IdNet.Core/Coordination/ClientConfig.cs
    title: "RedactJoinToken — fetch-failure messages never carry the join token"
  - id: join-confirm
    resource: ../src/IdNet.Client.Droid/JoinConfirm.cs
    title: "Android join confirmation — names the target before the token-burning fetch"
---

# Purpose

Every credential the product persists or logs follows the same rules, so "is this file safe?" has one answer.
Before [#211](https://github.com/idchrono/id-network/issues/211) the rules existed as ~15 hand-rolled copies of
"write, then chmod" — each with its own gap (a world-readable window between write and chmod, a tmp file adopted at
its planted mode, `IsLinux()||IsMacOS()` silently skipping Android/BSD, dirs created at the umask default). Now there
is one writer and one set of contract statements, and the gaps are closed with tests at every site.

# The one writer

```csharp
using IdNet.Core.Install;

ServiceFiles.WriteSecretFile(path, json + "\n");                                   // files: born 0600, atomic
ServiceFiles.EnsureDirectory(dir, UnixFileMode.UserRead | UserWrite | UserExecute); // dirs: created or tightened to 0700
```

`WriteSecretFile` (`src/IdNet.Core/Install/ServiceFiles.cs`) gives **every write its own temp** — `<path>.<12-hex>.tmp`,
a random per-write suffix (#442; the old writer's fixed `<path>.tmp`, deleted before use, belonged to whoever got
there first) — created with `FileMode.CreateNew` + `UnixFileMode 0600` under `!OperatingSystem.IsWindows()`, so a
file planted at the name makes the write fail rather than be adopted at its mode. The content (UTF-8, no BOM) is
written and `Flush(flushToDisk: true)` runs **before the close**, so the temp is durable before the rename;
`File.Move(..., overwrite: true)` then publishes it — the final path either does not exist or is already 0600, a
process crash leaves only the 0600 temp, and a power loss before the flush can never publish unwritten blocks (the
worst case is the previous complete version; the directory's own fsync stays out of scope — .NET has no managed API
for it). A `try`/`finally` deletes **only the write's own temp**: two writers of one file (the `rules` CLI and the
running client both save `routing.json`) can never unlink each other's in-flight temp, and a foreign `*.tmp`
sibling — another writer's or a crash survivor's — is never touched; the `*.tmp` reclaimers (#237) sweep it once
stale (the server's `data-tmp` class after a 5-minute floor, the client's `settings-tmp` class after its 1-hour
debris floor). #442 folded in the last twin writer too: `ServerKeyStore.Persist` (`server-key.json`) had carried its
own copy of the fixed-tmp+move shape and now delegates to `WriteSecretFile` with the same bytes (the camelCase row +
trailing newline). Windows has no POSIX mode to set, so the writer leaves its files there and the **Windows ACL layer
closes the gap instead** (see below). `!IsWindows()` — not `IsLinux()||IsMacOS()` — is the required guard shape: it
also covers Android and BSD, which the legacy guards skipped.

**Users** (all through the same writer since #211, the last twin writer folded in at #442): server `<data>/web-token`, `server-key.json`, `clients.json`,
`networks.json`, `security.json`, `backups.json` and the backup part-files (`BackupService` stream
options carry the same `UnixCreateMode 0600`); the SQLite logs DB is tightened best-effort (db + `-wal` + `-shm`) at
open; client `<config dir>/web-token`, `profiles.json`, `settings.json`, `routing.json` (incl. its one-time
dns-forwarding migration write), `stats.json`, `connection-state.json`,
`update-settings.json` (the `captured-domains.json` mirror left with the capture surface, #353). `ctl.sock` is chmod'd 0700 right after bind — at the umask default
any local user could hand the running client an `idnet://` URL.

# Windows: inherited ACLs stripped after every write

A secret file under `C:\Program Files\idnet` is born with the directory's inherited `BUILTIN\Users:R` ACE — POSIX
modes do not exist there, so the 0600 story has no Windows side. [#277](https://github.com/idchrono/id-network/issues/277)
restores the invariant the retired PowerShell installer enforced with `icacls` but the C# port lost:
`WindowsSecretAcl.Apply` (`src/IdNet.Client.Core/App/WindowsSecretAcl.cs`) sets a protected DACL
(`D:P(A;;FA;;;SY)(A;;FA;;;BA)` — FullAccess for SYSTEM and BUILTIN\Administrators only, inherited ACEs stripped) on
`web-token.txt` and `service-args.json` **after every write**, because the atomic tmp+rename publishes with the ACL
inherited from the parent directory. It is best-effort by contract — never throws, and a failure is a Warn, not a
lost token. `SetFileSecurityW` is P/Invoked from **advapi32.dll** (kernel32 only frees the converted descriptor). See
[windows-client.md](../clients/windows-client.md).

# Self-heal beats refusal

An existing file from an older build is **tightened on load, never refused** — refusing to start would brick real
installs for a mode the user did not choose. `ReadTokenFileContents` and `ProfileStore.Load` chmod a more-permissive
file to 0600 after the read (content beats mode: a failing chmod never loses the read, and the read stands
regardless). The server's own secret loaders joined the same rule in #277: `server-key.json`, the identity keypair
and the `web-token` file are tightened through `ServiceFiles.TightenSecretMode` after a successful read.

# Secrets never ride logs or argv echoes

- **Argv tokens warn once — on the client, where the flag still exists.** Client `--web-token` puts the credential in every local process's
  `ps`/`/proc` view: the client logs exactly one Warn naming the channel and the env-file alternative. The message
  shape guarantees the value is never echoed — it is a pure `WebTokenArgvWarning(bool fromArgs)` that takes
  no value at all (`src/IdNet.Client.Core/App/ClientHost.cs`; `CliOptions` tracks the
  origin via `StartOptions.WebTokenFromArgs`). **The server has no argv token at all since
  [#236](https://github.com/idchrono/id-network/issues/236)** — its `--web-token` flag is removed and resolution is env
  `IDNET_WEB_TOKEN` > the 0600 `<data>/web-token` file > freshly generated (only a generated value is ever written,
  atomically through the same secret writer; env supply never warns — it is not the argv channel).
- **Settings files carry addresses, not credentials.** The server's `<data>/settings.json` (bind address, public-IP
  pin, trust-proxy list, downloads toggle/dir — all Web-UI-editable since #236) is written by the ordinary settings
  store and holds no secret: the admin code lives in env, or in `<data>/web-token` (0600, secret writer) when the
  server generated it, or in `/etc/idnet/web.env` (0600 root:root) on installer-managed hosts. A pinned address can
  disclose where to knock, never what to knock with.
- **Join URLs are redacted in errors.** `ClientConfig.RedactJoinToken(Uri)` turns `/join/<token>[/config]` into
  `/join/<redacted>[/config]` in both `FetchAsync` failure messages (timeout, non-404 HTTP). The stable message
  **prefixes** (`fetching the config timed out`, `join link is expired`, `fetching the config failed`, and the #220
  guard's `insecure config url:`) are a cross-component contract — `JoinErrors.Explain` (the #106 mapping, moved out
  of `JoinActivity` into an Android-free file in #220 and linked into the test suite) prefix-matches them and the
  tests pin them verbatim; redaction may change only the URL tail. The #220 rejection is token-free by construction —
  `ClientConfig.InsecureHttpMessage(host)` is handed the host, never the uri, and the CLI's matching `Warn`
  (`ClientHost.InsecureConfigFetchWarning`) takes only the flag + the url's scheme/host shape.
- Backups still carry every credential file on purpose (the restore contract; only the server's own root exclusions apply).
  The restore side earns that trust since #277: `TarGz` records each member's real mode (files floored at 0600,
  setuid/high bits dropped), `idnet-server restore` extracts `--no-same-owner --no-same-permissions`, re-imposes
  **0700 on the data dir and 0600 on the secret files** (even for a fresh `--data` and archives written by the old
  fixed-0644 build), and refuses **symlink, hardlink and any other non-regular member** — via a `tar -tvzf` type
  gate run before unpacking, link targets also through the containment check — so a planted archive writes or links
  nothing outside the data dir.

# Android: confirm before the token burns

Fetching `/join/<token>/config` **consumes the one-time link**, and any web page can fire
`idnet://join?url=…`. `JoinActivity` therefore shows a themed confirmation naming the exact target host
(`JoinConfirm.Body`/`HostOf` — Android-free and unit-tested through the linked-compile pattern) before any request;
Cancel/Back finishes with zero requests sent and the link stays redeemable. See
[android-client.md](../clients/android-client.md).

# Test conventions

Mode asserts follow the house style — `if (OperatingSystem.IsWindows()) return;` (no skip attributes), planted
0644 `.tmp` files proving "born 0600, not adopted" (since #442 the planted temp **survives** the write as debris the
`*.tmp` reclaimer owns — never asserted deleted), planted loose final files proving self-heal, and the exact
dir mode `UserRead|UserWrite|UserExecute` for 0700 dirs. A failed-save test squats a directory on the **target
path**, not the temp name — the writer's temp is randomly suffixed since #442, so only the target can block a save
(`File.Exists` is false for a directory, so the store loads defaults and every save fails at the rename).

# Related

- [security-and-limitations.md](security-and-limitations.md) — the trust model these files defend
- [desktop-client.md](../clients/desktop-client.md) — token file + profiles on the client
- [server.md](../server/server.md) — the server data dir
- [android-client.md](../clients/android-client.md) — the join confirmation dialog
