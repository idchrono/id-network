// Compact "Mesh access" dashboard card (plan single-server-mesh-identity task 02): where this admin panel answers
// inside the mesh. One embedded mesh node (device `server`) is the admin UI's overlay host and the mesh's built-in
// internet exit (spec #334 — effective once approved in Devices). Reads GET /api/server/mesh
// ({ state, overlayIp?, port?, reason?, gateway?, exitNat? } — null-omitted) on mount and every 30 s, ClientsTable's
// refresh cadence; no SSE event exists for node state, so polling is the sibling pattern. Since plan #84 task 07 it
// renders on the Dashboard tab (moved off Devices); the dashboard's mesh tile keeps only the state word so the address
// is stated once — here, in the admin URL.
import { useEffect, useState } from "react";
import { CopyButton, Panel, Text } from "@idnet/ui"; // plan #66 P1: the shared copy button + text tones; plan #155: the card is a kit Panel
import type { MeshStatus } from "../types";
import { useAdmin } from "../store";

// Pure view of one endpoint response — exported so all states can be rendered against mocked payloads without fetch/context.
// `reason` is the caller's fetch-failure reason: with a last-known state it marks the card stale (plan #81 task 06)
// instead of leaving the old URL rendered with no signal.
export function MeshStatusView({ status, reason }: { status: MeshStatus | null; reason?: string | null }) {
    if (status === null) return <p className="dim">…</p>; // AddDeviceCard's placeholder until the first GET lands
    const url = status.overlayIp && status.port ? `http://${status.overlayIp}:${status.port}` : "";

    if (status.state === "up" && url) {
        // spec #334: the built-in exit role, one line — degraded wins over the role's approval state (a NAT failure is
        // the actionable fact), approved reads "on", and an unapproved claim says exactly what the operator must do.
        // The line is gated on `gateway` being PRESENT: a pre-#334 (or non-Linux host) payload omits it, and such a
        // card must not claim a role this server does not report.
        const exitDegraded = status.gateway !== undefined && status.exitNat?.ok === false;
        const exitLine = status.gateway === undefined
            ? null
            : exitDegraded
              ? `exit node — degraded: ${status.exitNat?.reason ?? "NAT setup failed"}`
              : status.gateway
                ? "exit node — on (this host NATs the mesh's internet)"
                : "exit node — awaiting gateway approval in Devices";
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
                {/* spec #334: the exit role the node carries — on / awaiting approval / NAT degraded, one line;
                    omitted entirely when the payload carries no `gateway` (pre-#334 / non-Linux host). */}
                {exitLine !== null && (
                    <p className={exitDegraded ? "warn" : "dim"} id="mesh-exit">{exitLine}</p>
                )}
                {/* task 04's reminder, trimmed by #189: full admin — same token as loopback; the old
                    "and this address is the internet exit" half is now its own line above. plan #84 AC3 states
                    the overlay address exactly once, in the URL above. */}
                <p className="dim">full admin on the mesh — sign in with the same token as loopback.</p>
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
        // plan #155: the card is a kit Panel — the head carries the title, the body the live address and its copy key
        <Panel id="mesh-access" title="mesh access" subtitle="the address devices reach this server at">
            <MeshStatusView status={status} reason={reason} />
        </Panel>
    );
}
