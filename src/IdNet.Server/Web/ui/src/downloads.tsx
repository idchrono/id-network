import "@idnet/ui/themes.css"; // first: the token home, exactly like the SPA entries
import "@idnet/ui/ui.css"; // then the shared component rules (PageShell, Panel, Table, Badge…)
import "@idnet/ui/responsive.css"; // then the shared compact zones
import { Fragment, useEffect, useState } from "react";
import type { ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { Badge, Button, CopyButton, Disclosure, EmptyState, LinkButton, MonoBlock, PageHeader, PageShell, Panel, RowGrid, RowsGrid, RowSpan, ShaCell, Table, TableWrap, Td, Tr } from "@idnet/ui"; // plan #155: primitives only — no page stylesheet

// Port of the server-rendered index (Downloads.cs VersionsHtml) driven by a live fetch of /downloads/manifest.json —
// every load reads the current catalog, so a publish is visible without a restart. Wire shape: DownloadsManifest.cs
// (camelCase). The disk cross-check stays on the serving side; this page renders what the manifest document says and
// degrades to the empty state like DownloadsCatalog.Load never throws. NOT a 1:1 port any more (plan #84 AC4, the
// deliberate call "noise wins over 1:1 port"): the latest release leads the page while older versions collapse behind
// a closed-by-default "older versions" toggle, and each sha256 cell shows the admin table's 16-char prefix with the
// full hash as the cell title plus a copy button — a visitor sees one release, not ≤3 stacked tables of 64-char hashes.
// Plan #155: the standalone look moved to the kit — PageShell narrow column, one Panel per release, a Disclosure for
// the older ones — and the page keeps its single-file build (Vite inlines the imported stylesheets).

type Artifact = { platform?: string; file?: string; sha256?: string; size?: number }; // DownloadArtifact, camelCase wire keys
type VersionEntry = { version: string; artifacts?: Artifact[] };
type Manifest = { latest?: string | null; versions?: VersionEntry[] };

// Downloads.FormatSize (Downloads.cs:160) — display only, the manifest carries exact bytes.
function formatSize(bytes: number): string {
    if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(0)} KB`;
    return `${bytes} B`;
}

// Uri.EscapeDataString parity for the artifact hrefs (VersionsHtml): encodeURIComponent plus !'()* which it leaves unescaped.
function escapeSegment(s: string): string {
    return encodeURIComponent(s).replace(/[!'()*]/g, (c) => "%" + c.charCodeAt(0).toString(16).toUpperCase());
}

// catalog.Latest semantics (DownloadsCatalog.cs:76-90): manifest latest wins when it is among the versions, else newest stamp.
function resolveLatest(doc: Manifest, versions: VersionEntry[]): string | null {
    if (versions.length === 0) return null;
    if (!doc.latest || !versions.some((v) => v.version === doc.latest)) return versions[0].version; // absent/empty/not among the entries → newest stamp fallback
    return doc.latest;
}

// The three outcomes a visitor must not have conflated (plan #81 item 13): "catalog" = the document loaded
// (empty included), "empty" = no manifest on disk yet (the manifest 404s or the document is unreadable — same
// shape as DownloadsCatalog.Load never throwing), "unreachable" = the fetch itself failed — a network blip is
// not a server with nothing to offer, so it gets its own line and a retry instead of the empty message.
type CatalogResult =
    | { kind: "catalog"; versions: VersionEntry[]; latest: string | null }
    | { kind: "empty" }
    | { kind: "unreachable" };

async function fetchCatalog(): Promise<CatalogResult> {
    let res: Response;
    try {
        res = await fetch("/downloads/manifest.json"); // absolute path like the header link — works from any mount point of this page
    } catch {
        return { kind: "unreachable" }; // failed fetch: the server said nothing about the catalog, so say so instead of lying with the empty state
    }
    if (!res.ok) return { kind: "empty" }; // no manifest on disk yet → empty catalog, same as DownloadsCatalog.Load
    try {
        const doc = (await res.json()) as Manifest;
        // Newest first by stamp name: stamps are lexicographically sortable (StringComparer.Ordinal parity, DownloadsCatalog.cs:37).
        const versions = [...(doc.versions ?? [])].sort((a, b) => (a.version < b.version ? 1 : a.version > b.version ? -1 : 0));
        return { kind: "catalog", versions, latest: resolveLatest(doc, versions) };
    } catch {
        return { kind: "empty" }; // corrupt document → "no manifest yet", not an error: the server answered, and a crash is not an option on the public surface
    }
}

// Which artifact is "for the machine reading this page" (plan #83 item 6): a pure mapping from the visitor's
// userAgent/platform strings onto the artifact-platform tokens ReleasePublisher.PlatformOf produces
// (linux-x64 / linux-arm64 / osx-arm64 / win-x64 / android — the manifest's platform field carries exactly these).
// Unknown → null, never a guess: a false "this one!" is worse than no mark (the plan's risk note), so anything the
// heuristics cannot pin down (Linux of unknown arch, Windows on ARM with no arm artifact, iOS with no shipped
// artifact) degrades to "no mark".
// Spec #234: the map is deliberately CLIENT-keyed — no browser string resolves to a `server-*` platform, so the server
// rows of the release table never claim to be "your device" on the machine reading the page.
function detectPlatform(userAgent: string, platform: string): string | null {
    const ua = userAgent;
    if (/android/i.test(ua)) return "android"; // checked before Linux/Mac: Android UAs carry "Linux" (and old ones "Mac OS X") too
    if (/iphone|ipad|ipod/i.test(ua)) return null; // nothing ships for iOS — desktop-mode iPads spoofing a Mac UA stay unmarked below, the one string-detection blind spot
    if (/macintosh|mac os x/i.test(ua)) return "osx-arm64"; // the only mac artifact shipped is arm64, so "the mac row" is the answer for every Mac visitor
    if (/windows/i.test(ua)) return /arm64/i.test(ua) || /arm64/i.test(platform) ? null : "win-x64"; // Windows-on-ARM has no artifact — no mark beats an emulated one
    if (/linux|x11/i.test(ua)) {
        const arch = `${ua} ${platform}`; // Chrome/Firefox/Edge all spell the arch into the UA ("Linux x86_64" / "Linux aarch64")
        if (/x86_64|amd64|x64/i.test(arch)) return "linux-x64";
        if (/aarch64|arm64|armv8/i.test(arch)) return "linux-arm64";
        return null; // Linux of unknown arch — a guess here is exactly the wrong-mark failure the plan forbids
    }
    return null; // unrecognized browser/OS — no mark
}

// Spec #215: the one-command install surface. The page knows its own origin, so the command carries the downloads root
// the visitor actually reached (behind a TLS proxy the server may see plain http; the page's origin is authoritative).
// Only an https page offers commands — installing by piping a script over cleartext is unverifiable code execution.
function isSecureInstallContext(): boolean {
    // Dev-only escape hatch for the fixtures demo (served over http): the visual check captures the command block with
    // ?demo-https=1. Never active in the built single-file page (`npm run build` sets DEV false).
    const demo = import.meta.env.DEV && new URLSearchParams(window.location.search).has("demo-https");
    return window.location.protocol === "https:" || demo;
}

type InstallRow = { os: string; detail: string; command: string };

// Linux and macOS share one POSIX bootstrap (it detects the OS/arch from the baked offer table); Windows gets PowerShell.
// Spec #234 adds the fourth row: the same one-command idiom pointed at install-server.sh, which hands the binary over to
// `idnet-server install-service` instead of to the client. It is a row like the others — shown to every visitor, on the
// same https gate as the client commands — because whoever reaches this page is allowed to install a server.
// Spec #380's follow-up adds the fifth row: install-openwrt.sh, the router bootstrap. It pipes to plain `sh`, not
// `sudo sh` — OpenWrt's shell IS root (the script refuses a non-root run), exactly the invocation its header documents.
function installRows(origin: string): InstallRow[] {
    const root = `${origin}/downloads/`;
    const base = encodeURIComponent(root);
    const unix = `curl -fsSL '${origin}/downloads/install.sh?base=${base}' | sudo sh`;
    const windows = `irm '${origin}/downloads/install.ps1?base=${base}' | iex`;
    const server = `curl -fsSL '${origin}/downloads/install-server.sh?base=${base}' | sudo sh`;
    const openwrt = `curl -fsSL '${origin}/downloads/install-openwrt.sh?base=${base}' | sh`;
    return [
        { os: "Linux", detail: "x64 / arm64", command: unix },
        { os: "macOS", detail: "Apple Silicon", command: unix },
        { os: "Windows", detail: "x64 · elevated PowerShell", command: windows },
        { os: "Linux", detail: "server", command: server },
        { os: "OpenWrt", detail: "arm64 / x64 · root shell", command: openwrt },
    ];
}

// The install/update block: one copyable command per OS, plus the server bootstrap (spec #234) and the OpenWrt router
// bootstrap (spec #380). The client commands
// download the current release, verify its sha-256 and hand over to the client's own install-service (service
// registration, or an in-place update + restart); the server command does the same for the server binary.
function InstallPanel({ origin, secure }: { origin: string; secure: boolean }): ReactNode {
    if (!secure) {
        return (
            <Panel id="downloads-install-panel" title="install or update" subtitle="one command per platform">
                <p id="downloads-install-insecure" className="dim">
                    install commands are available only over https — open this page through its TLS address, or download a build manually below.
                </p>
            </Panel>
        );
    }

    return (
        <Panel id="downloads-install-panel" title="install or update" subtitle="installs the latest release as a system service, or updates the installed one in place">
            <RowsGrid id="downloads-install">
                {installRows(origin).map((row) => (
                    <Fragment key={`${row.os}·${row.detail}`}>
                        <RowGrid label={`${row.os} · ${row.detail}`}>
                            <CopyButton text={row.command}>copy</CopyButton>
                        </RowGrid>
                        <RowSpan>
                            <MonoBlock>{row.command}</MonoBlock>
                        </RowSpan>
                    </Fragment>
                ))}
            </RowsGrid>
            <p className="dim">
                sudo / administrator is required: the command verifies the release&apos;s sha-256, then the client installs itself
                (systemd unit, LaunchDaemon or Windows service) and restarts. Android: download the APK below.
            </p>
            <p className="dim" id="downloads-install-server-note">
                the <code>Linux · server</code> command installs or updates <code>idnet-server</code> itself as a systemd service
                (its unit and settings are kept) — re-run it after publishing a new release.
            </p>
        </Panel>
    );
}

// One release: a Panel whose head carries the version and the latest badge, the artifact table in its body.
// Rendered for the lead release above the fold and, unchanged, for every older release inside the disclosure. The platform
// cell renders the manifest's key verbatim, which is what puts the spec #234 `server-*` artifacts among the client rows —
// the key reads as the distinction, so the table needs no server-specific markup.
function VersionSection({ v, latest, visitor }: { v: VersionEntry; latest: string | null; visitor: string | null }): ReactNode {
    return (
        <Panel title={v.version} subtitle={v.artifacts?.length ? `${v.artifacts.length} artifacts · sha-256 per file` : undefined} actions={v.version === latest ? <Badge tone="accent">latest</Badge> : undefined}>
            <TableWrap>
                <Table columns={["platform", "file", "size", "sha256"]}>
                    {(v.artifacts ?? []).map((a) => (
                        <Tr key={`${a.platform}/${a.file}`}>
                            <Td label="platform">
                                {a.platform}
                                {visitor !== null && a.platform === visitor && (
                                    <>
                                        {" "}
                                        <Badge title="the build for the device you are reading this page on">your device</Badge>
                                    </>
                                )}
                            </Td>
                            <Td label="file" className="mono">
                                <a download={a.file ?? ""} href={`/downloads/${escapeSegment(v.version)}/${escapeSegment(a.file ?? "")}`}>{a.file}</a>
                            </Td>
                            <Td label="size" className="dim">{formatSize(a.size ?? 0)}</Td>
                            <Td label="sha256" className="sha" title={a.sha256}>{a.sha256 && <ShaCell sha={a.sha256} />}</Td>
                        </Tr>
                    ))}
                </Table>
            </TableWrap>
        </Panel>
    );
}

export function Downloads({ secureOverride }: { secureOverride?: boolean } = {}): ReactNode {
    const [result, setResult] = useState<CatalogResult | null>(null); // null while in flight (the vanilla page was server-rendered — no loading state)
    const [attempt, setAttempt] = useState(0); // the retry control bumps this to re-run the fetch below

    useEffect(() => {
        let alive = true;
        fetchCatalog().then((c) => { if (alive) setResult(c); });
        return () => { alive = false; };
    }, [attempt]);

    if (result === null) return null;
    if (result.kind === "unreachable") {
        return (
            <PageShell width="narrow">
                <PageHeader title="idnet downloads" subtitle="the current release and the older builds" />
                <Panel>
                    <p className="dim" id="downloads-error">
                        server unreachable — check your connection.{" "}
                        <Button id="downloads-retry" type="button" onClick={() => { setResult(null); setAttempt((a) => a + 1); }}>retry</Button>
                    </p>
                </Panel>
            </PageShell>
        );
    }
    if (result.kind === "empty" || result.versions.length === 0) {
        return (
            <PageShell width="narrow">
                <PageHeader title="idnet downloads" subtitle="the current release and the older builds" />
                <Panel><EmptyState>nothing published yet</EmptyState></Panel>
            </PageShell>
        );
    }
    const catalog = result;
    const visitor = detectPlatform(navigator.userAgent, navigator.platform); // per render: the tests stub navigator between mounts
    const secure = secureOverride ?? isSecureInstallContext(); // spec #215: commands only over https (tests pin both states)
    // Latest first (plan #84 AC4): the release resolveLatest marked leads the first screen; everything older sits in
    // one closed-by-default disclosure below it.
    const lead = catalog.versions.find((v) => v.version === catalog.latest) ?? catalog.versions[0]; // resolveLatest guarantees latest is among the versions; the fallback only keeps this total
    const older = catalog.versions.filter((v) => v !== lead);

    return (
        <PageShell width="narrow">
            <PageHeader
                title={<>idnet <span className="dim">downloads</span></>}
                subtitle={`current release · ${lead.version}`}
                actions={<LinkButton variant="ghost" href="/downloads/manifest.json">manifest.json</LinkButton>}
            />
            <InstallPanel origin={window.location.origin} secure={secure} />
            <VersionSection v={lead} latest={catalog.latest} visitor={visitor} />
            {older.length > 0 && (
                <Disclosure id="downloads-older" title="older versions" meta={`${older.length} releases`}>
                    {older.map((v) => <VersionSection key={v.version} v={v} latest={catalog.latest} visitor={visitor} />)}
                </Disclosure>
            )}
        </PageShell>
    );
}

// The generated single-file page (downloads.html) owns a #root div; the vitest tests import Downloads directly
// and mount their own container, so the auto-mount must not fire (nor throw) without one — same guard as join.tsx.
const root = document.getElementById("root");
if (root) {
    createRoot(root).render(<Downloads />);
}
