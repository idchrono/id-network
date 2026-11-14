---
type: Guide
title: Change risk assessment
description: 'How to classify a planned or staged change before editing a symbol or committing a diff — risk area from the component map, blast radius by text search, test protection, git churn — and the pre-edit / pre-commit rituals this replaces in the removed GitNexus workflow.'
tags: [process, quality, guide]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-03T11:59:31Z }
sources:
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: agents-md
    resource: AGENTS.md
    title: repo rules — Testing, code style, work tracking
  - id: protocol
    resource: knowledge-base/core/PROTOCOL.md
    title: byte-level wire spec pinned by golden vectors — the hardest compatibility line
  - id: architecture
    resource: knowledge-base/core/architecture.md
    title: component map the risk areas are drawn from
---

# Change risk assessment

A stand-in for the graph analysis GitNexus used to provide. Risk here is not a vibe: it is a
classification an agent states out loud before editing a symbol and before committing a diff, built
from four factors a plain checkout can measure — the component map in this knowledge base, ripgrep,
the test suite and `git log`. No index, no MCP, nothing to go stale.

## The four factors

### 1. Risk area — the base level

What the change touches decides the starting level; the later factors only move it up.

| Base | Area | Why |
|---|---|---|
| HIGH | Wire protocol, crypto, key handling — `IdNet.Core` (`Wire`, `Crypto`, handshake, Noise IK), anything [PROTOCOL.md](../core/PROTOCOL.md) describes | Pinned by golden vectors in `tests/IdNet.Tests/Vectors`; a byte-level break silently kills every old build (no compat shims by policy) |
| HIGH | Control plane / presence state machine — `MeshNode` control loop, `CoordinationServer` registry/reaper, reconnect paths | FM3/FM6-class incidents lived here: a silently dead loop or a reaped-but-not-disposed member costs a process restart in the field |
| HIGH | Platform integration — TUN setup, route/rule install, DNS redirection, NAT, service install (per-OS code in `Client.*`, embedded mesh node in `IdNet.Server`) | Failures are host-state changes; self-DoS and inert-rules incidents (FM2, FM9) came from here |
| HIGH | Auth & secret surface — registration/join links, tokens, 2FA, stored keys/PSKs | A break either locks everyone out or lets strangers in |
| HIGH | Persisted and wire shapes — config keys, `routing.json`, `idnet.db` schema, key-file format, web API JSON a shipped UI reads | Old data meets new code on every live node the moment it updates |
| MEDIUM | Shared cross-project APIs — public surface of `IdNet.Core`, `IdNet.Client.Core`, or the `@idnet/ui` kit (`packages/ui` — its primitives, `themes.css`/`ui.css`/`responsive.css` and the shared class hooks are consumed by BOTH web SPAs and Storybook) | One edit fans out to all clients/server, or to every screen of both web UIs |
| LOW | Code private to one project with no persisted/wire shape | Local breakage the compiler and suite catch |

`AGENTS.md` §Breaking changes (commit skill) is the same line viewed from the message side: wire /
config / API shape changes get `type(scope)!:`.

### 2. Blast radius — measure, don't feel

```bash
rg -n '\bSymbolName\b' src tests -g '*.cs'          # declarations + call sites
rg -n 'SymbolName|"Symbol' src -g '*.cs'            # string usages: DI, reflection, JSON, log keys
```

Count files with **callers** (not the symbol's own file). Declarations in interfaces/base classes
count as radius — every implementation and every call through the interface is a consumer.

- ≤ 2 caller files → +0
- 3–5 → +1
- \> 5, or the symbol is public in a shared project → +2

### 3. Test protection — is the behaviour pinned?

`rg -n SymbolName tests/` plus a scoped run (`dotnet test tests/IdNet.Tests -c Release --filter
<area>`; protocol changes must touch `tests/IdNet.Tests/Vectors` / `goldens`).

- A test names the changed behaviour (or an existing suite exercises it through its production
  entry point) → +0
- Nothing reaches it → **+1 — unprotected change.** Before HIGH-risk edits on unprotected code,
  first add a characterization test per `AGENTS.md` §Testing, then change the code.

### 4. Churn — does this file fight back?

```bash
git log --since='90 days ago' --format= --name-only -- <file> | grep -cx <file>
```

In the file's top-20 churn list (recently: `Server/Program.cs`, `Client.Core/Tunnel/Engine.cs`,
`MeshNode.cs`, `DesktopApp.cs`) → +1. High churn + a HIGH base area means concurrent work likely
touches it too — pull `origin/master` before starting.

## The level

`level = base + points` → **LOW** (proceed silently), **MEDIUM** (state it in the task/commit report),
**HIGH** (say it *before* the first edit, name the callers and the protection gap, and only then
proceed). HIGH does not block work — it makes the next person able to say no.

## Rituals

**Pre-edit** (replaces `impact`): classify the target symbol — area, callers via the two greps,
protection, churn — and state the level. Never edit a HIGH target blind.

**Pre-commit** (replaces `detect-changes`): read the full diff, run factor 2 for each changed
*public or shared* symbol, re-judge protection for the net effect, and run the full suite
(`dotnet test tests/IdNet.Tests -c Release`) — the commit skill already mandates the suite; this
adds the radius sweep. A HIGH result goes into the commit body and the PR description as a named
risk, not buried.

## Known blind spots (grep vs a call graph)

- **Zero hits is `unknown`, not `unused`.** DI container resolution, `#if`-gated platform code,
  reflection by name, JSON source-gen property names, event handlers and xunit discovery all hide
  callers from grep. Before deleting or changing a signature, grep the *string* form too, then read
  what remains — treat a suspicious zero as unresolved, never as an all-clear.
- Overloads and same-named members across projects inflate counts; read each declaration before
  believing the radius.
- When the radius genuinely cannot be pinned this way (wide interface fan-out), say so and treat the
  change as HIGH — optionally reach for an LSP-based find-usages (e.g. Serena + csharp-ls) as a
  *local, optional* aid; nothing in this repo may mandate a code graph again.
