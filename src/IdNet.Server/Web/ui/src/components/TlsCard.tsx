// The TLS card (spec #640): the built-in https the admin serves with the operator's OWN PEM certificate — no ACME, no
// public :443/:80, the same web port and bind as the plain-http listener. Restart-applied like the bind setting: a
// running Kestrel cannot swap its scheme live, so the toggle PUTs {enabled} (204) and the card re-GETs to show
// restartRequired until the next start — where the pair is validated fail-closed (a missing/unparseable/expired
// certificate refuses the boot, never a silent http fallback). The card shows the status, the loaded certificate's
// subject + expiry (with the server's 14-day Warn mirrored as a notice), and the resolved cert/key paths. Kit
// primitives only (plan #155 design rule 3): Panel/Switch/Badge/InlineNotice/Text/ModalFooter from @idnet/ui.
import { useEffect, useState } from "react";
import { Badge, InlineNotice, ModalFooter, Panel, Switch, Text } from "@idnet/ui";
import { getTlsSettings, putTlsSettings } from "../api";
import type { TlsSettings } from "../api";
import { useAdmin } from "../store";

// The server's daily expiry recheck window (TlsSettings.ExpiryWarnDays) — the card mirrors it so the operator sees
// the same runway the Warn gives: inside 14 days (or past) the expiry line + notice turn warn/err.
const EXPIRY_WARN_DAYS = 14;

interface Expiry {
    tone: "warn" | "err";
    label: string;
    days: number;
}

function expiryInfo(notAfterUtc: string | undefined): Expiry | null {
    if (!notAfterUtc) return null;
    const days = Math.ceil((Date.parse(notAfterUtc) - Date.now()) / 86_400_000);
    if (days < 0) return { tone: "err", label: `expired ${-days} day(s) ago`, days };
    if (days <= EXPIRY_WARN_DAYS) return { tone: "warn", label: `expires in ${days} day(s)`, days };
    return null; // healthy — more than the Warn window out
}

export default function TlsCard() {
    const { api, toast } = useAdmin();
    const [data, setData] = useState<TlsSettings | null>(null); // GET /api/settings/tls on mount + after every save
    const [reason, setReason] = useState<string | null>(null); // a section-level load failure parks here (the card never blanks)
    const [rev, setRev] = useState(0);
    const [saving, setSaving] = useState(false);
    const [errText, setErr] = useState("");

    useEffect(() => {
        let live = true;
        void getTlsSettings(api).then(
            (d) => {
                if (!live) return;
                setData(d);
                setReason(null);
            },
            // A rejected token shows itself in the gate (the siblings' pattern); anything else parks as the reason.
            (e: Error) => {
                if (live && !String(e.message).includes("unauthorized")) setReason(String(e.message));
            },
        );
        return () => {
            live = false;
        };
    }, [api, rev]);

    const toggle = (enabled: boolean) => {
        setErr("");
        setSaving(true);
        void putTlsSettings(api, enabled)
            .then(() => {
                // The 204 cannot echo anything — the re-GET answers the new saved state, and a saved-vs-serving diff
                // surfaces as the restart notice (the honest state, not a fake success).
                toast(enabled ? "tls enabled — it serves https after the next restart" : "tls disabled — it serves plain http after the next restart");
                setRev((r) => r + 1);
            })
            .catch((e: Error) => setErr(e.message)) // the server's bad-'enabled' wording, verbatim
            .finally(() => setSaving(false));
    };

    if (!data) {
        return (
            <Panel id="tls" title="transport security" subtitle="built-in https for the admin ui, served with the operator's own certificate">
                <p className="dim">{reason ?? "…"}</p>
            </Panel>
        );
    }

    const expiry = expiryInfo(data.notAfterUtc);
    const certLine = data.serving && data.subject != null;

    return (
        <Panel id="tls" title="transport security" subtitle="built-in https for the admin ui, served with the operator's own certificate">
            <p id="tls-status">
                {data.serving ? (
                    <>
                        serving <Badge tone="accent">https</Badge> on the web port — the admin code and TOTP codes ride the encrypted transport
                    </>
                ) : (
                    <>
                        serving <Badge tone="warn">plain http</Badge> — the admin code and TOTP codes travel unencrypted
                    </>
                )}
            </p>

            {certLine && (
                <p id="tls-cert">
                    certificate <Text tone="mono">{data.subject}</Text>
                    {data.notAfterUtc != null && (
                        <>
                            {" "}
                            — expires <Text tone="mono">{data.notAfterUtc.slice(0, 10)}</Text>
                            {expiry != null && (
                                <>
                                    {" "}
                                    (<Text tone="warn">{expiry.label}</Text>)
                                </>
                            )}
                        </>
                    )}
                </p>
            )}

            {expiry != null && certLine && (
                <InlineNotice id="tls-expiry" tone={expiry.tone} title={expiry.tone === "err" ? "certificate expired" : "certificate expiring soon"}>
                    {expiry.tone === "err"
                        ? `the certificate expired — renew it and restart: the next start refuses the pair (fail closed), and clients already refuse an expired certificate.`
                        : `the certificate expires within ${EXPIRY_WARN_DAYS} days — renew it and restart; the server Warns daily inside this window. There is no automatic renewal.`}
                </InlineNotice>
            )}

            {(data.certPath != null || data.keyPath != null) && (
                <p id="tls-paths" className="dim">
                    certificate <Text tone="mono">{data.certPath}</Text>
                    {" · "}key <Text tone="mono">{data.keyPath}</Text>
                </p>
            )}

            {data.restartRequired && (
                <InlineNotice id="tls-restart" tone="warn" title="restart required">
                    {data.enabled
                        ? "tls is enabled — the next start serves https on the web port; this process keeps serving plain http until then (a running web host cannot swap its scheme live)."
                        : "tls is disabled — the next start serves plain http; this process keeps serving https until then."}
                </InlineNotice>
            )}

            <p className="dim" id="tls-hint">
                {data.serving || data.enabled
                    ? "the certificate is yours to renew — replace the PEM pair at the paths above and restart."
                    : "place a PEM certificate + key at the paths above (or set tls.certPath / tls.keyPath), then enable: the pair is validated at the next start, and a missing, unparseable or expired pair refuses the boot rather than falling back to http."}
            </p>

            <ModalFooter error={errText} errorId="tls-error">
                <Switch
                    id="tls-enable"
                    checked={data.enabled}
                    onChange={toggle}
                    disabled={saving}
                    ariaLabel="enable built-in TLS"
                    label={data.enabled ? "tls enabled" : "tls disabled"}
                    block
                />
            </ModalFooter>
        </Panel>
    );
}