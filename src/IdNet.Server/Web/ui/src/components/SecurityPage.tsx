// Security tab (plan server-web-2fa-totp task 06): turn TOTP two-factor authentication on/off from the SPA.
// Status card from GET /api/security/status; Enable mints a pending secret via POST /totp/setup and renders its
// otpauth:// URI as a QR with the npm `qrcode` dep (same usage as AddDeviceFlow's DeviceAddedCard) plus a copyable
// base32 secret for manual entry; one current code confirmed via POST /totp/confirm flips the status — nothing is
// enabled before that moment, so walking away costs nothing. Because there are deliberately NO backup codes (the plan
// rejects them), the confirmation UI carries a loud lockout warning: recovery means host access + restarting the
// server with --web-totp-reset. Disable asks for a currently-valid code (POST /totp/disable). While a setup exists but
// stays unconfirmed the page says "scan then confirm" and offers re-generating — Setup replaces an earlier pending
// secret server-side, so no disable step is needed while 2FA is still off. Plan #82 closes the three dead ends: the
// open panel carries its own "Generate new QR" (re-mints via the same openSetup without cancelling back to Enable), a
// failed confirm adds a stale-QR hint at the QR under the server's verbatim line, and a failed status GET offers a
// Retry that re-runs the mount load. The disable row carries a warn line saying
// it signs out EVERY session, this browser included (plan #81 item 11) — before the button is pressed. Errors show the server's {error} text
// verbatim in the .btns error line (the admin form convention); success surfaces as a toast.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, copyText, Field, Input, ModalFooter, Panel, QrCode } from "@idnet/ui"; // plan #155: the page is a Panel, the setup blocks Panel inset, the QR the kit QrCode; #460: the kit copyText rides the plain-http execCommand fallback
import { confirmTotp, disableTotp, getSecurityStatus, startTotpSetup } from "../api";
import type { SecurityStatus, TotpSetupResponse } from "../api";
import { useAdmin } from "../store";

// Plan #155: `onStatus` lets the Access page render its live state strip without a second fetch.
export default function SecurityPage({ onStatus }: { onStatus?: (s: SecurityStatus | null) => void }) {
    const { api, toast } = useAdmin();
    const [status, setStatus] = useState<SecurityStatus | null>(null); // GET /api/security/status on mount
    const [setup, setSetup] = useState<TotpSetupResponse | null>(null); // minted secret shown here until confirmed or cancelled
    const [confirmCode, setConfirmCode] = useState("");
    const [disableCode, setDisableCode] = useState("");
    const [busy, setBusy] = useState(false); // one in-flight security call at a time — buttons disable on it
    const [errText, setErr] = useState("");
    const [staleHint, setStaleHint] = useState(false); // failed confirm with the panel open → the likelier cause is an older QR (plan #82)
    const secretRef = useRef<HTMLSpanElement>(null); // #460: the manual-entry secret span — selected when every copy path fails

    const load = () => {
        // The mount GET, extracted so the failed-status branch can offer exactly this call again via Retry (plan #82).
        setErr("");
        void getSecurityStatus(api).then(setStatus, (e: Error) => setErr(e.message));
    };

    useEffect(() => {
        load();
    }, []); // eslint-disable-line react-hooks/exhaustive-deps -- mount-only load, the admin page pattern

    // Plan #155: the Access page's state strip mirrors this page's status without a second GET.
    useEffect(() => {
        onStatus?.(status);
    }, [status, onStatus]);

    const run = (fn: () => Promise<void>) => {
        setErr("");
        setBusy(true);
        void fn().finally(() => setBusy(false));
    };

    const openSetup = () =>
        run(async () => {
            try {
                setConfirmCode("");
                setStaleHint(false); // a freshly minted QR makes the stale-QR hint moot
                setSetup(await startTotpSetup(api)); // re-mints over an unconfirmed pending secret; 409s only while enabled
            } catch (e) {
                setErr((e as Error).message);
            }
        });

    const confirmEnable = () =>
        run(async () => {
            try {
                await confirmTotp(api, confirmCode.trim());
                setStatus({ enabled: true, hasPendingSetup: false }); // flip locally — the next login will need token + code
                setSetup(null);
                setStaleHint(false);
                toast("two-factor authentication enabled");
            } catch (e) {
                setErr((e as Error).message); // server copy names clock drift after repeats — shown verbatim
                setStaleHint(true); // with the panel open (confirm is only reachable there) the likelier cause is an older QR (plan #82)
            }
        });

    const disable = () =>
        run(async () => {
            try {
                await disableTotp(api, disableCode.trim());
                setStatus({ enabled: false, hasPendingSetup: false });
                setDisableCode("");
                toast("two-factor authentication disabled");
            } catch (e) {
                setErr((e as Error).message);
            }
        });

    // #460: the kit copyText runs the clipboard API where it exists and the execCommand fallback on plain http (the
    // mesh address / LAN bind), and never rejects — the boolean is the page's story to tell, exactly like AddDeviceFlow's
    // copy link. When every path fails the secret is selected on screen instead of failing silently: it was already shown
    // in clear text for manual entry, and the selection ends with the next click.
    const copySecret = () => {
        if (!setup) return;
        void copyText(setup.secretBase32).then((ok) => {
            if (ok) {
                toast("secret copied");
                return;
            }
            const el = secretRef.current;
            const selection = window.getSelection();
            if (el && selection) {
                selection.removeAllRanges();
                selection.selectAllChildren(el);
            }
            toast("cannot copy to clipboard — the secret is selected, copy it manually", true);
        });
    };

    if (!status) {
        return (
            <Panel title="two-factor authentication" subtitle="a 6-digit code from an authenticator app on top of the admin token">
                {errText ? (
                    // plan #82: a failed GET /api/security/status used to be a dead end — Retry re-runs the mount load.
                    <>
                        <p className="error" id="security-status-error">
                            {errText}
                        </p>
                        <ModalFooter>
                            <Button variant="primary" id="security-retry" disabled={busy} onClick={load}>
                                Retry
                            </Button>
                        </ModalFooter>
                    </>
                ) : (
                    <p className="dim">loading…</p>
                )}
            </Panel>
        );
    }

    return (
        <Panel title="two-factor authentication" subtitle="a 6-digit code from an authenticator app on top of the admin token">
            <p id="security-status" className={status.enabled ? undefined : "warn"}>
                {"Two-factor authentication: "}
                <Badge tone={status.enabled ? undefined : "err"}>{status.enabled ? "enabled" : "disabled"}</Badge>
            </p>
            <p className="dim">With two-factor authentication on, every login needs the admin token and a 6-digit code; API calls then run on the session that login returns.</p>

            {status.enabled && !setup && (
                // The row task 07 left raw: kit Field gained `id` (task 08) — the anchor id rides on the .field div,
                // the label through htmlFor, the DOM byte-identical to the hand-written row it replaces.
                <>
                    {/* plan #81 item 11: POST /totp/disable drops every session, the operator's own included — the admin
                        learns that HERE, before pressing the button, not from the gate bounce afterwards. */}
                    <p className="warn" id="security-disable-warning">
                        Warning: disabling two-factor authentication signs out every session, including this one. You
                        will sign in again with the admin token alone.
                    </p>
                    <Field id="security-disable-form" htmlFor="security-disable-code" label="Disable — enter the current 6-digit code from your authenticator app">
                        <Input
                            id="security-disable-code"
                            type="text"
                            inputMode="numeric"
                            autoComplete="one-time-code"
                            maxLength={6}
                            placeholder="6-digit code"
                            value={disableCode}
                            onChange={(e) => setDisableCode(e.target.value)}
                        />
                    </Field>
                </>
            )}

            {!status.enabled && status.hasPendingSetup && !setup && (
                <Panel inset id="security-pending" title="setup started — scan then confirm">
                    <p className="warn">A setup was generated but never confirmed, so two-factor authentication is still off.</p>
                    <p className="dim">The QR lived only in that dialog; generate a fresh one to start over — it replaces the pending secret.</p>
                    <Button variant="primary" id="security-regenerate" disabled={busy} onClick={openSetup}>
                        Generate new QR
                    </Button>
                </Panel>
            )}

            {setup && (
                <Panel inset id="security-setup" title="scan this QR with your authenticator app">
                    <QrCode id="security-qr" value={setup.otpauthUri} label="authenticator setup code" />
                    {staleHint && (
                        // AuthEndpoints blames clock drift on a mismatched code; with this panel open the likelier cause is an
                        // older QR or a re-paired app — say so under the QR and point at Generate new QR (plan #82).
                        <p className="warn" id="security-stale-hint">
                            Codes from an older QR or a re-paired app never match this secret — press Generate new QR and scan
                            it again before typing a code.
                        </p>
                    )}
                    <p>
                        {"Or enter this secret manually: "}
                        <span className="mono" id="security-secret" ref={secretRef}>{setup.secretBase32}</span>{" "}
                        <Button variant="ghost" id="security-copy" onClick={copySecret}>
                            copy
                        </Button>
                    </p>
                    {/* the plan's conscious self-lockout trade-off, stated loudly BEFORE confirming (plan AC) */}
                    <p className="warn" id="security-lockout-warning">
                        Warning: there are no backup codes. If you lose access to this authenticator app you must reach the
                        server host and restart it with --web-totp-reset to clear two-factor authentication.
                    </p>
                    <Field htmlFor="security-confirm-code" label="Confirm — type the current 6-digit code">
                        <Input
                            id="security-confirm-code"
                            type="text"
                            inputMode="numeric"
                            autoComplete="one-time-code"
                            maxLength={6}
                            placeholder="6-digit code"
                            value={confirmCode}
                            onChange={(e) => setConfirmCode(e.target.value)}
                        />
                    </Field>
                </Panel>
            )}

            <ModalFooter error={errText} errorId="security-error">
                {!status.enabled && !setup && !status.hasPendingSetup && (
                    <Button variant="primary" id="security-enable" disabled={busy} onClick={openSetup}>
                        Enable two-factor authentication
                    </Button>
                )}
                {setup && (
                    <>
                        {/* plan #82: regenerating from inside the open panel — openSetup re-mints over the pending secret and
                            the new setup object's identity re-runs the [setup, qrError] effect, redrawing the canvas.
                            plan #125 C5: ghost actions first, the primary Confirm and enable LAST. */}
                        <Button variant="ghost" id="security-setup-regenerate" disabled={busy} onClick={openSetup}>
                            Generate new QR
                        </Button>
                        <Button
                            variant="ghost"
                            id="security-cancel"
                            disabled={busy}
                            onClick={() => {
                                setSetup(null);
                                setErr("");
                                setStaleHint(false);
                            }}
                        >
                            cancel
                        </Button>
                        <Button variant="primary" id="security-confirm" disabled={busy || confirmCode.trim().length === 0} onClick={confirmEnable}>
                            Confirm and enable
                        </Button>
                    </>
                )}
                {status.enabled && !setup && (
                    <Button variant="primary" id="security-disable" disabled={busy || disableCode.trim().length === 0} onClick={disable}>
                        Disable
                    </Button>
                )}
            </ModalFooter>
        </Panel>
    );
}
