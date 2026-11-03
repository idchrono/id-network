// app.js add device / revoke-adjacent flow (:348-391) + showLink one-time link display with QR and expiry countdown
// (:395-445). The server address stays read-only (plan auto-server-address): the card GETs /api/server/address on open
// and whenever an SSE `address` event bumps store.serverAddressRev while it is mounted — vanilla's refreshServerAddress
// re-rendering its global serverAddressEl. QR renders via npm `qrcode` (the old vendored generator is gone).
import { useEffect, useRef, useState } from "react";
import { toCanvas } from "qrcode";
import { Field, Input } from "@idnet/ui"; // plan #52 task 05 pilot: Field imported straight from @idnet/ui (no more ./ActionCard re-export hop) and the device-name input on the Input primitive
import type { AddClientResponse, ServerAddress } from "../types";
import { useAdmin } from "../store";
import ActionCard from "./ActionCard";

export function AddDeviceCard() {
    const { api, loadClients, openModal, store } = useAdmin();
    const [name, setName] = useState(""); // vanilla read the bare input's .value on submit (app.js:377)
    const [addr, setAddr] = useState<ServerAddress | null>(null); // serverAddressEl content — "…" until a GET lands

    useEffect(() => {
        // app.js refreshServerAddress (:350-361): called right after the card opens (:390) and on every SSE `address`
        // event while it is connected. A rejected token shows itself in the gate — vanilla returned silently too.
        let live = true;
        void api<ServerAddress>("/api/server/address").then(
            (d) => {
                if (live) setAddr(d);
            },
            () => {},
        );
        return () => {
            live = false;
        };
    }, [store.serverAddressRev, api]);

    return (
        <ActionCard
            title="add device"
            onOk={async () => {
                const deviceName = name.trim(); // app.js:378 — the quirk is ported verbatim: only throws when BOTH tests fail
                if (!/^[a-z0-9][a-z0-9-]{0,30}[a-z0-9]$/.test(deviceName) && deviceName.length < 2) {
                    throw new Error("device name must look like a DNS label (a-z, 0-9, '-')");
                }
                const body = { name: deviceName };
                const data = await api<AddClientResponse>("/api/clients", {
                    method: "POST",
                    body: JSON.stringify(body),
                });
                openModal("device-added", <DeviceAddedCard resp={data} />); // showLink(data): the modal now shows the one-time link
                void loadClients(); // app.js:386 — the new row appears behind the link dialog (unawaited)
                return () => {}; // keep the modal open — runAction closes on undefined otherwise (app.js:387)
            }}
        >
            <p>Generates a one-time client config carrying this device's own private key and the server's public key — treat it like a password. It is shown only once.</p>
            <Field label="device name">
                {/* app.js:368 placeholder, verbatim */}
                <Input value={name} placeholder="device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)" onChange={(e) => setName(e.target.value)} />
            </Field>
            {/* vanilla appended this field after the .btns row (:374-375); ActionCard renders children before them — same classes, one slot earlier */}
            <Field label="server host (auto)">
                {addr == null ? ( // app.js:374 initial content "…", replaced on each refreshServerAddress()
                    <div className="dim">…</div>
                ) : addr.host ? (
                    <div className="dim">
                        <span className="mono">{addr.host + " "}</span>
                        <span className="badge">{"source: " + addr.source}</span>
                    </div>
                ) : (
                    <div className="dim">
                        {/* app.js:358-359 — location.hostname fallback text, verbatim */}
                        <span className="warn">{`not detected — ${location.hostname} will be used instead; pin it with --public-ip`}</span>
                    </div>
                )}
            </Field>
        </ActionCard>
    );
}

// app.js tick math (:423-433) minus the clearInterval side effect — pure, so mount and interval share it.
function countdownText(joinExpiresAtUtc: string): { text: string; expired: boolean } {
    const ms = Date.parse(joinExpiresAtUtc) - Date.now(); // vanilla's closure over `deadline` (:422)
    if (ms <= 0) return { text: "expired — add the device again", expired: true };
    const s = Math.ceil(ms / 1000);
    return {
        text: "expires in " + String(Math.floor(s / 60)).padStart(2, "0") + ":" + String(s % 60).padStart(2, "0"),
        expired: false,
    };
}

// app.js showLink (:397-445): one-time join link + QR + live expiry countdown. The config (and the device's private
// key) is NOT shown here — the link is the credential. Vanilla kept a global `linkTimer` that closeModal() cleared;
// React stops it in this card's effect cleanup when the modal unmounts it instead.
export function DeviceAddedCard({ resp }: { resp: AddClientResponse }) {
    const { toast, closeModal } = useAdmin();
    const name = (resp.client && resp.client.name) || "device"; // app.js:399 — guards a missing client object too
    const joinLink = resp.joinLink;

    const canvasRef = useRef<HTMLCanvasElement>(null);
    const [qrError, setQrError] = useState<string | null>(null); // qrWrap.replaceChildren(p("QR unavailable: …")) on failure (:419)
    useEffect(() => {
        // app.js:416-420 drew synchronously with the old vendored generator (Ecc.MEDIUM, 240×240 canvas); npm `qrcode` is promise-based.
        if (!canvasRef.current || qrError !== null) return;
        toCanvas(canvasRef.current, joinLink, { errorCorrectionLevel: "M", width: 240 }).catch((e: Error) => setQrError(e.message));
    }, [joinLink, qrError]);

    // app.js tick (:423-435): MM:ss countdown to joinExpiresAtUtc; at expiry the line flips .error and the timer stops.
    const [countdown, setCountdown] = useState(() => countdownText(resp.joinExpiresAtUtc)); // vanilla called tick() synchronously while building the card (:434)
    useEffect(() => {
        let timer: ReturnType<typeof setInterval> | null = null; // like the global linkTimer (:395), scoped to this card instance
        const tick = () => {
            setCountdown((prev) => (prev.expired ? prev : countdownText(resp.joinExpiresAtUtc)));
            if (Date.parse(resp.joinExpiresAtUtc) - Date.now() <= 0 && timer !== null) clearInterval(timer); // app.js:429 clearInterval(linkTimer) inside tick
        };
        if (!countdown.expired) timer = setInterval(tick, 1000); // vanilla started right after the first synchronous tick (:435)
        return () => {
            if (timer !== null) clearInterval(timer); // closeModal() unmounts this card → replaces vanilla's global clear in :247
        };
    }, []); // eslint-disable-line react-hooks/exhaustive-deps — mount-only timer; `countdown.expired` is read once like vanilla did at showLink time

    return (
        <div className="card">
            {/* app.js:407-413 — a plain .card built by hand in showLink, not actionCard(): no inline error p */}
            <h2>{"device added — " + name}</h2>
            <p>One-time join link: the first import consumes it, and it expires 10 minutes after creation. Scan the QR with the phone's camera, or open the link on the device. Its private key is no longer shown in this ui.</p>
            <pre className="cfg">{joinLink}</pre> {/* monospace + selectable: tap to copy on mobile (app.js:401) */}
            <div className="qr-wrap">
                {qrError === null ? (
                    <canvas ref={canvasRef} width={240} height={240} className="qr" /> // app.js:403 — 240×240 canvas.qr
                ) : (
                    <p>{"QR unavailable: " + qrError}</p>
                )}
            </div>
            <p className={countdown.expired ? "error" : "dim"}>{countdown.text}</p>
            <div className="btns">
                {/* app.js:438-441 — copy ignores a clipboard rejection exactly like vanilla's unhandled .then */}
                <button className="primary" onClick={() => void navigator.clipboard.writeText(joinLink).then(() => toast("copied to clipboard"))}>
                    copy link
                </button>
                <button className="ghost" onClick={closeModal}>
                    close
                </button>
            </div>
        </div>
    );
}
