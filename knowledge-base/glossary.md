# idnet Glossary

One canonical **term** per concept, so the same thing is not called one name in one module and another in another.
The rules: concept documents, code comments, specifications and commit messages use the term of the first column,
in the sense of the second, and none of the row's Avoid words — outside code spans and quoted labels (a class,
JSON key, config key or UI string stays quoted exactly as the source writes it, even when it carries an Avoid word;
the Names column records it). A new identifier for an existing concept is built from the term and its established
spelling in that layer — a new synonym is a defect of the change, not a new row. One concept, one term; one term,
one concept — a homonym gets one row per meaning, each with a qualifier in brackets.

**Layer labels** name the places a spelling lives: `Code:` (identifiers, thread names), `Log:` (log lines),
`API:` (a JSON key, query parameter or endpoint), `DB:`, `Config:` (a persisted/config key), `CLI:`,
`UI:` (a user-visible string). `*` stands for any text (`*Portfolio` is every name ending in `Portfolio`).
Legacy spellings stay listed, marked `legacy` with what replaced them.

This is the KB's concept glossary — not the web UIs' `ui/src/glossary.ts` (the SPA's canonical-wording pins, a
separate thing).

## Overlay addressing

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| IPv6 overlay subnet | The hosted network's IPv6 range: a **random unique-local /48** minted once at first boot and persisted in `networks.json` (never re-minted — a persisted value wins forever), inside the IPv6 overlay space `fc00::/7`. Every member's overlay IPv6 address is allocated sequentially in its low-order 32 bits. The v6 twin of the network's IPv4 overlay subnet (`100.64.0.0/16`); addresses are therefore not portable across servers ([architecture](core/architecture.md#overlay-addressing)). Not the IPv6 overlay *space* — `fc00::/7` is the block every hosted network's /48 is minted inside, not this network's range. | Code: `Ipv6Subnet`, `HostedNetwork.Ipv6Subnet`, `MeshNode.OverlaySubnetIpv6`, `Engine.SubnetIpv6`, `TunnelRouting.SubnetIpv6`; Config: `ipv6Subnet` (the `networks.json` key); wire: `SubnetIpv6` (on `Registered`); API: `subnetIpv6` (the client's `/api/state`) | IPv6 overlay space (that is `fc00::/7` — `ExitNode.OverlaySpaceV6`, `IpV6.IsOverlaySpace` — the block the /48 lives in, not the network's range), v6 prefix (names the shape, not the range) |
| Overlay IPv6 address | A member's own **/128** inside the network's IPv6 overlay subnet — the v6 twin of the overlay IP. Allocated sequentially beside the v4 address at registration (the reconnect lease carries both halves), carried by the directory entry and the web API, and answered as the zone's AAAA record. | Code: `AssignedIpv6`, `OverlayIpv6`, `Peer.OverlayIpv6`, `MeshNode.OverlayIpv6`, `Engine.OverlayIpv6`, `TunnelRouting.OverlayIpv6`, `DeviceStatus.OverlayIpv6`, `ClientStatus.OverlayIpv6`, `MemberSnapshot.OverlayIpv6`; wire: `AssignedIpv6` (the node's own, on `Registered`), `OverlayIpv6` (a peer's, on `PeerEntry` / `MeshPeer`); API: `overlayIpv6` | IPv6 address (too loose — every host carries one), v6 IP |

## Client runtime and resilience

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang watchdog | The dedicated monitor thread in the shared client host that exits the process on a sustained hang — the live resolver's DNS query counter frozen while thread-pool latency probes fail — logging the reason first, so the service supervisor (procd / systemd) restarts it ([hang-watchdog](features/observability/hang-watchdog.md)). Not the doctor (a diagnosis the operator runs), not an external monitor, and not the test suite's [hang net](guides/testing.md). | Code: `HangWatchdog`, `idnet-hang-watchdog` (the monitor thread); Log: "hang watchdog: the process looks hung — …" | — |

## Test suite

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang net (test suite) | The suite's uniform per-test ceiling: every `[Fact]`/`[Theory]` carries `Timeout = TestTimeouts.DefaultMs` (120 s), and xUnit v3 cancels and fails a test that passes it with `TestTimeoutException` — the outer layer, distinct from the inner outcome waits ([testing](guides/testing.md)). Not the client's hang watchdog (a process monitor). | Code: `TestTimeouts`, `TestTimeouts.DefaultMs`, `Timeout = TestTimeouts.DefaultMs` | timing budget, timeout budget (those name the inner `TimingBudget`/`Wait` layer), per-test tuned literal |
| Source guard | A test that scans the suite's own sources (`TestSourceScanner`) for a defect shape and fails on a violation, paired with planted-violation tests that prove the scan catches the shape — the suite's regression-guard idiom ([testing](guides/testing.md)). Not a product runtime guard (`ShutdownGuard`, the leak guard). | Code: `TestSourceScanner`, `*GuardTests`, `TestProjectBoundaryGuard` | — |
| Meaningfulness rubric | The standard every test is judged against: a real assertion (`Assert.`/`Should`/`.Throws`; a bare `Record.Exception` is not one), no tautology, exercising the product not a mock, no redundant coverage — the assertion-presence half guard-enforced, the judgment half agent-assisted, and a test that asserts through a named helper carries a `// meaningfulness: …` justification ([testing](guides/testing.md)). | Code: `TestMeaningfulnessGuardTests`, `// meaningfulness:` (the `JustificationMarker`) | — |
| Journal emitter (test suite) | A test class whose **engine writes** the control-link journal lines ("control link lost (…) / control reconnect attempt #N failed — … / control link restored after …") that another class's test orders by first-match over the shared AppLog ring. The lane guard's static-state signals see USE, not EMISSION, so each named emitter rides `engine-shared` serialized with the readers it can pollute — for the emission it cannot avoid, not for a static it touches ([testing](guides/testing.md)). A NEW emitter needs naming in the set until emission becomes a detectable signal. Not a product runtime guard, not a log sink the class owns. | Code: `LinkJournalEmitters` (the documented set in `EngineSessionCollectionTests`), `ControlLinkLossOverlayTests` (its one member), `ReconnectFailureJournalTests` (the reader the set protects) | — |

## Updates and releases

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Update-feed test seam | The narrow PUBLIC guarded entry — the only path tests have to the official feed's two INTERNAL test hooks: the release-key override (the suite's stand-in test key pair stands in for the never-shipped release seed) and the feed guard (every official-feed fetch answers the refusal instead of touching the network). Every entry refuses a caller outside a `*.Tests` assembly, so it cannot become a runtime trust-anchor override; a feed a test WANTS to serve rides the existing public seams (`UpdateHttp.FetchManifestAsync`'s `handler` parameter or the caller's manifest-fetcher seam), never this class ([official update feed](features/client-updates/official-update-feed.md)). | Code: `UpdateTestSupport`, `UpdateTestSupport.UseTestReleaseKey`, `UpdateTestSupport.RefuseOfficialFeed`, `UpdateFeeds.ReleasePublicKeyHexOverride` (internal hook), `UpdateHttp.FetchGuard` (internal hook) | — |
