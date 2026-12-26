// The "server access" card (spec #236 task 04): the three /api/settings surfaces the Web UI edits, stacked under the
// mesh-access card on the Overview tab — where this server LISTENS (bind), WHICH PROXIES it BELIEVES (trust-proxy), and
// WHAT IT ANNOUNCES about itself (public-IP pin). One section per endpoint, each with its own load, save and inline
// error line: the server answers every bad write with its own `bad '<field>' — …` text, and the card shows that text
// verbatim — it never re-quotes the validation rules (the 400 wording IS the copy).
// Kit primitives only (plan #155 design rule 3): Panel/Field/Input/Button/ModalFooter/Switch/Badge/OrderedListEditor/
// InlineNotice from @idnet/ui — the trust list rides OrderedListEditor (the client's forwarder-chain primitive).
// Section-level load failures (503 "settings are not wired on this server" on bare test hosts) read as one dim line
// inside their own section; the card itself never blanks.
import { useEffect, useState } from "react";
import { Badge, Button, Field, InlineNotice, Input, ModalFooter, OrderedListEditor, Panel, Text } from "@idnet/ui";
import {
    getBindSettings,
    getPublicIp,
    getTrustProxy,
    putBindSettings,
    putPublicIp,
    putTrustProxy,
} from "../api";
import type { ApiFn } from "../api";
import type { ServerAddress } from "../types";
import { useAdmin } from "../store";

// Each section's mount-time GET; an error message parks in `reason` and renders as the section's dim line. `replace`
// installs an answer the section already holds — a PUT that answers the GET body (#427) — without a re-GET.
function useSection<T>(load: (api: ApiFn) => Promise<T>): { data: T | null; reason: string | null; reload: () => void; replace: (d: T) => void } {
    const { api } = useAdmin();
    const [data, setData] = useState<T | null>(null);
    const [reason, setReason] = useState<string | null>(null);
    const [rev, setRev] = useState(0);
    useEffect(() => {
        let live = true;
        void load(api).then(
            (d) => {
                if (!live) return;
                setData(d);
                setReason(null);
            },
            // A rejected token shows itself in the gate (the card's siblings' pattern); anything else parks as the reason.
            (e: Error) => {
                if (live && !String(e.message).includes("unauthorized")) setReason(String(e.message));
            },
        );
        return () => {
            live = false;
        };
        // `load` is the caller-supplied section getter — every caller passes a module-level import (stable), so
        // listing it keeps the re-run condition what it was; a future caller passing a fresh closure re-probes, which is the honest reading.
    }, [api, rev, load]);
    return { data, reason, reload: () => setRev((r) => r + 1), replace: (d: T) => { setData(d); setReason(null); } };
}

const sectionLine = (reason: string | null) => <p className="dim">{reason ?? "…"}</p>;

// ---- bind address ---------------------------------------------------------------------------------------------
// GET/PUT /api/settings/bind. Kestrel binds at construction and cannot rebind, so PUT answers 204: after a save the
// section re-GETs, and a differing saved value surfaces as the restart notice — the honest state, not a fake success.
function BindSection() {
    const { api, toast } = useAdmin();
    const { data, reason, reload } = useSection(getBindSettings);
    const [host, setHost] = useState("");
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        if (data && !saving) setHost(data.host); // re-seed only while pristine — an edit is never clobbered by the re-GET
    }, [data]); // eslint-disable-line react-hooks/exhaustive-deps

    const save = () => {
        setErr("");
        setSaving(true);
        const body = host.trim() === "" ? null : host.trim();
        void putBindSettings(api, body)
            .then(() => {
                toast(body === null ? "bind cleared — the next start binds loopback again" : `bind saved — ${body ?? ""} after the next restart`);
                reload();
            })
            .catch((e: Error) => setErr(e.message)) // the server's `bad 'host' — expected an IP literal …` wording, verbatim
            .finally(() => setSaving(false));
    };

    if (!data) return sectionLine(reason);
    const dirty = host.trim() !== data.host;
    return (
        <>
            <p id="bind-effective">
                running on <Text tone="mono">{data.effectiveHost}</Text>
            </p>
            {data.bindError ? (
                <InlineNotice id="bind-failed" tone="err" title="bind failed">
                    {`could not listen on the saved ${data.host}: ${data.bindError} — serving on ${data.effectiveHost} instead. Fix or clear the bind address on this card, then restart.`}
                </InlineNotice>
            ) : (
                data.restartRequired && (
                    <InlineNotice id="bind-restart" tone="warn" title="restart required">
                        {`the saved ${data.host} is served after the next start — this process keeps listening on ${data.effectiveHost} until then (a running web host cannot rebind).`}
                    </InlineNotice>
                )
            )}
            <Field label="bind address (IP literal)">
                <Input
                    id="bind-input"
                    placeholder="127.0.0.1"
                    value={host}
                    disabled={saving}
                    onChange={(e) => setHost(e.target.value)}
                />
            </Field>
            <p className="dim" id="bind-hint">
                an IP the admin ui should listen on — blank restores the loopback default at the next start. Loopback is the safe bind:
                reach it over ssh -L; a wider bind wants TLS and two-factor in front.
            </p>
            <ModalFooter error={errText} errorId="bind-error">
                <Button id="bind-save" variant="primary" disabled={saving || !dirty} onClick={save}>
                    {saving ? "saving…" : "save"}
                </Button>
            </ModalFooter>
        </>
    );
}

// ---- trust proxy -----------------------------------------------------------------------------------------------
// GET/PUT /api/settings/trust-proxy. The list is edited locally and PUT as a whole (the endpoint validates the whole
// list before anything moves and swaps the snapshot live). While IDNET_WEB_TRUST_PROXY pins the process the controls
// disable and the notice names the env — the list shown is what the process trusts, and editing here would persist
// without taking effect until the env is removed.
function TrustProxySection() {
    const { api, toast } = useAdmin();
    const { data, reason, replace } = useSection(getTrustProxy);
    const [entries, setEntries] = useState<string[]>([]);
    const [draft, setDraft] = useState("");
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        if (data && !saving && draft === "") setEntries(data.entries); // pristine re-seed (the card's pattern)
    }, [data]); // eslint-disable-line react-hooks/exhaustive-deps

    if (!data) return sectionLine(reason);
    const pinned = data.source === "env";
    const dirty = !pinned && (entries.length !== data.entries.length || entries.some((e, i) => e !== data.entries[i]));

    const add = () => {
        const v = draft.trim();
        if (v === "") return;
        setEntries((list) => (list.includes(v) ? list : [...list, v]));
        setDraft("");
    };

    const save = () => {
        setErr("");
        setSaving(true);
        void putTrustProxy(api, entries)
            .then((d) => {
                replace(d); // the PUT answers the GET body (#427): the answer IS the saved list, so the dirty check compares against what the server now trusts
                setEntries(d.entries);
                toast("trust list saved — in effect from the next request");
            })
            .catch((e: Error) => setErr(e.message)) // trust-proxy: '<entry>' is neither an IP address nor an IP/CIDR network
            .finally(() => setSaving(false));
    };

    return (
        <>
            <p className="dim">
                run behind a reverse proxy? its forwarded headers are trusted only from these addresses — login lockout and join links then key on the
                real client. Empty: forwarded headers are never trusted.
            </p>
            {pinned && (
                <InlineNotice id="trust-env" tone="warn" title="pinned by the environment">
                    {"IDNET_WEB_TRUST_PROXY overrides this list for the whole process — the entries above are what it trusts. Remove the env var and restart to manage the list here."}
                </InlineNotice>
            )}
            <OrderedListEditor
                items={entries}
                ariaLabel="trusted proxy addresses"
                getKey={(e) => e}
                onRemove={pinned ? undefined : (i) => setEntries((list) => list.filter((_, j) => j !== i))}
                renderItem={(e) => <Text tone="mono">{e}</Text>}
                empty={<span className="dim" id="trust-none">nothing trusted — forwarded headers are ignored</span>}
            />
            <Field label="add entry (IP or CIDR)" id="trust-add-row">
                <Input
                    id="trust-add-input"
                    placeholder="10.0.0.0/24"
                    value={draft}
                    disabled={saving || pinned}
                    onChange={(e) => setDraft(e.target.value)}
                    onKeyDown={(e) => {
                        if (e.key === "Enter") {
                            e.preventDefault();
                            add();
                        }
                    }}
                />
                <Button id="trust-add" variant="ghost" disabled={saving || pinned || draft.trim() === ""} onClick={add}>
                    add
                </Button>
            </Field>
            <ModalFooter error={errText} errorId="trust-error">
                <Button id="trust-save" variant="primary" disabled={saving || !dirty} onClick={save}>
                    {saving ? "saving…" : "save"}
                </Button>
            </ModalFooter>
        </>
    );
}

// ---- public-IP pin ---------------------------------------------------------------------------------------------
// GET/PUT /api/settings/public-ip (the pin itself) beside GET /api/server/address (the EFFECTIVE host + how it was
// found: pin | http | none) — the same answer the add-device card reads. PUT applies live (join links and
// new configs carry the pin from the response on); clearing hands the address back to auto-detection, and the hint
// says so before the operator presses clear.
function PublicIpSection() {
    const { api, toast } = useAdmin();
    const { data, reason, reload } = useSection(getPublicIp);
    const [addr, setAddr] = useState<ServerAddress | null>(null);
    const [addrRev, setAddrRev] = useState(0);
    const [ip, setIp] = useState("");
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        // The EFFECTIVE address rides its own endpoint (the same GET the add-device card reads); refetched on mount
        // and after every save — a set pins live, a clear hands the answer back to auto-detection immediately.
        let live = true;
        void api<ServerAddress>("/api/server/address").then(
            (a) => {
                if (live) setAddr(a);
            },
            () => {},
        );
        return () => {
            live = false;
        };
    }, [api, addrRev]);

    useEffect(() => {
        if (data && !saving) setIp(data.ip ?? "");
    }, [data]); // eslint-disable-line react-hooks/exhaustive-deps

    if (!data) return sectionLine(reason);
    const dirty = ip.trim() !== (data.ip ?? "");

    const save = () => {
        setErr("");
        setSaving(true);
        const body = ip.trim() === "" ? null : ip.trim();
        void putPublicIp(api, body)
            .then((d) => {
                setIp(d.ip ?? "");
                toast(body === null ? "pin cleared — auto-detection resumes" : `public address pinned to ${body}`);
                reload();
                setAddrRev((r) => r + 1);
            })
            .catch((e: Error) => setErr(e.message)) // bad 'ip' — expected an IPv4 address (e.g. "203.0.113.9")
            .finally(() => setSaving(false));
    };

    return (
        <>
            <p className="dim">the WAN address stamped into new client configs and join links.</p>
            <p id="pin-effective">
                {addr === null ? (
                    <span className="dim">…</span>
                ) : (
                    <>
                        <Text tone="mono">{addr.host ?? "not detected"}</Text> <Badge>{"source: " + addr.source}</Badge>
                    </>
                )}
            </p>
            <p className="dim" id="pin-state">
                {data.ip === null || data.ip === undefined ? (
                    "no pin — the address above comes from auto-detection"
                ) : (
                    <>
                        pinned by <Badge>{"source: " + data.source}</Badge>{" "}
                        {data.source === "env" && "— IDNET_PUBLIC_IP seeds it at every start; saving replaces it for this process only"}
                    </>
                )}
            </p>
            <Field label="public IPv4 pin">
                <Input id="pin-input" placeholder="203.0.113.9" value={ip} disabled={saving} onChange={(e) => setIp(e.target.value)} />
            </Field>
            <p className="dim" id="pin-hint">
                an IPv4 the mesh can dial (CGNAT or LAN addresses are pinnable on purpose). Clearing resumes auto-detection — join links and new
                configs switch to the detected address.
            </p>
            <ModalFooter error={errText} errorId="pin-error">
                <Button id="pin-clear" variant="ghost" disabled={saving || data.ip === null || data.ip === undefined} onClick={() => setIp("")}>
                    clear
                </Button>
                <Button id="pin-save" variant="primary" disabled={saving || !dirty} onClick={save}>
                    {saving ? "saving…" : "save"}
                </Button>
            </ModalFooter>
        </>
    );
}

export default function ServerAccessCard() {
    return (
        <Panel id="server-access" title="server access" subtitle="where this server listens, what proxies it trusts, and what it announces">
            <h3>bind address</h3>
            <BindSection />
            <h3>trusted proxies</h3>
            <TrustProxySection />
            <h3>public address</h3>
            <PublicIpSection />
        </Panel>
    );
}
