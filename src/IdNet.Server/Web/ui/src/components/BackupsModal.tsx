// app.js backups dialog (:460-562, server-global; plan container-deploy). The store's openBackups() GETs and mounts
// this card fresh — vanilla rebuilt the whole DOM node on every refresh (button click, save/create follow-up, SSE
// `backup` event), discarding unsaved edits; a remount with fresh props is that same behavior. Restore stays a
// host-side operation, never here (:462-464).
import { useState } from "react";
import type { BackupsResponse, CreateBackupResult } from "../types";
import { formatBytes } from "../utils";
import { useAdmin } from "../store";

export default function BackupsCard({ data }: { data: BackupsResponse }) {
    const { api, toast, closeModal, openBackups, store } = useAdmin();
    // Vanilla read the live input values at save time (:490-495); controlled state seeded from config does the same.
    const [form, setForm] = useState(() => ({
        enabled: data.config.enabled,
        intervalHours: String(data.config.intervalHours), // string so parseInt on save behaves like vanilla's (NaN → null in JSON)
        keep: String(data.config.keep),
        directory: data.config.directory || "",
    }));
    const [saving, setSaving] = useState(false); // app.js:497/502 — save.disabled around the PATCH round trip
    const [creating, setCreating] = useState(data.running); // :482-483 seeds disabled+"creating…" from data.running; held for the blocking POST (:506)
    const [errText, setErr] = useState("");

    return (
        <div className="card">
            <h2>backups</h2>
            <p>The server snapshots its own data directory on a schedule — a full credential dump (every network's PSK + all client records). Archives are kept for the retention below and can be downloaded or deleted here. Restoring one is a host-side operation (the deploy script), not this ui — the server keeps writing the very files a restore overwrites.</p>
            <div className="check">
                {/* app.js:553 — label.inline wraps the checkbox + text; input.check gets width:auto from style.css */}
                <label className="inline">
                    <input type="checkbox" className="check" checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} />
                    {" run scheduled backups"}
                </label>
            </div>
            <div className="field">
                <label>interval (hours)</label>
                {/* app.js:477 — number input min 1 max 8760 */}
                <input type="number" min={1} max={8760} value={form.intervalHours} onChange={(e) => setForm({ ...form, intervalHours: e.target.value })} />
            </div>
            <div className="field">
                <label>keep (count)</label>
                {/* app.js:478 — number input min 1 max 100 */}
                <input type="number" min={1} max={100} value={form.keep} onChange={(e) => setForm({ ...form, keep: e.target.value })} />
            </div>
            <div className="field">
                <label>directory (optional)</label>
                {/* app.js:479 placeholder verbatim */}
                <input placeholder="absolute path — default: a backups/ subdir of the data dir" value={form.directory} onChange={(e) => setForm({ ...form, directory: e.target.value })} />
            </div>
            {/* app.js:557 btns order — create, save, close, err */}
            <div className="btns">
                <button
                    className="primary"
                    disabled={creating} // the POST blocks until the snapshot is done (:504-516)
                    title="snapshot the data dir now — every network's PSK and all client records land in the archive"
                    onClick={() => {
                        setErr("");
                        setCreating(true); // :507 stays disabled for the round trip; success remounts via openBackups()
                        void api<CreateBackupResult>("/api/backups", { method: "POST" }).then(
                            (res) => {
                                toast(`backup created: ${res.backup.fileName}`); // :510 — vanilla reads res.backup.fileName unguarded too
                                openBackups();
                            },
                            (e: Error) => {
                                setErr(e.message); // :513-515 restore the button on failure only
                                setCreating(false);
                            },
                        );
                    }}
                >
                    {creating ? "creating…" : "create now"} {/* app.js:482/507 label flip */}
                </button>
                <button
                    className="ghost" // save settings — PATCH /api/backups/config, body exactly like app.js:491-496 (parseInt semantics included)
                    disabled={saving}
                    onClick={() => {
                        setErr(""); // app.js:489 — clear the inline error before every attempt
                        const body = {
                            enabled: form.enabled,
                            intervalHours: parseInt(form.intervalHours, 10),
                            keep: parseInt(form.keep, 10),
                            directory: form.directory.trim(),
                        };
                        setSaving(true); // app.js:497 — disabled before the request goes out…
                        void api("/api/backups/config", { method: "PATCH", body: JSON.stringify(body) }).then(
                            () => {
                                toast("backup settings saved"); // :498-500 refresh in place (remount with fresh data)
                                openBackups();
                            },
                            (e: Error) => setErr(e.message),
                        ).finally(() => setSaving(false)); // app.js:502 …and re-enabled on both paths
                    }}
                >
                    save settings
                </button>
                <button className="ghost" onClick={closeModal}>
                    close
                </button>
                <p className="error">{errText}</p>
            </div>
            <h3>archives</h3>
            {data.backups.length === 0 ? ( // app.js:559 empty state, curly quotes verbatim
                <p>{"nothing yet — use “create now”."}</p>
            ) : (
                <table>
                    {/* app.js:520-521 header row incl. the trailing empty th */}
                    <thead>
                        <tr>
                            <th>created</th>
                            <th>size</th>
                            <th>sha-256</th>
                            <th></th>
                        </tr>
                    </thead>
                    <tbody>
                        {data.backups.map((b) => (
                            <tr key={b.fileName}>
                                {/* app.js:542 — toLocaleString() here, not the clients table's date-only form */}
                                <td className="dim">{b.createdAtUtc ? new Date(b.createdAtUtc).toLocaleString() : "—"}</td>
                                <td className="dim">{formatBytes(b.sizeBytes)}</td>
                                <td>
                                    {/* app.js:524/544 — 16-hex preview + copy of the full sha-256 */}
                                    <span className="mono dim">{b.sha256.slice(0, 16) + "…"}</span>{" "}
                                    <button
                                        className="ghost"
                                        title="copy the full sha-256" // :526
                                        onClick={() => void navigator.clipboard.writeText(b.sha256).then(() => toast("sha-256 copied"))}
                                    >
                                        copy
                                    </button>
                                </td>
                                <td className="row-actions">
                                    {/* app.js:530-531 — plain link with the Bearer-token query fallback (the SSE stream's trick):
                                        the browser streams the archive to disk without buffering it through the page */}
                                    <a
                                        className="ghost"
                                        href={`/api/backups/${encodeURIComponent(b.fileName)}?token=${encodeURIComponent(String(store.token))}`}
                                        title="download the archive — a full credential dump, store it safely" // :532
                                    >
                                        download
                                    </a>
                                    {/* app.js:534-540 delete + confirm chain */}
                                    <button
                                        className="ghost danger"
                                        title="delete the archive and its manifest entry" // :534
                                        onClick={() => {
                                            if (!confirm(`delete ${b.fileName}? this cannot be undone.`)) return; // :536 native confirm like vanilla's global confirm()
                                            void api(`/api/backups/${encodeURIComponent(b.fileName)}`, { method: "DELETE" }).then(
                                                () => {
                                                    toast("backup deleted");
                                                    openBackups();
                                                },
                                                (e: Error) => toast(e.message, true),
                                            );
                                        }}
                                    >
                                        delete
                                    </button>
                                </td>
                            </tr>
                        ))}
                    </tbody>
                </table>
            )}
        </div>
    );
}
