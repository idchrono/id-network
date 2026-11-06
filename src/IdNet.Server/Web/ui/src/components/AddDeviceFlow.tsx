// app.js add device / revoke-adjacent flow (:348-391) + showLink one-time link display with QR and expiry countdown
// (:395-445). The server address stays read-only (plan auto-server-address): the card GETs /api/server/address on open
// and whenever an SSE `address` event bumps store.serverAddressRev while it is mounted — vanilla's refreshServerAddress
// re-rendering its global serverAddressEl. QR renders via npm `qrcode` (the old vendored generator is gone).
import { useEffect, useRef, useState } from "react";
import { toCanvas } from "qrcode";
import { Badge, Button, CopyButton, copyText, Field, Input, Modal, ModalFooter, MonoBlock, Text, useConfirm } from "@idnet/ui"; // plan #52 task 05 pilot: Field imported straight from @idnet/ui (no more ./ActionCard re-export hop) and the device-name input on the Input primitive; plan #66 P1: the mono/warn text tones + the cfg MonoBlock join the kit imports; P3: the source chip on Badge; P5: the cards are kit Modal bodies (ActionCard folded in) with the OK/cancel + error pair on ModalFooter; plan #81: CopyButton + copyText replace the raw navigator.clipboard, useConfirm gates the link card's close
import type { CopyButtonProps } from "@idnet/ui";
import type { AddClientResponse, ServerAddress } from "../types";
import { useAdmin } from "../store";

// The open-modal node the store holds: a card is the kit <Modal> itself, so the a11y set comes free
// (role/aria-modal, Escape, Tab trap, backdrop close, focus restore). The device-name input is the card's
// first focusable — the kit's mount-focus, like ModalHost's old first-input rule.
export function AddDeviceCard() {
    const { api, closeModal, loadClients, openModal, store } = useAdmin();
    const [name, setName] = useState(""); // vanilla read the bare input's .value on submit (app.js:377)
    const [addr, setAddr] = useState<ServerAddress | null>(null); // serverAddressEl content — "…" until a GET lands
    const [err, setErr] = useState(""); // ActionCard's inline error p (runAction's catch → e.message)
    const [saving, setSaving] = useState(false); // plan #81 item 3 (ProxyPage's save pattern): one POST /api/clients in flight — a double-click minted two devices and two one-time links, the second card burying the first link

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

    // ActionCard's runAction body, inline: error cleared on OK, a rejection lands in the footer's error line,
    // and success swaps the open node to the link card instead of closing (vanilla's `if (r) r()` trick).
    // The saving flag clears on both paths — success swaps the modal away, failure re-enables the button.
    const onOk = () => {
        if (saving) return; // the disabled button already swallows the second click; this is the belt
        const deviceName = name.trim(); // app.js:378 — the quirk is ported verbatim: only throws when BOTH tests fail
        if (!/^[a-z0-9][a-z0-9-]{0,30}[a-z0-9]$/.test(deviceName) && deviceName.length < 2) {
            setErr("device name must look like a DNS label (a-z, 0-9, '-')");
            return;
        }
        setErr("");
        setSaving(true);
        const body = { name: deviceName };
        void api<AddClientResponse>("/api/clients", {
            method: "POST",
            body: JSON.stringify(body),
        }).then(
            (data) => {
                setSaving(false);
                openModal("device-added", <DeviceAddedCard resp={data} />); // showLink(data): the modal now shows the one-time link
                void loadClients(); // app.js:386 — the new row appears behind the link dialog (unawaited)
            },
            (e: Error) => {
                setErr(e.message);
                setSaving(false);
            },
        );
    };

    return (
        <Modal title="add device" onClose={closeModal}>
            <p>Generates a one-time client config carrying this device's own private key and the server's public key — treat it like a password. It is shown only once.</p>
            <Field label="device name">
                {/* app.js:368 placeholder, verbatim */}
                <Input value={name} placeholder="device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)" onChange={(e) => setName(e.target.value)} />
            </Field>
            {/* vanilla appended this field after the .btns row (:374-375); the card renders children before the footer — same classes, one slot earlier */}
            <Field label="server host (auto)">
                {addr == null ? ( // app.js:374 initial content "…", replaced on each refreshServerAddress()
                    <div className="dim">…</div>
                ) : addr.host ? (
                    <div className="dim">
                        <Text tone="mono">{addr.host + " "}</Text>
                        <Badge>{"source: " + addr.source}</Badge>
                    </div>
                ) : (
                    <div className="dim">
                        {/* app.js:358-359 — location.hostname fallback text, verbatim */}
                        <Text tone="warn">{`not detected — ${location.hostname} will be used instead; pin it with --public-ip`}</Text>
                    </div>
                )}
            </Field>
            <ModalFooter error={err}>
                <Button variant="primary" disabled={saving} onClick={onOk}>
                    {saving ? "creating…" : "OK"}
                </Button>
                <Button variant="ghost" onClick={closeModal}>
                    cancel
                </Button>
            </ModalFooter>
        </Modal>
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
//
// The close gate (plan #81 item 5): while the countdown runs this card is the link's only copy — closing it
// silently burned the link and re-adding hit 409. Button, Escape and backdrop all arrive through Modal's onClose,
// so ONE guarded handler gates all three through the kit Confirm (ClientsTable's revoke is the pattern); an
// already-expired link is worthless, so that closes unwarned. The wording points at the task-05 re-issue button.
const LINK_LOST_WARNING =
    "This card holds the one-time join link — closing it now loses it, and the link stops working. Regenerate the link on the device row for a fresh one, or add the device again.";

// CopyButton runs its built-in copy at an onClick placed BEFORE {...rest}, so the card's own click passed through
// the rest spread takes over (its props type omits onClick — the 1500 ms flip alone can't report the outcome).
// Same kit clipboard path (copyText: clipboard API + execCommand fallback for plain http), but copyText's boolean
// reaches the toast: client App.tsx's copyText thunk is the precedent for toasting either outcome (plan #81 item 5).
type CopyLinkProps = CopyButtonProps & { onClick: () => void };

export function DeviceAddedCard({ resp }: { resp: AddClientResponse }) {
    const { toast, closeModal } = useAdmin();
    const ask = useConfirm();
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

    // The one close gate for the button, Escape and the backdrop: the kit Modal funnels all three into onClose and
    // always calls the LATEST handler, so this reads the live countdown; cancel answers false and the link stays.
    const guardedClose = () => {
        if (countdown.expired) {
            closeModal(); // the countdown already says the link is dead — nothing left to lose
            return;
        }
        void ask({ title: "close the card — the join link will be lost", message: LINK_LOST_WARNING, danger: true }).then((ok) => {
            if (ok) closeModal();
        });
    };

    // app.js:438-441's copy, honest since plan #81 item 5: the kit copyText runs the execCommand fallback where the
    // old raw navigator.clipboard silently rejected (plain http), and its boolean decides the toast's tone.
    const copyLink = () => {
        void copyText(joinLink).then((ok) => toast(ok ? "copied to clipboard" : "cannot copy to clipboard", !ok));
    };
    const copyBtn: CopyLinkProps = { id: "copy-link", text: joinLink, onClick: copyLink };

    return (
        // app.js:407-413 — the hand-built .card in showLink becomes the kit Modal body: the title moves to the
        // labelling <h2>, and with no inline error p the footer carries only the buttons.
        <Modal title={"device added — " + name} onClose={guardedClose}>
            <p>One-time join link: the first import consumes it, and it expires 10 minutes after creation. Scan the QR with the phone's camera, or open the link on the device. Its private key is no longer shown in this ui.</p>
            <MonoBlock>{joinLink}</MonoBlock> {/* kit pre.cfg box: monospace + selectable, tap to copy on mobile (app.js:401) */}
            <div className="qr-wrap">
                {qrError === null ? (
                    <canvas ref={canvasRef} width={240} height={240} className="qr" /> // app.js:403 — 240×240 canvas.qr
                ) : (
                    <p>{"QR unavailable: " + qrError}</p>
                )}
            </div>
            <p className={countdown.expired ? "error" : "dim"}>{countdown.text}</p>
            <ModalFooter>
                {/* app.js:438-441's copy button on the kit CopyButton (see CopyLinkProps above for why its click is passed through the spread) */}
                <CopyButton {...copyBtn}>copy link</CopyButton>
                <Button variant="ghost" onClick={guardedClose}>
                    close
                </Button>
            </ModalFooter>
        </Modal>
    );
}
