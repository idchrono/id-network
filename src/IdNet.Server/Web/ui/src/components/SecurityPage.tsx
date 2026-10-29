// Security tab (plan server-web-2fa-totp task 06): turn TOTP two-factor authentication on/off from the SPA.
// Status card from GET /api/security/status; Enable mints a pending secret via POST /totp/setup and renders its
// otpauth:// URI as a QR with the npm `qrcode` dep (same usage as AddDeviceFlow's DeviceAddedCard) plus a copyable
// base32 secret for manual entry; one current code confirmed via POST /totp/confirm flips the status — nothing is
// enabled before that moment, so walking away costs nothing. Because there are deliberately NO backup codes (the plan
// rejects them), the confirmation UI carries a loud lockout warning: recovery means host access + restarting the
// server with --web-totp-reset. Disable asks for a currently-valid code (POST /totp/disable). While a setup exists but
// stays unconfirmed the page says "scan then confirm" and offers re-generating — Setup replaces an earlier pending
// secret server-side, so no disable step is needed while 2FA is still off. Errors show the server's {error} text
// verbatim in the .btns error line (ProxyPage convention); success surfaces as a toast.
import { useEffect, useRef, useState } from "react";
import { toCanvas } from "qrcode";
import { confirmTotp, disableTotp, getSecurityStatus, startTotpSetup } from "../api";
import type { SecurityStatus, TotpSetupResponse } from "../api";
import { useAdmin } from "../store";

export default function SecurityPage() {
    const { api, toast } = useAdmin();
    const [status, setStatus] = useState<SecurityStatus | null>(null); // GET /api/security/status on mount
    const [setup, setSetup] = useState<TotpSetupResponse | null>(null); // minted secret shown here until confirmed or cancelled
    const [confirmCode, setConfirmCode] = useState("");
    const [disableCode, setDisableCode] = useState("");
    const [busy, setBusy] = useState(false); // one in-flight security call at a time — buttons disable on it
    const [errText, setErr] = useState("");
    const [qrError, setQrError] = useState<string | null>(null); // canvas → <p>QR unavailable: …</p> like DeviceAddedCard (:419)
    const canvasRef = useRef<HTMLCanvasElement>(null);

    useEffect(() => {
        void getSecurityStatus(api).then(setStatus, (e: Error) => setErr(e.message));
    }, []); // eslint-disable-line react-hooks/exhaustive-deps — mount-only load, ProxyPage's pattern

    useEffect(() => {
        // Draw whenever a (re-)minted setup arrives; npm `qrcode` is promise-based, failures surface as text.
        if (!setup || !canvasRef.current || qrError !== null) return;
        toCanvas(canvasRef.current, setup.otpauthUri, { errorCorrectionLevel: "M", width: 240 }).catch((e: Error) =>
            setQrError(e.message),
        );
    }, [setup, qrError]);

    const run = (fn: () => Promise<void>) => {
        setErr("");
        setBusy(true);
        void fn().finally(() => setBusy(false));
    };

    const openSetup = () =>
        run(async () => {
            try {
                setQrError(null);
                setConfirmCode("");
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
                toast("two-factor authentication enabled");
            } catch (e) {
                setErr((e as Error).message); // server copy names clock drift after repeats — shown verbatim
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

    if (!status) {
        return (
            <div className="card page">
                <h2>security</h2>
                {errText ? <p className="error">{errText}</p> : <p className="dim">loading…</p>}
            </div>
        );
    }

    return (
        <div className="card page">
            <h2>security</h2>
            <p id="security-status" className={status.enabled ? undefined : "warn"}>
                {"Two-factor authentication: " + (status.enabled ? "enabled" : "disabled")}
            </p>
            <p className="dim">
                With two-factor authentication on, every login needs the admin token <em>and</em> a 6-digit code from this
                authenticator app; API calls then run on the session that login returns.
            </p>

            {status.enabled && !setup && (
                <div className="field" id="security-disable-form">
                    <label htmlFor="security-disable-code">{"Disable — enter the current 6-digit code from your authenticator app"}</label>
                    <input
                        id="security-disable-code"
                        type="text"
                        inputMode="numeric"
                        autoComplete="one-time-code"
                        maxLength={6}
                        placeholder="6-digit code"
                        value={disableCode}
                        onChange={(e) => setDisableCode(e.target.value)}
                    />
                </div>
            )}

            {!status.enabled && status.hasPendingSetup && !setup && (
                <div className="mesh-card" id="security-pending">
                    <h2>setup started — scan then confirm</h2>
                    <p className="warn">A setup was generated but never confirmed, so two-factor authentication is still off.</p>
                    <p className="dim">The QR lived only in that dialog; generate a fresh one to start over — it replaces the pending secret.</p>
                    <button className="primary" id="security-regenerate" disabled={busy} onClick={openSetup}>
                        Generate new QR
                    </button>
                </div>
            )}

            {setup && (
                <div className="mesh-card" id="security-setup">
                    <h2>scan this QR with your authenticator app</h2>
                    <div className="qr-wrap">
                        {qrError === null ? (
                            <canvas ref={canvasRef} width={240} height={240} className="qr" id="security-qr" />
                        ) : (
                            <p>{"QR unavailable: " + qrError}</p>
                        )}
                    </div>
                    <p>
                        {"Or enter this secret manually: "}
                        <span className="mono" id="security-secret">{setup.secretBase32}</span>{" "}
                        <button
                            className="ghost"
                            id="security-copy"
                            onClick={() => void navigator.clipboard.writeText(setup.secretBase32).then(() => toast("secret copied"))}
                        >
                            copy
                        </button>
                    </p>
                    {/* the plan's conscious self-lockout trade-off, stated loudly BEFORE confirming (plan AC) */}
                    <p className="warn" id="security-lockout-warning">
                        Warning: there are no backup codes. If you lose access to this authenticator app you must reach the
                        server host and restart it with --web-totp-reset to clear two-factor authentication.
                    </p>
                    <div className="field">
                        <label htmlFor="security-confirm-code">Confirm — type the current 6-digit code</label>
                        <input
                            id="security-confirm-code"
                            type="text"
                            inputMode="numeric"
                            autoComplete="one-time-code"
                            maxLength={6}
                            placeholder="6-digit code"
                            value={confirmCode}
                            onChange={(e) => setConfirmCode(e.target.value)}
                        />
                    </div>
                </div>
            )}

            <div className="btns">
                {!status.enabled && !setup && !status.hasPendingSetup && (
                    <button className="primary" id="security-enable" disabled={busy} onClick={openSetup}>
                        Enable two-factor authentication
                    </button>
                )}
                {setup && (
                    <>
                        <button className="primary" id="security-confirm" disabled={busy || confirmCode.trim().length === 0} onClick={confirmEnable}>
                            Confirm and enable
                        </button>
                        <button
                            className="ghost"
                            id="security-cancel"
                            disabled={busy}
                            onClick={() => {
                                setSetup(null);
                                setErr("");
                            }}
                        >
                            cancel
                        </button>
                    </>
                )}
                {status.enabled && !setup && (
                    <button className="primary" id="security-disable" disabled={busy || disableCode.trim().length === 0} onClick={disable}>
                        Disable
                    </button>
                )}
                <p className="error" id="security-error">
                    {errText}
                </p>
            </div>
        </div>
    );
}
