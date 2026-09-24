---
okf_version: "0.2"
---

# idnet Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN written in C# / .NET 10.

## Architecture & Core

* [System architecture](architecture.md) — High-level system overview, two-plane design, threading model, overlay addressing
* [Node agent (MeshNode)](node-agent.md) — Core mesh engine owning TUN, encrypted sessions, packet forwarding, path selection with relay fallback
* [Cryptography & handshake](crypto-and-handshake.md) — Primitives and XK-like authenticated key exchange, transport frames, replay protection
* [Wire protocol](wire-protocol.md) — UDP data-plane envelope and TCP control-plane framing with all message types and membership MAC
* [Wire protocol (v1) normative spec](PROTOCOL.md) — Byte-level specification for second implementations, pinned by golden test vectors

## Components

* [Coordination server](server.md) — VPS coordination server with registry, IP allocation, registration, relay, web admin UI, embedded DNS, data-dir backups
* [Linux desktop client](desktop-client.md) — Profiles, embedded web UI, tray, service mode, local DNS resolver, per-app/per-domain extended routing
* ~~[macOS client](macos-client.md)~~ — **removed 2026-09-23** (`src/IdNet.Mac` deleted; `MacTun`/`MacNetConfig` remain in `IdNet.Core`) — architecture record kept
* [Android client](android-client.md) — .NET for Android client with platform-specific TUN, 2-hop chain connection, DNS-over-HTTPS, join-link flow

## API & Contracts

* [Web management API contract](web-api-contract.md) — REST/SSE JSON shapes for the server web UI, client CRUD, join links, DNS-by-name

## Operations & Deployment

* [Deploy and run](deploy-run.md) — End-to-end deployment guide: one-SSH container deploy (server + client), client join, verification, revocation, backups/restore, client systemd service
* [Containerization](containerization.md) — Docker and Podman deployment (the only server deployment form): two images, compose profiles, TUN-in-container semantics, deployed systemd service over SSH

## Security

* [Security model & limitations](security-and-limitations.md) — Trust model, what the data plane protects, known limitations, roadmap
