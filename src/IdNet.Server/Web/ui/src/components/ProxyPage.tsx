// Proxy tab (plans server-socks5-proxy + server-http-proxy): the SOCKS5 and HTTP proxies the server runs on its mesh IP,
// independent toggles with a status line per bound listener. Follows BackupsPage's
// form/save conventions — form state seeded from the loaded settings, one "save" that PUTs only what changed, errors in
// the .btns error line, a toast on success. The password is write-only on the wire (`hasPassword` only), so the one
// moment the full `socks5h://user:pass@ip:port` string is knowable is right after a save that set it: it is shown
// once in this component's local state (never the store) and is gone on dismiss, the next save, or leaving the tab.
// Since plan #81 task 07 the status block has a manual "refresh": nothing else re-reads /api/proxy after mount/PUT (SSE
// never touches proxy), so a bind failure or an overlay-IP change used to keep reading "listening" forever. A refresh
// re-fetches the status and re-seeds the form only while it is pristine — edited fields are never clobbered — and a
// failing refresh surfaces in the errText line like any other error. Plan #82 added pre-save inline warnings (lost
// password, missing credentials, invalid port) — the server stays the authority; a warning only says what the save cannot achieve.
// Plan #84 moved the overlay-only fact out of the middle of the intro into its own statement at the top of the #proxy-status
// block — the restriction now sits right next to the listener lines it qualifies.
// Plan #92 deduped the page: the port captions no longer repeat the listener endpoint (status line = live truth, connection
// string = copyable form), and the #proxy-once panel keeps only the hash sentence — the reset hint stays solely on #proxy-pw-hint.
// Plan #103 finished that sweep on the intro: the stale "on the server's mesh IP" fragment (#84 moved the fact) and the
// Basic-auth half-sentence (#220's line owns it) are gone — one sentence, one owner.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, CheckList, Checkbox, EmptyState, Field, Input, ModalFooter, Panel, Switch, Text } from "@idnet/ui"; // plan #155: the pages are Panels, the once-shown reveal a Panel inset
import { getProxy, putProxy } from "../api";
import type { MeshStatus, ProxyListener, ProxySettings, ProxyUpdate } from "../types";
import { useAdmin } from "../store";

const SERVER_NODE = "server"; // the server's own embedded member — never a proxy user (the server rejects it anyway)
const SERVER_NODE_SUFFIX = /^server-[0-9a-f]{8}$/; // the collision self-name form; a mere "server-" prefix (server-room) is a user device
const isServerNode = (name: string) => name.toLowerCase() === SERVER_NODE || SERVER_NODE_SUFFIX.test(name);
const PW_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"; // 64 symbols: `& 63` is unbiased, all URL-safe
const PW_LENGTH = 20;

// Crypto-random password for the Generate button — 20 chars × 6 bits = 120 bits.
export function generatePassword(): string {
    const bytes = new Uint8Array(PW_LENGTH);
    crypto.getRandomValues(bytes);
    return Array.from(bytes, (b) => PW_ALPHABET[b & 63]).join("");
}

interface Form {
    enabled: boolean;
    port: string;
    httpEnabled: boolean;
    httpPort: string;
    username: string;
    password: string; // empty = keep the current one
    allowMode: "all" | "selected";
    allowed: string[]; // nodeIdHex values
}

const formOf = (d: ProxySettings): Form => ({
    enabled: d.enabled,
    port: String(d.port),
    httpEnabled: d.httpEnabled,
    httpPort: String(d.httpPort),
    username: d.username || "",
    password: "",
    allowMode: d.allowMode,
    allowed: d.allowedDevices,
});

const sameSet = (a: string[], b: string[]): boolean => a.length === b.length && a.every((x) => b.includes(x));

// The partial PUT body: only fields that differ from the loaded settings (nulls/omitted keep the server's values).
function diff(d: ProxySettings, f: Form): ProxyUpdate {
    const body: ProxyUpdate = {};
    if (f.enabled !== d.enabled) body.enabled = f.enabled;
    if (f.port.trim() !== String(d.port)) body.port = parseInt(f.port, 10);
    if (f.httpEnabled !== d.httpEnabled) body.httpEnabled = f.httpEnabled;
    if (f.httpPort.trim() !== String(d.httpPort)) body.httpPort = parseInt(f.httpPort, 10);
    if (f.username.trim() !== (d.username || "")) body.username = f.username.trim();
    if (f.password) body.password = f.password;
    if (f.allowMode !== d.allowMode) body.allowMode = f.allowMode;
    if (!sameSet(f.allowed, d.allowedDevices)) body.allowedDevices = f.allowed;
    return body;
}

// Plan #82: inline port validity, mirroring the input's min/max and ProxyService.ValidatePort (1024..65535). A value
// that is not an integer in range turns into NaN in diff() and reaches the server as null — the old port silently
// stays. The inline warning is what makes that visible before save.
const portOk = (v: string): boolean => {
    const n = Number(v);
    return Number.isInteger(n) && n >= 1024 && n <= 65535;
};

// Plan #155: `onStatus` lets the Access page render its live state strip without a second fetch.
export default function ProxyPage({ onStatus }: { onStatus?: (p: ProxySettings | null) => void }) {
    const { api, toast, store } = useAdmin();
    const [data, setData] = useState<ProxySettings | null>(null);
    const [meshIp, setMeshIp] = useState<string | null>(null); // the bind ip while the listener is down (status has no endpoint then)
    const [form, setForm] = useState<Form | null>(null);
    // Pristine test for refresh: every edit setForms a fresh object, so the form is untouched exactly while it is
    // still the one seeded from the loaded payload. Compared by identity — never through `data`, which the operator's
    // edits were never part of.
    const seededForm = useRef<Form | null>(null);
    const [saving, setSaving] = useState(false);
    const [refreshing, setRefreshing] = useState(false);
    const [errText, setErr] = useState("");
    const [once, setOnce] = useState<string | null>(null); // the full credential string — shown once after a password save

    useEffect(() => {
        void getProxy(api).then(
            (d) => {
                const f = formOf(d);
                setData(d);
                setForm(f);
                seededForm.current = f;
            },
            (e: Error) => setErr(e.message),
        );
        void api<MeshStatus>("/api/server/mesh").then(
            (m) => setMeshIp(m?.overlayIp || null),
            () => {}, // best effort — the connection string falls back to a placeholder host
        );
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    // Plan #120 control diet: the proxies carry no SSE event, so re-read their status when the tab regains focus /
    // visibility (the operator just switched back). The hook sits above the loading guard below so the hook count stays
    // stable, and calls the latest `refresh` through a ref. The manual "refresh" control stays for an immediate pull
    // while the tab is already open — this complements it, it does not hide the capability.
    const refreshRef = useRef<() => void>(() => {});
    useEffect(() => {
        const onVisible = () => {
            if (document.visibilityState === "visible") refreshRef.current();
        };
        document.addEventListener("visibilitychange", onVisible);
        return () => document.removeEventListener("visibilitychange", onVisible);
    }, []);

    // Plan #155: the Access page's state strip mirrors the loaded settings without a second GET.
    useEffect(() => {
        onStatus?.(data);
    }, [data, onStatus]);

    if (!data || !form) {
        return (
            <Panel title="proxies" subtitle="one username and password for both listeners">
                {errText ? <p className="error">{errText}</p> : <p className="dim">loading…</p>}
            </Panel>
        );
    }

    const st = data.status;
    // the endpoint of one bound listener, or a placeholder built from the mesh ip while it is down (status has none then)
    const epOf = (protocol: ProxyListener["protocol"], port: number): string =>
        st.listeners.find((l) => l.protocol === protocol)?.endpoint || `${meshIp || "<server-mesh-ip>"}:${port}`;
    const socksEp = epOf("socks5", data.port);
    const httpEp = epOf("http", data.httpPort);
    const user = data.username || "";
    const statusLineFor = (protocol: ProxyListener["protocol"], label: string, enabled: boolean): string => {
        const l = st.listeners.find((x) => x.protocol === protocol);
        if (l) return `${label}: listening on ${l.endpoint} · ${l.activeConnections} active`;
        // the shared reason belongs only to an ENABLED-but-unbound protocol — a disabled one is simply stopped
        return enabled && st.state === "unavailable" ? `${label}: unavailable — ${st.reason || "unknown reason"}` : `${label}: stopped`;
    };
    const devices = store.clients.filter((c) => !c.revoked && !isServerNode(c.name) && c.nodeIdHex);
    const toggleDevice = (id: string, on: boolean) =>
        setForm({ ...form, allowed: on ? [...form.allowed, id] : form.allowed.filter((x) => x !== id) });
    // Plan #82: the server rejects enabling a protocol without username+password (ProxyService), but only after save.
    // This mirrors its rule over the form — the loaded hasPassword OR a freshly typed password counts as a password.
    const noCredentials = !form.username.trim() || (!data.hasPassword && !form.password);

    // Re-read the live status (plan #81: bind failures and overlay-IP changes are invisible otherwise). Only a
    // pristine form re-seeds from the new payload — an edited one is kept, the same rule the backups form gets.
    const refresh = () => {
        setErr("");
        setRefreshing(true);
        const pristine = form === seededForm.current;
        void Promise.all([
            getProxy(api),
            api<MeshStatus>("/api/server/mesh").then(
                (m) => m?.overlayIp || null,
                () => null, // best effort, like the mount probe — a failed one keeps the current placeholder host
            ),
        ]).then(
            ([d, ip]) => {
                setData(d);
                if (ip) setMeshIp(ip);
                if (pristine) {
                    const f = formOf(d);
                    setForm(f);
                    seededForm.current = f;
                }
            },
            (e: Error) => setErr(e.message), // a failing refresh says so — never a silent no-op
        ).finally(() => setRefreshing(false));
    };
    refreshRef.current = refresh; // keep the visibility effect above pointed at the latest closure (refresh is defined below the loading guard)

    const save = () => {
        setErr("");
        const body = diff(data, form);
        if (Object.keys(body).length === 0) {
            toast("nothing to save");
            return;
        }
        setSaving(true);
        setOnce(null);
        void putProxy(api, body).then(
            (d) => {
                const f = formOf(d); // also clears the typed password — it never outlives the save
                setData(d);
                setForm(f);
                seededForm.current = f;
                toast("proxy settings saved");
                if (body.password) {
                    // the one-time reveal is about the SOCKS string — HTTP clients get their env-var hint below, without a password in it
                    const ep = d.status.listeners.find((l) => l.protocol === "socks5")?.endpoint || `${meshIp || "<server-mesh-ip>"}:${d.port}`;
                    setOnce(`socks5h://${encodeURIComponent(d.username || "")}:${encodeURIComponent(body.password)}@${ep}`);
                }
            },
            (e: Error) => setErr(e.message),
        ).finally(() => setSaving(false));
    };

    return (
        <Panel title="proxies" subtitle="one username and password for both listeners">
            {/* plan #103: the intro says what the proxies are and how to point at them; the Basic-auth fact reads once on
                its own line under the connection strings, the mesh-only fact once on #proxy-overlay-note below. */}
            <p id="proxy-intro">
                A SOCKS5 and an HTTP proxy: mesh devices reach the public internet through the server
                without switching their exit node. Use <code>socks5h://</code> so names resolve on the server; for HTTP set{" "}
                <code>http_proxy</code>/<code>https_proxy</code>.
            </p>
            <div id="proxy-status" className={st.state === "unavailable" ? "warn" : "dim"}>
                <p id="proxy-overlay-note">The proxies are available only inside the mesh (overlay address).</p>
                <p id="proxy-status-socks5">{statusLineFor("socks5", "SOCKS5", data.enabled)}</p>
                <p id="proxy-status-http">{statusLineFor("http", "HTTP", data.httpEnabled)}</p>
            </div>
            <p className="dim">
                <Button variant="ghost" id="proxy-refresh" disabled={refreshing} onClick={refresh}>
                    {refreshing ? "refreshing…" : "refresh"}
                </Button>{" "}
                {"re-reads the listener status — unsaved edits stay put"}
            </p>
            {user && (
                <>
                    <p>
                        <span className="mono" id="proxy-conn">{`socks5h://${encodeURIComponent(user)}@${socksEp}`}</span>
                    </p>
                    <p id="proxy-http-hint">
                        <Text tone="mono">{`HTTP_PROXY=http://${encodeURIComponent(user)}@${httpEp}`}</Text>{" "}
                        <br />
                        <Text tone="mono">{`HTTPS_PROXY=http://${encodeURIComponent(user)}@${httpEp}`}</Text>
                    </p>
                    <p className="dim">For the HTTP proxy the browser or app asks for the username and password (Basic auth).</p>
                </>
            )}
            {once && (
                <Panel inset id="proxy-once" title="new credentials — shown once">
                    <div className="mesh-url-row rows-grid">
                        <span className="mono row-label" id="proxy-once-url">{once}</span>
                        <div className="row-cell">
                            <Button variant="ghost" onClick={() => void navigator.clipboard.writeText(once).then(() => toast("connection string copied"))}>
                                copy
                            </Button>
                            <Button variant="ghost" onClick={() => setOnce(null)}>
                                dismiss
                            </Button>
                        </div>
                    </div>
                    <p className="dim">{"The server keeps only a hash — this string cannot be shown again."}</p>
                </Panel>
            )}
            {/* plan #155: the boolean settings are kit Switches (the client's settings convention), not checkboxes */}
            <Switch
                id="proxy-enabled"
                block
                checked={form.enabled}
                onChange={(v) => setForm({ ...form, enabled: v })}
                ariaLabel="run the SOCKS5 proxy"
                label="run the SOCKS5 proxy"
            />
            {form.enabled && noCredentials && (
                <p className="warn" id="proxy-credentials-warning">
                    {"a username and a password are required — saving now will not start the proxy."}
                </p>
            )}
            <Field label="SOCKS5 port">
                <Input type="number" id="proxy-port" min={1024} max={65535} value={form.port} onChange={(e) => setForm({ ...form, port: e.target.value })} />
            </Field>
            {form.enabled && !portOk(form.port) && (
                <p className="warn" id="proxy-port-warning">
                    {"the port must be a whole number between 1024 and 65535."}
                </p>
            )}
            <Switch
                id="proxy-http-enabled"
                block
                checked={form.httpEnabled}
                onChange={(v) => setForm({ ...form, httpEnabled: v })}
                ariaLabel="run the HTTP proxy"
                label="run the HTTP proxy"
            />
            {form.httpEnabled && noCredentials && (
                <p className="warn" id="proxy-http-credentials-warning">
                    {"a username and a password are required — saving now will not start the proxy."}
                </p>
            )}
            <Field label="HTTP port">
                <Input type="number" id="proxy-http-port" min={1024} max={65535} value={form.httpPort} onChange={(e) => setForm({ ...form, httpPort: e.target.value })} />
            </Field>
            {form.httpEnabled && !portOk(form.httpPort) && (
                <p className="warn" id="proxy-http-port-warning">
                    {"the port must be a whole number between 1024 and 65535."}
                </p>
            )}
            <Field label="username">
                <Input id="proxy-username" autoComplete="off" value={form.username} onChange={(e) => setForm({ ...form, username: e.target.value })} />
            </Field>
            <Field label={<>{"password "}{data.hasPassword ? <Badge id="proxy-pw-set">password set</Badge> : <Badge tone="err">no password</Badge>}</>}>
                <div className="mesh-url-row">
                    <Input
                        id="proxy-password"
                        autoComplete="new-password"
                        placeholder={data.hasPassword ? "leave empty to keep the current password" : "at least 12 characters"}
                        value={form.password}
                        onChange={(e) => setForm({ ...form, password: e.target.value })}
                    />
                    <Button variant="ghost" id="proxy-generate" title="fill in a random 20-character password" onClick={() => setForm({ ...form, password: generatePassword() })}>
                        generate
                    </Button>
                </div>
            </Field>
            <p className="dim" id="proxy-pw-hint">
                {"forgot the password? just save a new one — the server never asks for the previous password, saving replaces it."}
            </p>
            <Field label="allowed devices">
                <Checkbox bare type="radio" name="proxy-mode" checked={form.allowMode === "all"} onChange={() => setForm({ ...form, allowMode: "all" })}>
                    {" every active device"}
                </Checkbox>
                <Checkbox bare type="radio" name="proxy-mode" id="proxy-mode-selected" checked={form.allowMode === "selected"} onChange={() => setForm({ ...form, allowMode: "selected" })}>
                    {" only the devices checked below"}
                </Checkbox>
            </Field>
            {form.allowMode === "selected" && (
                // plan #155: the list is the kit CheckList primitive (a responsive grid of checkbox lines); it keeps
                // the #proxy-devices id the tests walk, and no page CSS places the rows.
                <CheckList id="proxy-devices">
                    {devices.length === 0 ? (
                        <EmptyState>no devices yet.</EmptyState>
                    ) : (
                        devices.map((c) => (
                            <Checkbox bare key={c.nodeIdHex!} checked={form.allowed.includes(c.nodeIdHex!)} onChange={(e) => toggleDevice(c.nodeIdHex!, e.target.checked)}>
                                {" " + c.name}
                            </Checkbox>
                        ))
                    )}
                </CheckList>
            )}
            <ModalFooter error={errText}>
                <Button variant="primary" id="proxy-save" disabled={saving} onClick={save}>
                    {saving ? "saving…" : "save"}
                </Button>
            </ModalFooter>
        </Panel>
    );
}
