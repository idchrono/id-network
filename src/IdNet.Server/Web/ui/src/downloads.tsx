import "@idnet/ui/themes.css"; // plan #66 P7 (decision 8): the public downloads index reads the token home now — dark as before, light with the OS; downloads.html keeps only layout (the app's table.rt compact contract deliberately stays off this page)
import { useEffect, useState } from "react";
import type { ReactNode } from "react";
import { createRoot } from "react-dom/client";

// Port of the server-rendered index (Downloads.cs VersionsHtml) driven by a live fetch of /downloads/manifest.json —
// every load reads the current catalog, so a publish is visible without a restart. Wire shape: DownloadsManifest.cs
// (camelCase). The disk cross-check stays on the serving side; this page renders what the manifest document says and
// degrades to the empty state like DownloadsCatalog.Load never throws.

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

export function Downloads(): ReactNode {
    const [result, setResult] = useState<CatalogResult | null>(null); // null while in flight (the vanilla page was server-rendered — no loading state)
    const [attempt, setAttempt] = useState(0); // the retry control bumps this to re-run the fetch below

    useEffect(() => {
        let alive = true;
        fetchCatalog().then((c) => { if (alive) setResult(c); });
        return () => { alive = false; };
    }, [attempt]);

    if (result === null) return null;
    if (result.kind === "unreachable")
        return (
            <p className="empty" id="downloads-error">
                server unreachable — check your connection.{" "}<button id="downloads-retry" type="button" onClick={() => { setResult(null); setAttempt((a) => a + 1); }}>retry</button>
            </p>
        );
    if (result.kind === "empty" || result.versions.length === 0) return <p className="empty">nothing published yet</p>;
    const catalog = result;

    return (
        <>
            {catalog.versions.map((v) => (
                <section key={v.version} className="ver">
                    <h2>{v.version}{v.version === catalog.latest && <>{" "}<span className="badge">latest</span></>}</h2>
                    <table>
                        <tr><th>platform</th><th>file</th><th>size</th><th>sha256</th></tr>
                        {(v.artifacts ?? []).map((a) => (
                            <tr key={`${a.platform}/${a.file}`}>
                                <td>{a.platform}</td>
                                <td className="mono"><a download={a.file ?? ""} href={`/downloads/${escapeSegment(v.version)}/${escapeSegment(a.file ?? "")}`}>{a.file}</a></td> // download attr (parity with the admin card): a plain click saves under the real name even before Content-Disposition lands in older browsers
                                <td className="num">{formatSize(a.size ?? 0)}</td>
                                <td className="sha" title={a.sha256}>{a.sha256}</td>
                            </tr>
                        ))}
                    </table>
                </section>
            ))}
        </>
    );
}

// The generated single-file page (downloads.html) owns a #root div; the vitest tests import Downloads directly
// and mount their own container, so the auto-mount must not fire (nor throw) without one — same guard as join.tsx.
const root = document.getElementById("root");
if (root) {
    createRoot(root).render(<Downloads />);
}
