// app.js backups dialog (:460-562, server-global; plan container-deploy). Converted from a modal card to an inline
// page component for the tabbed UI. Data comes from store.backupsData (loaded by loadBackups()); refreshes after
// create/save/delete call loadBackups() instead of openBackups(). Restore stays a host-side operation (:462-464).
import { useEffect, useState } from "react";
import type { BackupsResponse, CreateBackupResult } from "../types";
import { Button, EmptyState, Field, fmtBytes, InlineNotice, Input, ModalFooter, Panel, ShaCell, Switch, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // P2 forms: the field rows on Field, the toggle line on Checkbox (plan #66); P4: the page strip on Card page, the table on kit Table/Td; P5: the delete gate is kit useConfirm, not window.confirm; plan #92: the sha-256 cell is the kit ShaCell (toast via its onCopied); #412: the backup-dir-unavailable warn notice is the kit InlineNotice
import { useAdmin } from "../store";

// Plan #81 item 10: the form seeds once, on the first payload; a later store.backupsData refresh (backup SSE frame,
// the end of "create now", a delete) re-seeds it ONLY while it is pristine — every field still equal to `loaded`, the
// last snapshot read from the server. A dirty form survives until "save settings" advances the snapshot or "discard"
// explicitly restores the server values. `creating` stays server-driven; only the value fields have these semantics.
// Spec #638: `encryptionEnabled` joins the settings form (it persists, so it diffs and PATCHes like the rest); the
// PASSPHRASE stays OUT of it — it rides only the create request, is never seeded from the server, never saved.
type FormFields = { enabled: boolean; intervalHours: string; keep: string; directory: string; encryptionEnabled: boolean };

const EMPTY_FORM: FormFields = { enabled: false, intervalHours: "", keep: "", directory: "", encryptionEnabled: false };

// The form-field slice of a GET /api/backups payload — the snapshot the pristine comparison measures against.
const snapshotOf = (d: BackupsResponse): FormFields => ({
    enabled: d.config.enabled,
    intervalHours: String(d.config.intervalHours),
    keep: String(d.config.keep),
    directory: d.config.directory || "",
    encryptionEnabled: d.config.encryption?.enabled === true, // a payload without the block reads off, like the service's load
});

const sameFields = (a: FormFields, b: FormFields): boolean =>
    a.enabled === b.enabled && a.intervalHours === b.intervalHours && a.keep === b.keep && a.directory === b.directory && a.encryptionEnabled === b.encryptionEnabled;

// The partial PATCH body (the named partial-patch pattern, kept by this page's diffSettings): only fields that differ from the `loaded`
// snapshot; omitted fields keep the server's values — BackupConfigBody reads a missing field as null and
// BackupService.UpdateConfig keeps those. Matches the server record BackupConfigBody(bool?, int?, int?, string?, BackupEncryptionBody?).
type ConfigPatch = { enabled?: boolean; intervalHours?: number; keep?: number; directory?: string; encryption?: { enabled?: boolean; iterations?: number } };

function diffSettings(loaded: FormFields, f: FormFields): ConfigPatch {
    const body: ConfigPatch = {};
    if (f.enabled !== loaded.enabled) body.enabled = f.enabled;
    if (f.intervalHours !== loaded.intervalHours) body.intervalHours = parseInt(f.intervalHours, 10);
    if (f.keep !== loaded.keep) body.keep = parseInt(f.keep, 10);
    if (f.directory.trim() !== loaded.directory) body.directory = f.directory.trim();
    if (f.encryptionEnabled !== loaded.encryptionEnabled) body.encryption = { enabled: f.encryptionEnabled }; // spec #638: the toggle is the only encryption field the settings form carries — the iterations live server-side
    return body;
}

// Plan #82 item 5: inline human validation BEFORE the PATCH — the inputs' min/max don't fire outside a <form>, so
// out-of-range values used to reach BackupService.UpdateConfig and come back as a developer-toned 400 ("intervalHours
// must be 1..8760, got 0"). Same bounds in operator words; returns "" when the form can be saved.
const validateSettings = (f: FormFields): string => {
    const interval = Number(f.intervalHours);
    if (!Number.isInteger(interval) || interval < 1 || interval > 8760) return "interval must be a whole number of hours, 1 to 8760";
    const keep = Number(f.keep);
    if (!Number.isInteger(keep) || keep < 1 || keep > 100) return "keep must be a whole number of archives to keep, 1 to 100";
    const dir = f.directory.trim();
    if (dir !== "" && !/^(?:[a-z]:)?[\\/]/i.test(dir)) return "directory must be empty or an absolute path, e.g. /srv/backups";
    return "";
};

// Plan #155: `onState` feeds the Maintenance page's state strip without a second GET.
export default function BackupsPage({ onState }: { onState?: (b: BackupsResponse | null) => void }) {
    const { api, toast, store, loadBackups } = useAdmin();
    const ask = useConfirm();
    const data = store.backupsData;

    const [form, setForm] = useState<FormFields>(EMPTY_FORM);
    const [loaded, setLoaded] = useState<FormFields | null>(null); // last snapshot read from the server; null until the first payload
    const [saving, setSaving] = useState(false);
    const [creating, setCreating] = useState(false);
    const [errText, setErr] = useState("");
    // Spec #638: the passphrase — deliberately NOT part of FormFields: it is never seeded from the server, never
    // diffed, never PATCHed; it rides only the create request's body and is cleared once the archive lands.
    const [passphrase, setPassphrase] = useState("");

    useEffect(() => {
        if (!data) return;
        const snap = snapshotOf(data);
        setCreating(data.running);
        setLoaded(snap);
        // Seed on the first arrival; later refreshes re-seed only while every field still equals what the server said.
        if (loaded === null || sameFields(form, loaded)) setForm(snap);
    }, [data]); // eslint-disable-line react-hooks/exhaustive-deps

    // Load data on mount if not already present.
    useEffect(() => {
        if (!data) void loadBackups();
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    // Plan #155: the Maintenance page's strip mirrors the loaded archives.
    useEffect(() => {
        onState?.(data);
    }, [data, onState]);

    const dirty = loaded !== null && !sameFields(form, loaded);

    if (!data) {
        return (
            <Panel title="backups" subtitle="the data-directory snapshots and their retention">
                <p className="dim">loading…</p>
            </Panel>
        );
    }

    return (
        <Panel title="backups" subtitle="the data-directory snapshots and their retention">
            {/* spec #656: the intro names the sealed-archive decrypt step — restore consumes a plaintext .tar.gz, so a
                .idnetenc archive must be decrypted with its passphrase first (the deploy-run.md restore procedure). The
                plan #103 warning words ("credential dump", "as a secret") stay said exactly once, here. */}
            <p>The server snapshots its data directory on a schedule — a full credential dump, so treat every archive as a secret. Restoring one is a host-side operation, not this ui: copy the archive to the host and run <span className="mono">{"sudo idnet-server restore <archive>.tar.gz"}</span>. A sealed archive (.tar.gz.idnetenc) must be decrypted with its passphrase first — restore consumes the plaintext .tar.gz.</p>
            <details>
                <summary>What the restore does, and where archives live</summary>
                Archives are kept for the retention below and can be downloaded or deleted here. The restore stops the service,
                safety-copies the data dir, extracts the archive, fixes ownership and restarts — the server keeps writing the very
                files a restore overwrites, which is why it is run from the host, not from this ui.
            </details>
            {/* #412: a configured backup dir that is missing or unmarked (an unmounted disk) — the server keeps the
                index but refuses writes; the operator text rides GET /api/backups as directoryProblem. */}
            {data.directoryProblem ? (
                <InlineNotice id="backups-dir-problem" tone="warn" title="backup directory unavailable">
                    {data.directoryProblem}
                </InlineNotice>
            ) : null}
            <Switch id="backups-enabled" block checked={form.enabled} onChange={(v) => setForm({ ...form, enabled: v })} ariaLabel="run scheduled backups" label="run scheduled backups" />
            <Field label="interval (hours)">
                <Input type="number" min={1} max={8760} value={form.intervalHours} onChange={(e) => setForm({ ...form, intervalHours: e.target.value })} />
            </Field>
            <Field label="keep (count)">
                <Input type="number" min={1} max={100} value={form.keep} onChange={(e) => setForm({ ...form, keep: e.target.value })} />
            </Field>
            <Field label="directory (optional)">
                <Input placeholder="absolute path — default: a backups/ subdir of the data dir" value={form.directory} onChange={(e) => setForm({ ...form, directory: e.target.value })} />
            </Field>
            {/* spec #638: the opt-in encryption toggle — part of the settings form (saved via the PATCH diff);
                the passphrase field below it is create-only and never saved. */}
            <Switch id="backups-encryption" block checked={form.encryptionEnabled} onChange={(v) => setForm({ ...form, encryptionEnabled: v })} ariaLabel="encrypt new archives with a passphrase" label="encrypt new archives with a passphrase" />
            {form.encryptionEnabled ? (
                <Field label="passphrase (create now only — never saved)" htmlFor="backups-passphrase">
                    <Input id="backups-passphrase" type="password" autoComplete="new-password" placeholder="sent with the create request — stored nowhere, logged nowhere" value={passphrase} onChange={(e) => setPassphrase(e.target.value)} />
                </Field>
            ) : null}
            <ModalFooter error={errText}>
                {/* plan #125 C5: primary LAST — save settings / discard read first, the create-now primary closes the row */}
                <Button
                    variant="ghost"
                    disabled={saving}
                    onClick={() => {
                        setErr("");
                        const problem = validateSettings(form);
                        if (problem) {
                            setErr(problem); // plain words, before the round trip — the PATCH would only echo the server's 400
                            return;
                        }
                        const body = loaded === null ? {} : diffSettings(loaded, form);
                        if (Object.keys(body).length === 0) {
                            toast("nothing to save"); // the partial-patch path — an unchanged config needs no round trip
                            return;
                        }
                        setSaving(true);
                        void api("/api/backups/config", { method: "PATCH", body: JSON.stringify(body) }).then(
                            () => {
                                toast("backup settings saved");
                                // The PATCH landed — what is on screen is now what the server has: advance the snapshot so
                                // the form is pristine again and the incoming loadBackups() refresh may re-seed it.
                                setLoaded({ ...form });
                                void loadBackups();
                            },
                            (e: Error) => setErr(e.message),
                        ).finally(() => setSaving(false));
                    }}
                >
                    save settings
                </Button>
                {dirty && (
                    <Button variant="ghost" disabled={saving} title="discard unsaved edits — restore the values the server currently reports" onClick={() => loaded && setForm(loaded)}>
                        discard
                    </Button>
                )}
                <Button
                    variant="primary"
                    disabled={creating}
                    title="snapshot the data dir now" // plan #103: the full credential-dump warning lives once, in the intro — a tooltip says only the action
                    onClick={() => {
                        setErr("");
                        setCreating(true);
                        // spec #638: the passphrase rides this request's body only (the server's env seam answers
                        // when it is absent); an empty field sends no body — the server's 400 names the reason then.
                        const body = passphrase ? JSON.stringify({ passphrase }) : undefined;
                        void api<CreateBackupResult>("/api/backups", { method: "POST", body }).then(
                            (res) => {
                                toast(`backup created: ${res.backup.fileName}`);
                                setPassphrase(""); // single use — the field starts empty again
                                void loadBackups();
                            },
                            (e: Error) => {
                                setErr(e.message);
                                // A 409 "a backup is already running" says a backup IS running — keep the button disabled
                                // through it; the next running:false payload (a loadBackups() refresh, a completed SSE
                                // frame) clears it. Any other failure may re-enable the button.
                                if (!e.message.includes("already running")) setCreating(false);
                            },
                        );
                    }}
                >
                    {creating ? "creating…" : "create now"}
                </Button>
            </ModalFooter>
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
                                    <ShaCell sha={b.sha256} onCopied={() => toast("sha-256 copied")} />
                                </Td>
                                <Td className="row-actions">
                                    <a
                                        className="ghost"
                                        // dual credential slots like the SSE URL in store.tsx: ?token= serves the legacy
                                        // bare-token fallback (2FA off), ?session= passes the central session gate (2FA on).
                                        href={`/api/backups/${encodeURIComponent(b.fileName)}?token=${encodeURIComponent(String(store.token))}&session=${encodeURIComponent(String(store.token))}`}
                                        title="download the archive" // plan #103: action only — the intro carries the warning (see "create now" above)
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
        </Panel>
    );
}
