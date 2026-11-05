// app.js backups dialog (:460-562, server-global; plan container-deploy). Converted from a modal card to an inline
// page component for the tabbed UI. Data comes from store.backupsData (loaded by loadBackups()); refreshes after
// create/save/delete call loadBackups() instead of openBackups(). Restore stays a host-side operation (:462-464).
import { useEffect, useState } from "react";
import type { CreateBackupResult } from "../types";
import { Button, Card, Checkbox, EmptyState, Field, fmtBytes, Input, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // P2 forms: the field rows on Field, the toggle line on Checkbox (plan #66); P4: the page strip on Card page, the table on kit Table/Td; P5: the delete gate is kit useConfirm, not window.confirm
import { useAdmin } from "../store";

export default function BackupsPage() {
    const { api, toast, store, loadBackups } = useAdmin();
    const ask = useConfirm();
    const data = store.backupsData;

    // Seed form state from data when it arrives (or changes after a refresh).
    const [form, setForm] = useState({ enabled: false, intervalHours: "", keep: "", directory: "" });
    const [saving, setSaving] = useState(false);
    const [creating, setCreating] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        if (!data) return;
        setForm({
            enabled: data.config.enabled,
            intervalHours: String(data.config.intervalHours),
            keep: String(data.config.keep),
            directory: data.config.directory || "",
        });
        setCreating(data.running);
    }, [data]);

    // Load data on mount if not already present.
    useEffect(() => {
        if (!data) void loadBackups();
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    if (!data) return <Card page><p className="dim">loading…</p></Card>;

    return (
        <Card page>
            <h2>backups</h2>
            <p>The server snapshots its own data directory on a schedule — a full credential dump (the server's private key + all client records) — treat every archive as a secret. Archives are kept for the retention below and can be downloaded or deleted here. Restoring one is a host-side operation (the deploy script), not this ui — the server keeps writing the very files a restore overwrites.</p>
            <Checkbox checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })}>
                {" run scheduled backups"}
            </Checkbox>
            <Field label="interval (hours)">
                <Input type="number" min={1} max={8760} value={form.intervalHours} onChange={(e) => setForm({ ...form, intervalHours: e.target.value })} />
            </Field>
            <Field label="keep (count)">
                <Input type="number" min={1} max={100} value={form.keep} onChange={(e) => setForm({ ...form, keep: e.target.value })} />
            </Field>
            <Field label="directory (optional)">
                <Input placeholder="absolute path — default: a backups/ subdir of the data dir" value={form.directory} onChange={(e) => setForm({ ...form, directory: e.target.value })} />
            </Field>
            <div className="btns">
                <Button
                    variant="primary"
                    disabled={creating}
                    title="snapshot the data dir now — the server's private key and all client records land in the archive (treat it as a secret)"
                    onClick={() => {
                        setErr("");
                        setCreating(true);
                        void api<CreateBackupResult>("/api/backups", { method: "POST" }).then(
                            (res) => {
                                toast(`backup created: ${res.backup.fileName}`);
                                void loadBackups();
                            },
                            (e: Error) => {
                                setErr(e.message);
                                setCreating(false);
                            },
                        );
                    }}
                >
                    {creating ? "creating…" : "create now"}
                </Button>
                <Button
                    variant="ghost"
                    disabled={saving}
                    onClick={() => {
                        setErr("");
                        const body = {
                            enabled: form.enabled,
                            intervalHours: parseInt(form.intervalHours, 10),
                            keep: parseInt(form.keep, 10),
                            directory: form.directory.trim(),
                        };
                        setSaving(true);
                        void api("/api/backups/config", { method: "PATCH", body: JSON.stringify(body) }).then(
                            () => {
                                toast("backup settings saved");
                                void loadBackups();
                            },
                            (e: Error) => setErr(e.message),
                        ).finally(() => setSaving(false));
                    }}
                >
                    save settings
                </Button>
                <p className="error">{errText}</p>
            </div>
            <h3>archives</h3>
            {data.backups.length === 0 ? (
                <EmptyState>{"nothing yet — use \"create now\"."}</EmptyState>
            ) : (
                // kit TableWrap scrolls inside this box; kit Table/Td emit rt, the roles and the compact-card labels themselves (plan #66 P4, AC3)
                <TableWrap>
                    <Table columns={["created", "size", "sha-256", ""]}>
                        {data.backups.map((b) => (
                            <Tr key={b.fileName}>
                                <Td label="created" className="dim">{b.createdAtUtc ? new Date(b.createdAtUtc).toLocaleString() : "—"}</Td>
                                <Td label="size" className="dim">{fmtBytes(b.sizeBytes)}</Td>
                                <Td label="sha-256">
                                    <span className="mono dim">{b.sha256.slice(0, 16) + "…"}</span>{" "}
                                    <Button
                                        variant="ghost"
                                        title="copy the full sha-256"
                                        onClick={() => void navigator.clipboard.writeText(b.sha256).then(() => toast("sha-256 copied"))}
                                    >
                                        copy
                                    </Button>
                                </Td>
                                <Td className="row-actions">
                                    <a
                                        className="ghost"
                                        // dual credential slots like the SSE URL in store.tsx: ?token= serves the legacy
                                        // bare-token fallback (2FA off), ?session= passes the central session gate (2FA on).
                                        href={`/api/backups/${encodeURIComponent(b.fileName)}?token=${encodeURIComponent(String(store.token))}&session=${encodeURIComponent(String(store.token))}`}
                                        title="download the archive — a full credential dump, store it safely"
                                    >
                                        download
                                    </a>
                                    <Button
                                        variant="ghost"
                                        className="danger"
                                        title="delete the archive and its manifest entry"
                                        onClick={() => {
                                            void (async () => {
                                                if (!(await ask({ title: "delete backup", message: `delete ${b.fileName}? this cannot be undone.`, danger: true }))) return; // cancel / Escape / backdrop — no DELETE
                                                void api(`/api/backups/${encodeURIComponent(b.fileName)}`, { method: "DELETE" }).then(
                                                    () => {
                                                        toast("backup deleted");
                                                        void loadBackups();
                                                    },
                                                    (e: Error) => toast(e.message, true),
                                                );
                                            })();
                                        }}
                                    >
                                        delete
                                    </Button>
                                </Td>
                            </Tr>
                        ))}
                    </Table>
                </TableWrap>
            )}
        </Card>
    );
}
