// Compact "Mesh access" dashboard card (plan single-server-mesh-identity task 02): where this admin panel answers
// inside the mesh and what the same node serves — one embedded mesh node (device exit-node) is both the admin UI's
// overlay host and the internet exit. Reads GET /api/server/mesh ({ state, overlayIp?, port?, reason? } —
// null-omitted) on mount and every 30 s, ClientsTable's refresh cadence; no SSE event exists for node state, so
// polling is the sibling pattern. Since plan #84 task 07 it renders on the Dashboard tab (moved off Devices); the
// dashboard's exit-node tile keeps only the state word so the address is stated once — here, in the admin URL.
import { useEffect, useState } from "react";
import { CopyButton, Section, SectionHead, Text } from "@idnet/ui"; // plan #66 P1: the shared copy button + text tones; P4: the panel on the kit Section, its head on SectionHead
import type { MeshStatus } from "../types";
import { useAdmin } from "../store";

// Pure view of one endpoint response — exported so all states can be rendered against mocked payloads without fetch/context.
// `reason` is the caller's fetch-failure reason: with a last-known state it marks the card stale (plan #81 task 06)
// instead of leaving the old URL rendered with no signal.
export function MeshStatusView({ status, reason }: { status: MeshStatus | null; reason?: string | null }) {
    if (status === null) return <p className="dim">…</p>; // AddDeviceCard's placeholder until the first GET lands
    const url = status.overlayIp && status.port ? `http://${status.overlayIp}:${status.port}` : "";

    if (status.state === "up" && url) {
        // join.tsx's copy-button pattern via the kit CopyButton: clipboard API + execCommand fallback for the
        // plain-http mesh URL, 1500 ms "copied" flip on the button itself.
        return (
            <>
                {/* a poll that failed after a first success keeps the last-known URL (it may well still work) but
                    says out loud the state is stale and why — the dashboard's stale line, same shape. */}
                {reason != null && <p className="warn" id="mesh-stale">stale — {reason}</p>}
                {/* plan #125 C2: the URL and its copy button are cells of one rows-grid — the kit label/control
                    pattern the client rows use (no htmlFor: the URL is text, not a control's label). */}
                <div className="mesh-url-row rows-grid">
                    <Text tone="mono" className="row-label">{url}</Text>
                    <div className="row-cell">
                        <CopyButton id="mesh-copy" text={url} />
                    </div>
                </div>
                {/* task 04's reminder, verbatim: full admin — same token as loopback — joined with the internet-exit
                    role (plan server-embedded-exit-node step 2.3): plan #84 AC3 states the overlay address exactly
                    once, in the URL above; this one line keeps both meanings without repeating it. */}
                <p className="dim">full admin on the mesh — sign in with the same token as loopback; the same address is the internet exit — natted egress from this server.</p>
            </>
        );
    }

    if (status.state === "starting") return <p className="dim">joining the mesh — the address appears once this server registers…</p>;

    // disabled, or an up payload without a usable address: say why in one muted line.
    return <p className="dim">{reason || "not on the mesh — server node unavailable; admin stays loopback-only."}</p>;
}

export default function MeshAccessCard() {
    const { api } = useAdmin();
    // Last good response + a fetch-failure reason (a failed fetch keeps showing its reason, not "…").
    const [status, setStatus] = useState<MeshStatus | null>(null);
    const [reason, setReason] = useState<string | null>(null);

    useEffect(() => {
        let live = true; // AddDeviceCard's guard: a late response after unmount is dropped
        const load = () =>
            void api<MeshStatus>("/api/server/mesh").then(
                (d) => {
                    if (!live) return;
                    setStatus(d);
                    setReason(null);
                },
                // A rejected token shows itself in the gate (vanilla returned silently too); anything else becomes the reason line.
                (e: Error) => {
                    if (live && !String(e.message).includes("unauthorized")) setReason(String(e.message));
                },
            );
        load();
        const t = setInterval(load, 30_000); // ClientsTable's cadence — events are not wired for node state
        return () => {
            live = false;
            clearInterval(t);
        };
    }, [api]);

    return (
        // plan #66 P4: the .mesh-card chrome is the kit page Section (the flow gap above it stays app-side, on
        // #mesh-access in style.css), the head the kit SectionHead
        <Section id="mesh-access">
            <SectionHead title="mesh access" />
            <MeshStatusView status={status} reason={reason} />
        </Section>
    );
}
