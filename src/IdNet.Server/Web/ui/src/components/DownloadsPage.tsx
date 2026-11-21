// app.js downloads dialog (:564-765, server-global; plan client-auto-update + release-upload-web-ui). Converted from a
// modal card to an inline page component for the tabbed UI. Data comes from store.downloadsData (loaded by loadDownloads());
// refreshes after publish/delete call loadDownloads() instead of openDownloads(). The upload section's vanilla replaceChildren
// reset is preserved here via local state — switching tabs and back remounts this component, same as closing/reopening the old modal.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, Field, fmtBytes, Input, ModalFooter, Panel, ShaCell, Switch, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // plan #66 P1; P2 forms: the two field rows on Field; P3: the latest marker on Badge; P4: the page strip on Card page, the versions table on kit Table/Td; P5: the rollback delete gate is kit useConfirm, not window.confirm; plan #82 t06: the public downloads links ride the kit CopyButton (clipboard API + execCommand fallback on plain http); plan #92: the sha-256 cell is the kit ShaCell (toast via its onCopied); spec #236: the live enable switch on the endpoint row is the kit Switch
import { getDownloadsConfig, getDownloadsSource, putDownloadsConfig, putDownloadsSource } from "../api";
import type { DownloadsConfig } from "../api";
import type { DownloadsResponse } from "../types";
import type { DownloadVersion, DownloadsSource, StagedArtifactResult } from "../types";
import { ARTIFACT_NAMES, detectReleaseStamp } from "../utils";
import { SESSION_EXPIRED_COPY, TOKEN_REJECTED_COPY, useAdmin } from "../store";

const isCleartext = (url: string | null | undefined): boolean => /^http:\/\//i.test((url ?? "").trim());

// Spec #236 task 02 — the LIVE endpoint switch (GET/PUT /api/downloads/config): the public /downloads/ routes and the
// artifacts dir, applied without a restart (an enable mints the update-sign key and re-reads the catalog, a disable
// blanks the card). IDNET_DL / IDNET_DL_DIR stay the boot-time overrides of the service unit. A 503 ("downloads are not
// wired on this server") parks as one dim line — the rest of the panel keeps working off the catalog payload.
function EndpointSection({ onChanged }: { onChanged: () => void }) {
    const { api, toast } = useAdmin();
    const [cfg, setCfg] = useState<DownloadsConfig | null>(null);
    const [reason, setReason] = useState<string | null>(null); // load failure — no switch on this host
    const [enabled, setEnabled] = useState(false);
    const [dir, setDir] = useState("");
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        void getDownloadsConfig(api).then(
            (d) => {
                setCfg(d);
                setEnabled(d.enabled);
                setDir(d.dir);
            },
            (e: Error) => setReason(e.message),
        );
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    if (reason) return <p className="dim" id="dl-endpoint-na">endpoint settings unavailable — {reason}</p>;
    if (!cfg) return <p className="dim">…</p>;

    const save = () => {
        setErr("");
        const body: { enabled?: boolean; dir?: string } = {};
        if (enabled !== cfg.enabled) body.enabled = enabled;
        if (dir.trim() !== cfg.dir) body.dir = dir.trim(); // a blanked dir reaches the server's own 400 wording, unedited
        if (Object.keys(body).length === 0) {
            toast("nothing to save");
            return;
        }
        setSaving(true);
        void putDownloadsConfig(api, body)
            .then(
                (d) => {
                    setCfg(d);
                    setEnabled(d.enabled);
                    setDir(d.dir);
                    toast(d.enabled ? "download endpoint on — clients can fetch artifacts again" : "download endpoint off — the /downloads/ routes are closed");
                    onChanged(); // re-reads the catalog: an enable shows the dir's releases, a disable empties the card live
                },
                (e: Error) => setErr(e.message), // bad 'enabled' / bad 'dir' — the server's own 400 text
            )
            .finally(() => setSaving(false));
    };

    return (
        <div id="dl-endpoint" data-loaded="1">
            <Switch
                id="dl-enabled"
                block
                checked={enabled}
                disabled={saving}
                onChange={setEnabled}
                ariaLabel="serve the public download endpoint"
                label="serve the public download endpoint"
            />
            <Field label="artifacts dir">
                <Input id="dl-dir" placeholder="/srv/dl" value={dir} disabled={saving} onChange={(e) => setDir(e.target.value)} />
            </Field>
            <p className="dim" id="dl-endpoint-hint">
                applies immediately — the switch opens or closes the public /downloads/ routes, and the catalog follows the dir; IDNET_DL / IDNET_DL_DIR
                in the service unit stay a boot-time override.
            </p>
            <ModalFooter error={errText} errorId="dl-endpoint-error">
                <Button id="dl-endpoint-save" variant="primary" disabled={saving} onClick={save}>
                    {saving ? "saving…" : "save"}
                </Button>
            </ModalFooter>
        </div>
    );
}

// Plan #38 — the downloads root this server announces to clients as their update source (GET/PUT /api/downloads/source).
// Rendered only while the endpoint is on (the API answers 503 otherwise). Follows the standard form conventions: field
// seeded from the loaded value, errors in the .btns error line, a toast on success. While --public-url pins
// the source the server would 409 any write, so the buttons are off. The section renders controls and hints only:
// the page carries no separate "public link" row — the setting itself is the single surface (by request).
function UpdateSourceSection() {
    const { api, toast } = useAdmin();
    const [data, setData] = useState<DownloadsSource | null>(null);
    const [url, setUrl] = useState("");
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        void getDownloadsSource(api).then(
            (d) => {
                setData(d);
                setUrl(d.publicUrl || "");
            },
            (e: Error) => setErr(e.message),
        );
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    const put = (publicUrl: string | null, done: string) => {
        setErr("");
        setSaving(true);
        void putDownloadsSource(api, publicUrl)
            .then(
                (d) => {
                    setData(d);
                    setUrl(d.publicUrl || ""); // the server's normalized form (trailing /, lower-case scheme/host)
                    toast(done);
                },
                (e: Error) => setErr(e.message), // 400 invalid URL / 409 pinned — the server's own wording
            )
            .finally(() => setSaving(false));
    };

    const pinned = data?.pinned === true;
    const effective = data?.effectiveBaseUrl || "";
    const shown = pinned ? "" : url; // plan #114 — while pinned the field echoes nothing (not even the stored value): the pin hint + disabled controls carry the state
    const off = !data || pinned || saving;
    // Plan #84 finding 3 — one hint per meaning. While nothing is set and the mesh default itself is cleartext, the mesh
    // caveat and the plain-http warning say one thing together in the single .warn below; the dim hint covers only a
    // non-cleartext default, so the two never stack.
    const meshDefault = data !== null && !pinned && !data.publicUrl;
    const cleartextWarn = isCleartext(shown) || (!shown.trim() && isCleartext(effective));

    return (
        <div id="dl-source" data-loaded={data === null ? undefined : "1"}>
            <p>
                Clients read this root's manifest.json for new releases. Behind a reverse proxy use its public https
                address (e.g. https://vpn.example.com/downloads/); clear the field to fall back to this server's own mesh address.
            </p>
            {meshDefault && !cleartextWarn && (
                <p className="dim" id="dl-source-default">
                    nothing set: the default is this server&apos;s mesh address on the web port, reachable only by clients that are
                    already connected — set a public address for clients to update from anywhere.
                </p>
            )}
            <Field label="public downloads url">
                <Input
                    id="dl-source-url"
                    autoComplete="off"
                    placeholder="https://vpn.example.com/downloads/"
                    value={shown}
                    disabled={pinned}
                    readOnly={pinned}
                    onChange={(e) => setUrl(e.target.value)}
                />
            </Field>
            {pinned && (
                <p className="dim" id="dl-source-pinned">
                    {"pinned by the server option --public-url / IDNET_PUBLIC_URL — change it there and restart the server"}
                    {data?.publicUrl ? ` (the stored ${data.publicUrl} is ignored meanwhile)` : ""}
                </p>
            )}
            {cleartextWarn && (
                // plan #84 findings 3+4 — one line carries both halves when it is the unset mesh default that is cleartext;
                // a typed/pinned cleartext value warns on its own. The wording names the consequence, not just the mechanism.
                <p className="warn" id="dl-source-http-warning">
                    {meshDefault && !shown.trim()
                        ? "nothing set: the default is this server's mesh address on the web port, reachable only by clients that are already connected — and over plain http the manifest and the artifacts travel unencrypted, so clients could install binaries an attacker swapped on the way; set a public https address."
                        : "plain http: the manifest and the artifacts travel unencrypted, so clients could install binaries an attacker swapped on the way — prefer an https address."}
                </p>
            )}
            {/* plan #125 C5: ModalFooter contract — primary save LAST, error through the prop (its id kept) */}
            <ModalFooter error={errText} errorId="dl-source-error">
                <Button variant="ghost" disabled={off} onClick={() => setUrl(`${window.location.origin}/downloads/`)}>
                    use this page's address
                </Button>
                <Button variant="ghost" disabled={off} onClick={() => put(null, "update source cleared")}>
                    clear
                </Button>
                <Button variant="primary" disabled={off} onClick={() => put(url.trim() || null, url.trim() ? "update source saved" : "update source cleared")}>
                    save
                </Button>
            </ModalFooter>
        </div>
    );
}

// app.js:591-607 putArtifact — PUT one raw artifact. XMLHttpRequest is the only browser API with upload.onprogress
// (fetch has none); the Authorization header is the same Bearer token api() sends (XHR can set it, EventSource could not).
function putArtifact(
    token: string | null, // read at call time like vanilla's state.token (:594)
    onUnauthorized: () => void, // the caller bounces with the honest 401 copy (plan #81 task 09) — XHR bypasses api()'s wrapper
    version: string,
    file: File,
    onProgress: (loaded: number) => void,
): Promise<StagedArtifactResult> {
    return new Promise((resolve, reject) => {
        const xhr = new XMLHttpRequest();
        xhr.open("PUT", `/api/downloads/artifact/${encodeURIComponent(version)}/${encodeURIComponent(file.name)}`);
        xhr.setRequestHeader("Authorization", "Bearer " + token); // :594 — vanilla concatenated the token even when null
        xhr.upload.onprogress = (ev) => {
            if (ev.lengthComputable) onProgress(ev.loaded); // :596
        };
        xhr.onerror = () => reject(new Error("upload failed — network")); // :597 verbatim message
        xhr.onload = () => {
            let data: unknown = null;
            try {
                data = JSON.parse(xhr.responseText) as unknown; // :600 vanilla tolerated a non-JSON body → null
            } catch {
                data = null;
            }
            if (xhr.status === 401) {
                onUnauthorized(); // :601 same bounce api() does, then rejects like it
                reject(new Error("unauthorized"));
                return;
            }
            if (xhr.status >= 200 && xhr.status < 300) {
                resolve(data as StagedArtifactResult); // :602 — vanilla resolved the parsed body unguarded too
                return;
            }
            reject(new Error((data as { error?: string } | null)?.error || "HTTP " + xhr.status)); // :603 the server's message names the offending artifact/version
        };
        xhr.send(file); // raw bytes, no Content-Type — matches vanilla exactly (:605)
    });
}

// app.js uploadSection (:613-680): folder pick → whitelist/stamp review before any request → per-file PUT progress →
// POST publish (manifest text rides along so the SERVER does the sha256/size cross-check — no WebCrypto here). Controls
// disable while a run is in flight (the backups "create now" convention); 409/400 answers surface verbatim inline.
function UploadSection() {
    const { api, toast, showGate, loadDownloads, store } = useAdmin();
    // picked equivalent (:620) — set only by a valid pick; cleared by any new pick. hasManifest keeps the info line's
    // wording from manifestFile presence (an unreadable one still counts as seen but skips the cross-check like a missing one).
    const [review, setReview] = useState<{ version: string; files: File[]; manifestText: string | null; hasManifest: boolean } | null>(null);
    const [errText, setErr] = useState(""); // app.js:619 inline error p
    const [rows, setRows] = useState<File[] | null>(null); // progress lines (:654) — rendered once a run starts; text mutated per XHR like vanilla
    const [running, setRunning] = useState(false); // :653 disables pick+publish for one run in flight (the server single-flights publishes anyway)

    const pickRef = useRef<HTMLInputElement>(null);
    useEffect(() => {
        // app.js:614 — the directory-pick attribute is non-standard, set it imperatively like vanilla did.
        pickRef.current?.setAttribute("webkitdirectory", "");
    }, []);

    const rowRefs = useRef<(HTMLParagraphElement | null)[]>([]); // :658 mutates line.textContent from upload.onprogress directly

    return (
        <div>
            {/* app.js:673 explainer, verbatim */}
            <p>Publish a staged release folder built locally: a release-&lt;stamp&gt;/ folder holding the artifacts + manifest.json, or a publish dir holding a &lt;stamp&gt;/ subdir + root manifest.json. Only the known client and server artifact names are uploaded; everything else is skipped.</p>
            <Field label="release folder">
                {/* app.js:614 — file input with webkitdirectory (set via effect above); disabled only while a run flies (:653) */}
                <Input
                    ref={pickRef}
                    type="file" // app.js:614 — directory picker; webkitdirectory set via the effect above, no other attrs (vanilla had none)
                    disabled={running}
                    onChange={(e) => {
                        const pick = e.target;
                        setReview(null); // :623 — any new pick clears the previous review, progress and error line
                        setRows(null);
                        setErr("");
                        void (async () => {
                            const files = Array.from(pick.files || []); // :625
                            const artifacts: File[] = [];
                            let manifestFile: File | null = null;
                            let version: string | null = null;
                            for (const f of files) {
                                const segments = (f.webkitRelativePath || f.name).split("/"); // :630 — the picked folder is segments[0]
                                const base = segments[segments.length - 1];
                                if (base === "manifest.json") {
                                    if (!manifestFile) manifestFile = f; // :632 first one wins, continue either way
                                    continue;
                                }
                                if (!ARTIFACT_NAMES.includes(base)) continue; // :633 — .stamped, evidence files, strays: silently skipped
                                artifacts.push(f);
                                if (!version) version = detectReleaseStamp(segments); // :635 first artifact's folder decides
                            }
                            if (artifacts.length === 0) {
                                // spec #234: the copy says what the whitelist holds now — client AND server names
                                setErr("no whitelisted client or server artifacts in that folder — pick the release folder itself"); // :637 wording, extended with the server names
                                return;
                            }
                            if (!version) {
                                setErr("no release stamp (YYYY.MM.DD.HHMMSS) in the picked folder or subdir name"); // :638 verbatim
                                return;
                            }
                            let manifestText: string | null = null;
                            if (manifestFile) {
                                try {
                                    manifestText = await manifestFile.text(); // :640 unreadable manifest: skip the cross-check like a missing one
                                } catch {
                                    manifestText = null;
                                }
                            }
                            setReview({ version, files: artifacts, manifestText, hasManifest: manifestFile !== null }); // :641-642 enables publish
                        })();
                    }}
                />
            </Field>
            {/* app.js info (:623 cleared per pick; :643-646 review summary once a pick validates) */}
            {review && (
                <>
                    <p>{`release ${review.version} — ${review.files.length} artifact(s)${review.hasManifest ? " + manifest.json (the server will cross-check it)" : ""}:`}</p>
                    {review.files.map((f, i) => (
                        // vanilla appended one p.mono.dim per file (:645); keyed by name — the whitelist has no duplicates
                        <p className="mono dim" key={i}>
                            {f.name + " · " + fmtBytes(f.size)}
                        </p>
                    ))}
                </>
            )}
            {/* app.js progress (:623 cleared per pick; :654 one p.mono line per file, textContent mutated by upload.onprogress) */}
            {rows && (
                <div>
                    {rows.map((f, i) => (
                        // vanilla appended `name · 0 / size` when the run started (:654); refs let onProgress mutate lines like it did
                        <p className="mono" key={i} ref={(el) => void (rowRefs.current[i] = el)}>
                            {f.name + " · 0 / " + fmtBytes(f.size)}
                        </p>
                    ))}
                </div>
            )}
            {/* app.js:677 btns order — publish, err */}
            <ModalFooter error={errText}>
                <Button
                    variant="primary" // :617-618 disabled until a valid pick; one run in flight (:653)
                    disabled={review === null || running}
                    onClick={() => {
                        if (!review) return; // :649 — vanilla's `if (!picked) return` guard, re-checked at click time
                        setErr("");
                        const { version, files, manifestText } = review;
                        const token = store.token; // read now like vanilla reading state.token inside putArtifact (:594-595)
                        // The raw XHR path bypasses api()'s wrapper, so the honest 401 reason is composed here from the same
                        // store signals (plan #81 task 09): a live 2FA session can only EXPIRE mid-upload — only a bare admin
                        // token is ever "rejected".
                        const onUnauthorized = () => showGate(store.totpRequired ? SESSION_EXPIRED_COPY : TOKEN_REJECTED_COPY);
                        setRunning(true); // :653 — publish.disabled + pick.disabled for the run's duration (success reloads via loadDownloads())
                        setRows(files.slice()); // :654 render one progress line per file before any request goes out
                        void (async () => {
                            try {
                                for (let i = 0; i < files.length; i++) {
                                    const f = files[i];
                                    await putArtifact(token, onUnauthorized, version, f, (loaded) => {
                                        // :658 — direct textContent mutation per progress event, exactly like vanilla's rows[i]
                                        const line = rowRefs.current[i];
                                        if (line) line.textContent = f.name + " · " + fmtBytes(loaded) + " / " + fmtBytes(f.size);
                                    });
                                    const doneLine = rowRefs.current[i]; // :659 — same ref pattern for the final "staged" write
                                    if (doneLine) doneLine.textContent = f.name + " · staged";
                                }
                                const res = await api<DownloadVersion>("/api/downloads/publish", { // response is the published release's row (contract: same shape as versions[])
                                    method: "POST",
                                    body: JSON.stringify({ version, manifest: manifestText || undefined }), // :661 — empty/absent manifest skips the cross-check server-side
                                });
                                toast(`published ${res.version} — ${res.artifacts.length} artifact(s), now latest`); // :662 verbatim shape
                            } catch (e) {
                                setErr((e as Error).message); // :663-665 surface 409/400 answers verbatim, re-enable both controls…
                                setRunning(false);
                                return; // …and keep the card + progress lines visible like vanilla did (:666)
                            }
                            // Plan #81 task 09: the success path unlocks too — vanilla left running=true and the staged
                            // review/progress on screen until a full reload. Reset them like a fresh pick (:623) does so the
                            // picker and a next publish are ready immediately; the published release lands via loadDownloads().
                            setReview(null);
                            setRows(null);
                            setErr("");
                            setRunning(false);
                            void loadDownloads(); // :668 — re-render: the published release appears in the table below, marked latest
                        })();
                    }}
                >
                    upload &amp; publish {/* app.js:617 label */}
                </Button>
            </ModalFooter>
        </div>
    );
}

// Plan #155: `onState` feeds the Maintenance page's state strip without a second GET.
export default function DownloadsPage({ onState }: { onState?: (d: DownloadsResponse | null) => void }) {
    const { api, toast, loadDownloads, store } = useAdmin();
    const ask = useConfirm();
    const data = store.downloadsData;
    // Plan #81 task 09: per-release busy flag for the fire-and-forget delete — while a DELETE flies its button is
    // disabled and reads "deleting…", so a second click can never issue a second request (which 404-toasted before).
    const [deleting, setDeleting] = useState<Record<string, boolean>>({});

    // Load data on mount if not already present.
    useEffect(() => {
        if (!data) void loadDownloads();
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    // Plan #155: the Maintenance page's strip mirrors the loaded catalog.
    useEffect(() => {
        onState?.(data);
    }, [data, onState]);

    if (!data) {
        return (
            <Panel title="downloads" subtitle="the artifacts clients update from">
                <p className="dim">loading…</p>
            </Panel>
        );
    }

    const staging = data.staging ?? []; // plan #83 item 7: interrupted-upload debris reported under the versions table (absent on older answers)
    const undeleted = data.undeleted ?? []; // spec #236: paths a best-effort delete (prune/rollback) could not remove — manual cleanup

    return (
        <Panel title="downloads" subtitle={data.enabled ? `client artifacts from ${data.dir} — newest first` : "the artifact endpoint is off"}>
            {/* spec #236: the undeleted report rides GET /api/downloads in every state — cleanup debris exists whether or not
                the endpoint serves, so the line sits above the endpoint row itself */}
            {undeleted.length > 0 && (
                <p className="warn" id="dl-undeleted">
                    {`could not delete: ${undeleted.join(" · ")} — clean these paths up by hand`}
                </p>
            )}
            {/* spec #236 task 04: the live endpoint switch + dir, first in both states — off is where it gets turned on */}
            <EndpointSection onChanged={() => void loadDownloads()} />
            {!data.enabled ? (
                // endpoint-off state — the switch above turns it on; no publish surface until then. Spec #236: the CLI
                // flags are gone (the switch is the control now); the boot env stays as the service-unit override.
                <p>{`The download endpoint is off — clients cannot fetch artifacts from this server. Flip the switch above to open the /downloads/ routes; artifacts live in ${data.dir} and are published from this ui once it is on. IDNET_DL=1 / IDNET_DL_DIR in the service unit are the boot-time override.`}</p>
            ) : (
                <>
                    {/* plan #84 finding 6 — enabled card order by frequency of use: the frequent upload release first,
                        the versions catalog next, the set-once update source for clients last */}
                    <h3>upload release</h3> {/* app.js:760; plan #84: the frequent action leads the page */}
                    <UploadSection />
                    {data.versions.length === 0 ? ( // app.js:706-707 on-but-empty catalog line (the folder now sits above, not below); plan #103: the dir is named once, by the intro
                        <p>{"The download endpoint is on but no versions are published yet — pick a staged release folder above to publish one."}</p>
                    ) : (
                        // kit TableWrap scrolls inside this box; kit Table/Td emit rt, the roles and the compact-card labels themselves (plan #66 P4, AC3)
                        <TableWrap>
                            <Table columns={["version", "platform", "file", "size", "sha-256"]}>
                                {data.versions.map((v) =>
                                        v.artifacts.map((a, i) => (
                                            // app.js:714-749 — one row per artifact; the first carries a version cell spanning them all
                                            <Tr key={v.version + "/" + a.file}>
                                                {i === 0 && (
                                                    /* :720-734 — version cell spans the release's artifacts, latest marker when offered */
                                                    <Td label="version" className="mono dim" rowSpan={v.artifacts.length}>
                                                        {v.version}
                                                        {v.latest ? <Badge tone="accent" className="latest">latest</Badge> : null}{" "}
                                                        {/* app.js:723-732 rollback delete; the confirm names the silent re-announce when deleting latest (:726-728) */}
                                                        <Button
                                                            variant="ghost"
                                                            className="danger"
                                                            disabled={deleting[v.version] === true} // in-flight DELETE: the row's button is spent until it settles
                                                            title="roll this release back — drop its version dir and manifest entry" // :724 verbatim
                                                            onClick={() => {
                                                                if (deleting[v.version]) return; // the button is spent until its DELETE settles — no re-ask, no second request
                                                                void (async () => {
                                                                    const rollback = v.latest ? " It is the latest: after deletion the next-newest version is silently re-announced to new registrations." : "";
                                                                    if (!(await ask({ title: `delete release ${v.version}`, message: `its artifacts and manifest entry go away — this cannot be undone.${rollback}`, danger: true }))) return; // cancel / Escape / backdrop — no DELETE (:728's native confirm replaced, plan #66 P5)
                                                                    if (deleting[v.version]) return; // the confirm raced another answer on the same release — one DELETE at a time
                                                                    setDeleting((d) => ({ ...d, [v.version]: true }));
                                                                    void api(`/api/downloads/${encodeURIComponent(v.version)}`, { method: "DELETE" }).then(
                                                                        () => {
                                                                            setDeleting(({ [v.version]: _gone, ...rest }) => rest);
                                                                            toast("deleted " + v.version); // :730-731 chain verbatim
                                                                            void loadDownloads();
                                                                        },
                                                                        (e: Error) => {
                                                                            setDeleting(({ [v.version]: _gone, ...rest }) => rest); // the release is still there — let the operator retry
                                                                            toast(e.message, true);
                                                                        },
                                                                    );
                                                                })();
                                                            }}
                                                        >
                                                            {deleting[v.version] === true ? "deleting…" : "delete"}
                                                        </Button>
                                                    </Td>
                                                )}
                                                {/* app.js:743 — the comment sits above its cell: after </Td> it would leave a
                                                    whitespace JSXText child under <Tr>, which React 19 rejects in <tr> */}
                                                <Td label="platform">{a.platform}</Td>
                                                <Td label="file" className="mono dim">
                                                    {/* plan #81 task 09 — the compact card tables (responsive.css) drop the rowSpan
                                                        span, so artifact rows 2..n carry their release version themselves; row 1's
                                                        card already shows it in its own version cell. Hidden on desktop (style.css). */}
                                                    {i !== 0 && <span className="compact-only">{"release " + v.version}</span>}
                                                    {a.file}{" "}
                                                    {/* plan #27 — public /downloads/ link for this artifact; no query string or credential ever */}
                                                    <a
                                                        className="ghost" // same ghost styling as this table's copy/delete buttons
                                                        href={`${window.location.origin}/downloads/${encodeURIComponent(v.version)}/${encodeURIComponent(a.file)}`}
                                                        download={a.file}
                                                    >
                                                        download
                                                    </a>
                                                </Td>
                                                <Td label="size" className="dim">{fmtBytes(a.size)}</Td>
                                                <Td label="sha-256">
                                                    {/* :736-741 — clients verify downloads against this hash; it rides the authenticated control channel, not just this page */}
                                                    <ShaCell sha={a.sha256} onCopied={() => toast("sha-256 copied")} />
                                                </Td>
                                            </Tr>
                                        )),
                                    )}
                            </Table>
                        </TableWrap>
                    )}
                    {/* plan #83 item 7 — .staging-* dirs the catalog never shows; spec #237 S4 aligned the wording with
                        the temporary-files card below: a dir this process still holds a staged release for is awaiting its
                        publish (not "abandoned"), and abandoned debris is what that card lists and reclaims; restart still
                        prunes dirs older than a day. Reports and explains, no delete button here. */}
                    {staging.length > 0 && (
                        <p className="dim" id="dl-staging">
                            {`staged uploads: ${staging.map((s) => `${s.version} (${fmtBytes(s.sizeBytes)})`).join(" · ")} — kept for a publish in progress or its retry; abandoned ones are listed on the temporary-files card below, and dirs older than a day are pruned automatically on restart`}
                        </p>
                    )}
                    <h3>update source for clients</h3> {/* plan #38 — only while the endpoint is on; plan #84: set once, so last */}
                    <UpdateSourceSection />
                </>
            )}
        </Panel>
    );
}
