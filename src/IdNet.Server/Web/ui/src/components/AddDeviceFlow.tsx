// app.js add device / revoke-adjacent flow (:348-391) + showLink one-time link display with QR and expiry countdown
// (:395-445). The server address stays read-only (plan auto-server-address): the card GETs /api/server/address on open
// and whenever an SSE `address` event bumps store.serverAddressRev while it is mounted — vanilla's refreshServerAddress
// re-rendering its global serverAddressEl. QR renders via npm `qrcode` (the old vendored generator is gone).
import { useEffect, useState } from "react";
import { Badge, Button, CopyButton, copyText, Field, Input, Modal, ModalFooter, MonoBlock, QrCode, Text, useConfirm } from "@idnet/ui"; // plan #52 task 05 pilot: Field imported straight from @idnet/ui (no more ./ActionCard re-export hop) and the device-name input on the Input primitive; plan #66 P1: the mono/warn text tones + the cfg MonoBlock join the kit imports; P3: the source chip on Badge; P5: the cards are kit Modal bodies (ActionCard folded in) with the OK/cancel + error pair on ModalFooter; plan #81: CopyButton + copyText replace the raw navigator.clipboard, useConfirm gates the link card's close
import type { CopyButtonProps } from "@idnet/ui";
import type { AddClientResponse, ServerAddress } from "../types";
import { useAdmin } from "../store";

// The open-modal node the store holds: a card is the kit <Modal> itself, so the a11y set comes free
// (role/aria-modal, Escape, Tab trap, backdrop close, focus restore). The device-name input is the card's
// first focusable — the kit's mount-focus, like ModalHost's old first-input rule. Plan #82 task 02: the body
// and footer sit in a <form> — OK is its submit button and the Input's Enter guard drives the same onOk, so
// the keyboard submits exactly like the click.
export function AddDeviceCard() {
    const { api, closeModal, loadClients, openModal, store } = useAdmin();
    const [name, setName] = useState(""); // vanilla read the bare input's .value on submit (app.js:377)
    const [addr, setAddr] = useState<ServerAddress | null>(null); // serverAddressEl content — "…" until a GET lands
    const [err, setErr] = useState(""); // ActionCard's inline error p (runAction's catch → e.message)
    const [saving, setSaving] = useState(false); // plan #81 item 3 (the save-in-flight pattern): one POST /api/clients in flight — a double-click minted two devices and two one-time links, the second card burying the first link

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
            {/* plan #82 task 02: body + footer are a real <form> now — OK is its submit button, so a click and
                the browser's native Enter submission both arrive at the same onSubmit/onOk, saving guard included.
                The Input's Enter guard calls onOk directly and preventDefaults: jsdom never maps a keyboard
                Enter onto a submit event, and canceling the default keeps the browser's path single-fire. */}
            <form onSubmit={(e) => { e.preventDefault(); onOk(); }}>
                <p>Generates a one-time client config carrying this device's own private key and the server's public key — treat it like a password. It is shown only once.</p>
                <Field label="device name">
                    {/* app.js:368 placeholder, verbatim */}
                    <Input value={name} placeholder="device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)" onChange={(e) => setName(e.target.value)} onKeyDown={(e) => { if (e.key === "Enter") { e.preventDefault(); onOk(); } }} />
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
                            <Text tone="warn">{`not detected — ${location.hostname} will be used instead; pin the public address on the server access card`}</Text>
                        </div>
                    )}
                </Field>
                <ModalFooter error={err}>
                    {/* plan #82 task 02: no onClick — OK is the form's submit button (default type=submit inside
                        a <form>), one path through onSubmit; disabled while saving it blocks the click AND the
                        native Enter submission, and onOk's saving flag stays the belt behind both. */}
                    <Button type="button" variant="ghost" onClick={closeModal}>
                        cancel
                    </Button>
                    <Button variant="primary" disabled={saving}>
                        {saving ? "creating…" : "OK"}
                    </Button>
                </ModalFooter>
            </form>
        </Modal>
    );
}

// app.js tick math (:423-433) minus the clearInterval side effect — pure, so mount and interval share it.
// #457: `replaced` picks the expired line — a replacement card points at the device row, not at its own
// (now-absent) regenerate button.
function countdownText(joinExpiresAtUtc: string, replaced: boolean): { text: string; expired: boolean } {
    const ms = Date.parse(joinExpiresAtUtc) - Date.now(); // vanilla's closure over `deadline` (:422)
    // plan #82 task 02: the dead-end hint ("add the device again" — re-adding hits 409) became a pointer at the
    // card's own regenerate button below. #457: a replaced device is always `joined` (it keeps its overlay IP),
    // so the bodyless re-issue the button posts is refused 409 every time — the row's confirmed replace path is
    // the only one that can succeed, and the line names it.
    if (ms <= 0) return { text: replaced ? "expired — regenerate the join link from the device row" : "expired — regenerate the join link for a fresh one", expired: true };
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
// #197: a card opened by the Devices row's confirmed replacement carries `replaced` — the previous config no longer
// works and the device is offline until it imports this link (the row's confirm already spelled the consequence out;
// the card says it once more because the card is what gets handed to the person re-importing).
const LINK_LOST_WARNING =
    "This card holds the one-time join link — closing it now loses it, and the link stops working. Regenerate the link on the device row for a fresh one, or add the device again.";

// CopyButton runs its built-in copy at an onClick placed BEFORE {...rest}, so the card's own click passed through
// the rest spread takes over (its props type omits onClick — the 1500 ms flip alone can't report the outcome).
// Same kit clipboard path (copyText: clipboard API + execCommand fallback for plain http), but copyText's boolean
// reaches the toast: client App.tsx's copyText thunk is the precedent for toasting either outcome (plan #81 item 5).
type CopyLinkProps = CopyButtonProps & { onClick: () => void };

export function DeviceAddedCard({ resp, replaced = false }: { resp: AddClientResponse; replaced?: boolean }) {
    const { api, toast, closeModal, openModal } = useAdmin();
    const ask = useConfirm();
    const name = (resp.client && resp.client.name) || "device"; // app.js:399 — guards a missing client object too
    const joinLink = resp.joinLink;

    // app.js tick (:423-435): MM:ss countdown to joinExpiresAtUtc; at expiry the line flips .error and the timer stops.
    const [countdown, setCountdown] = useState(() => countdownText(resp.joinExpiresAtUtc, replaced)); // vanilla called tick() synchronously while building the card (:434)
    useEffect(() => {
        let timer: ReturnType<typeof setInterval> | null = null; // like the global linkTimer (:395), scoped to this card instance
        const tick = () => {
            setCountdown((prev) => (prev.expired ? prev : countdownText(resp.joinExpiresAtUtc, replaced)));
            if (Date.parse(resp.joinExpiresAtUtc) - Date.now() <= 0 && timer !== null) clearInterval(timer); // app.js:429 clearInterval(linkTimer) inside tick
        };
        if (!countdown.expired) timer = setInterval(tick, 1000); // vanilla started right after the first synchronous tick (:435)
        return () => {
            if (timer !== null) clearInterval(timer); // closeModal() unmounts this card → replaces vanilla's global clear in :247
        };
    }, []); // eslint-disable-line react-hooks/exhaustive-deps -- mount-only timer; `countdown.expired` is read once like vanilla did at showLink time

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

    // plan #82 task 02: an expired card used to dead-end at "add the device again" — re-adding hits 409 on the
    // taken name. It now offers the same action ClientsTable runs on the never-joined row: POST
    // /api/clients/{id}/join-link, whose AddClientResponse answer replaces this card with a fresh live link;
    // failures surface as the sticky error toast, exactly like ClientsTable.regenerate.
    const regenerate = async () => {
        if (!resp.client?.clientId) return; // nothing to re-issue without an id — the button is gated the same way
        try {
            const data = await api<AddClientResponse>(`/api/clients/${encodeURIComponent(resp.client.clientId)}/join-link`, { method: "POST" });
            // key=joinLink: the App renders the store's element verbatim, so the same component type without a
            // key would REUSE this card's instance — its mount-only countdown state would stay "expired" over
            // the fresh link. The one-time token is unique per issue, so the key forces a true fresh card.
            openModal("device-added", <DeviceAddedCard key={data.joinLink} resp={data} />);
        } catch (e) {
            toast((e as Error).message, true); // 404/409 carry the server's own explanation
        }
    };

    return (
        // app.js:407-413 — the hand-built .card in showLink becomes the kit Modal body: the title moves to the
        // labelling <h2>, and with no inline error p the footer carries only the buttons.
        <Modal title={"device added — " + name} onClose={guardedClose}>
            <p>One-time join link: the first import consumes it, and it expires 10 minutes after creation. Scan the QR with the phone's camera, or open the link on the device.</p>
            {replaced && (
                // #197: the destructive replacement's own statement — the row confirm is gone once the card is open.
                <Text tone="warn">
                    The previous config for {name} no longer works — the device is offline until it imports this link. Its name and overlay IP are unchanged.
                </Text>
            )}
            <MonoBlock>{joinLink}</MonoBlock> {/* kit pre.cfg box: monospace + selectable, tap to copy on mobile (app.js:401) */}
            {/* plan #155: the kit QrCode primitive owns the drawing and the white scanning square */}
            <QrCode value={joinLink} label="join link QR" />
            <p className={countdown.expired ? "error" : "dim"}>{countdown.text}</p>
            <ModalFooter>
                {/* app.js:438-441's copy button on the kit CopyButton (see CopyLinkProps above for why its click is passed through the spread) */}
                <CopyButton {...copyBtn}>copy link</CopyButton>
                <Button variant="ghost" onClick={guardedClose}>
                    close
                </Button>
                {countdown.expired && !replaced && resp.client?.clientId != null && (
                    // plan #82 task 02: the expired link's real CTA — the dead hint above, this button beside copy.
                    // A live card keeps its buttons untouched; the close gate on a live link still guards the only copy.
                    // plan #125 C5: the primary regenerate closes the row (last).
                    // #457: never on a replaced card — its device is joined, so the bodyless re-issue this posts is
                    // refused 409 every time; the expired line above points at the row's confirmed replace path.
                    <Button variant="primary" title="regenerate this device's join link — the old link stops working" onClick={() => void regenerate()}>
                        regenerate join link
                    </Button>
                )}
            </ModalFooter>
        </Modal>
    );
}
