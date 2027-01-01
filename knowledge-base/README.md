# idnet — Knowledge Base

Concept documentation for **idnet**, a self-hosted **Home Lab Network** written in C# / .NET 10. It joins the
devices of a home lab — servers, NAS boxes, workstations, laptops, phones — into one private **dual-stack** overlay
(the `default` network: `100.64.0.0/16` over IPv4 plus a random unique-local /48 over IPv6,
[overlay addressing](core/architecture.md#overlay-addressing)) with end-to-end encryption, every frame relayed
through a small coordination + relay server you run on your own host (typically a VPS). Clients exist for Linux,
macOS, Windows, Android and OpenWrt routers.

The server hosts exactly one network, runs an embedded web admin UI (where devices are added and revoked) and an
always-on **embedded mesh node** (device `server`) — the admin UI's overlay host and the mesh's **built-in internet
exit**: it advertises the gateway claim on every registration and, once the operator approves its device record,
forwards and MASQUERADEs full-tunnel members' traffic out the server host. External `idnet-client-linux --exit-node`
hosts remain supported exits; a coordination-only server is an unapproved `server` record. DNS is client-side and
fixed: every device resolves the `<name>.default.idnet` zone itself and forwards foreign names through **this
device's detected DNS servers** ([client DNS egress](features/system-dns/client-dns-modes.md)).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification
> or not yet built, it says so explicitly — do not assume production features that aren't documented here.

See [index.md](index.md) for the structured listing of every concept and [glossary.md](glossary.md) for the
canonical terms (one term per concept). For the repository map, toolchain, build and CI pipeline see
[Project infrastructure](guides/infrastructure.md); for a deployment walkthrough see [Deploy and run](guides/deploy-run.md).

## Knowledge base layout

```
knowledge-base/
  README.md        # project overview and this layout (ground truth for paths and layout)
  index.md         # every concept, one section per group
  glossary.md      # one canonical term per concept, its names in every layer, the words to avoid
  core/            # platform-neutral domain concepts, architecture, protocols and security
  server/          # the coordination server and its web management API
  clients/         # the per-platform client capabilities and platform integration
  features/<name>/ # one directory per feature area (client updates, web UIs, exit routing, system DNS,
                   # observability)
  guides/          # task-oriented how-tos, deployment and operator guides
```

- **Current state only.** Concept documents describe the system as it is — no issue references, provenance blocks
  or update logs; git history and GitHub issues carry "what changed when". A removed concept's document, index entry
  and inbound links are removed with it.
- **One file per concept.** Files are kebab-case and unique across the whole base; each carries YAML frontmatter
  (`type`, `title`, `description`, `tags`, `status`, `generated`).
- **Links are relative to the linking file.** Same group: link the file name (`doc.md`); another group: walk up
  (`../core/architecture.md`); a feature directory uses `../../core/...`.
- **The glossary is the vocabulary.** Prose uses the canonical term of the first column and none of a row's Avoid
  words; identifiers and quoted labels stay exactly as the source writes them and are recorded in the Names column.
- **Documentation lives here only.** Never create `knowledge/`, `docs/` or another parallel documentation tree.

## Project overview in one paragraph

A device joins through a one-time join link minted in the web UI. Every member talks to the server through its own
Noise IK session; control, UDP and data-link traffic are sealed under per-client keys, and the relay forwards
ciphertext without seeing plaintext. Members on the same local subnet may exchange frames directly over the
LAN-direct lane. Desktop clients share one application layer behind an OS platform seam; the router client joins as
an ordinary member and full-tunnels its home LAN. Updates come only from the project's GitHub Releases through the
[official update feed](features/client-updates/official-update-feed.md).
