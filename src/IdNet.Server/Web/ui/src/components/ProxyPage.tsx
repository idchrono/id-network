// Proxy tab (plan server-socks5-proxy step 5): the SOCKS5 proxy the server runs on its mesh IP. Follows BackupsPage's
// form/save conventions — form state seeded from the loaded settings, one "save" that PUTs only what changed, errors in
// the .btns error line, a toast on success. The password is write-only on the wire (`hasPassword` only), so the one
// moment the full `socks5h://user:pass@ip:port` string is knowable is right after a save that set it: it is shown
// once in this component's local state (never the store) and is gone on dismiss, the next save, or leaving the tab.
import { useEffect, useState } from "react";
import { getProxy, putProxy } from "../api";
import type { MeshStatus, ProxySettings, ProxyUpdate } from "../types";
import { useAdmin } from "../store";

const EXIT_NODE = "exit-node"; // the server's own embedded member — never a proxy user (the server rejects it anyway)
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
    username: string;
    password: string; // empty = keep the current one
    allowMode: "all" | "selected";
    allowed: string[]; // nodeIdHex values
}

const formOf = (d: ProxySettings): Form => ({
    enabled: d.enabled,
    port: String(d.port),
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
    if (f.username.trim() !== (d.username || "")) body.username = f.username.trim();
    if (f.password) body.password = f.password;
    if (f.allowMode !== d.allowMode) body.allowMode = f.allowMode;
    if (!sameSet(f.allowed, d.allowedDevices)) body.allowedDevices = f.allowed;
    return body;
}

export default function ProxyPage() {
    const { api, toast, store } = useAdmin();
    const [data, setData] = useState<ProxySettings | null>(null);
    const [meshIp, setMeshIp] = useState<string | null>(null); // the bind ip while the listener is down (status has no endpoint then)
    const [form, setForm] = useState<Form | null>(null);
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");
    const [once, setOnce] = useState<string | null>(null); // the full credential string — shown once after a password save

    useEffect(() => {
        void getProxy(api).then(
            (d) => {
                setData(d);
                setForm(formOf(d));
            },
            (e: Error) => setErr(e.message),
        );
        void api<MeshStatus>("/api/server/mesh").then(
            (m) => setMeshIp(m?.overlayIp || null),
            () => {}, // best effort — the connection string falls back to a placeholder host
        );
    }, []); // eslint-disable-line react-hooks/exhaustive-deps

    if (!data || !form) {
        return (
            <div className="card page">
                <h2>proxy</h2>
                {errText ? <p className="error">{errText}</p> : <p className="dim">loading…</p>}
            </div>
        );
    }

    const st = data.status;
    const endpoint = st.endpoint || `${meshIp || "<server-mesh-ip>"}:${data.port}`;
    const user = data.username || "";
    const statusText =
        st.state === "listening"
            ? `Listening on ${st.endpoint} · ${st.activeConnections} active`
            : st.state === "unavailable"
              ? `Unavailable: ${st.reason || "unknown reason"}`
              : "Stopped";
    const devices = store.clients.filter((c) => !c.revoked && c.name !== EXIT_NODE && c.nodeIdHex);
    const toggleDevice = (id: string, on: boolean) =>
        setForm({ ...form, allowed: on ? [...form.allowed, id] : form.allowed.filter((x) => x !== id) });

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
                setData(d);
                setForm(formOf(d)); // also clears the typed password — it never outlives the save
                toast("proxy settings saved");
                if (body.password) {
                    const ep = d.status.endpoint || `${meshIp || "<server-mesh-ip>"}:${d.port}`;
                    setOnce(`socks5h://${encodeURIComponent(d.username || "")}:${encodeURIComponent(body.password)}@${ep}`);
                }
            },
            (e: Error) => setErr(e.message),
        ).finally(() => setSaving(false));
    };

    return (
        <div className="card page">
            <h2>proxy</h2>
            <p>
                A SOCKS5 proxy on the server's mesh IP: mesh devices reach the public internet through the server without
                switching their exit node. It listens only on the overlay address, needs a username and password, and admits
                only the devices allowed below. Use <code>socks5h://</code> so names resolve on the server.
            </p>
            <p id="proxy-status" className={st.state === "unavailable" ? "warn" : "dim"}>
                {statusText}
            </p>
            {user && (
                <p>
                    <span className="mono" id="proxy-conn">{`socks5h://${encodeURIComponent(user)}@${endpoint}`}</span>
                </p>
            )}
            {once && (
                <div className="mesh-card" id="proxy-once">
                    <h2>new credentials — shown once</h2>
                    <div className="mesh-url-row">
                        <span className="mono" id="proxy-once-url">{once}</span>
                        <button className="ghost" onClick={() => void navigator.clipboard.writeText(once).then(() => toast("connection string copied"))}>
                            copy
                        </button>
                        <button className="ghost" onClick={() => setOnce(null)}>
                            dismiss
                        </button>
                    </div>
                    <p className="dim">The server keeps only a hash — this string cannot be shown again.</p>
                </div>
            )}
            <div className="check">
                <label className="inline">
                    <input type="checkbox" className="check" id="proxy-enabled" checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} />
                    {" run the proxy"}
                </label>
            </div>
            <div className="field">
                <label>port</label>
                <input type="number" id="proxy-port" min={1024} max={65535} value={form.port} onChange={(e) => setForm({ ...form, port: e.target.value })} />
            </div>
            <div className="field">
                <label>username</label>
                <input id="proxy-username" autoComplete="off" value={form.username} onChange={(e) => setForm({ ...form, username: e.target.value })} />
            </div>
            <div className="field">
                <label>
                    {"password "}
                    {data.hasPassword ? <span className="badge" id="proxy-pw-set">password set</span> : <span className="badge rev">no password</span>}
                </label>
                <div className="mesh-url-row">
                    <input
                        id="proxy-password"
                        autoComplete="new-password"
                        placeholder={data.hasPassword ? "leave empty to keep the current password" : "at least 12 characters"}
                        value={form.password}
                        onChange={(e) => setForm({ ...form, password: e.target.value })}
                    />
                    <button className="ghost" id="proxy-generate" title="fill in a random 20-character password" onClick={() => setForm({ ...form, password: generatePassword() })}>
                        generate
                    </button>
                </div>
            </div>
            <div className="field">
                <label>allowed devices</label>
                <label className="inline">
                    <input type="radio" className="check" name="proxy-mode" checked={form.allowMode === "all"} onChange={() => setForm({ ...form, allowMode: "all" })} />
                    {" every active device"}
                </label>
                <label className="inline">
                    <input type="radio" className="check" name="proxy-mode" id="proxy-mode-selected" checked={form.allowMode === "selected"} onChange={() => setForm({ ...form, allowMode: "selected" })} />
                    {" only the devices checked below"}
                </label>
            </div>
            {form.allowMode === "selected" && (
                <div className="field" id="proxy-devices">
                    {devices.length === 0 ? (
                        <p className="dim">no devices yet.</p>
                    ) : (
                        devices.map((c) => (
                            <label className="inline" key={c.nodeIdHex!}>
                                <input
                                    type="checkbox"
                                    className="check"
                                    checked={form.allowed.includes(c.nodeIdHex!)}
                                    onChange={(e) => toggleDevice(c.nodeIdHex!, e.target.checked)}
                                />
                                {" " + c.name}
                            </label>
                        ))
                    )}
                </div>
            )}
            <div className="btns">
                <button className="primary" id="proxy-save" disabled={saving} onClick={save}>
                    {saving ? "saving…" : "save"}
                </button>
                <p className="error">{errText}</p>
            </div>
        </div>
    );
}
