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

async function fetchCatalog(): Promise<{ versions: VersionEntry[]; latest: string | null }> {
    try {
        const res = await fetch("/downloads/manifest.json"); // absolute path like the header link — works from any mount point of this page
        if (!res.ok) return { versions: [], latest: null }; // no manifest on disk yet → empty catalog, same as DownloadsCatalog.Load
        const doc = (await res.json()) as Manifest;
        // Newest first by stamp name: stamps are lexicographically sortable (StringComparer.Ordinal parity, DownloadsCatalog.cs:37).
        const versions = [...(doc.versions ?? [])].sort((a, b) => (a.version < b.version ? 1 : a.version > b.version ? -1 : 0));
        return { versions, latest: resolveLatest(doc, versions) };
    } catch {
        return { versions: [], latest: null }; // corrupt document or failed fetch → empty catalog rather than a crash on the public surface
    }
}

function Downloads(): ReactNode {
    const [catalog, setCatalog] = useState<{ versions: VersionEntry[]; latest: string | null } | null>(null); // null while in flight (the vanilla page was server-rendered — no loading state)

    useEffect(() => {
        let alive = true;
        fetchCatalog().then((c) => { if (alive) setCatalog(c); });
        return () => { alive = false; };
    }, []);

    if (catalog === null) return null;
    if (catalog.versions.length === 0) return <p className="empty">nothing published yet</p>;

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

createRoot(document.getElementById("root")!).render(<Downloads />);
