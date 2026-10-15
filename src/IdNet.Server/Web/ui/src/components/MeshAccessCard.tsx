// Compact "Mesh access" dashboard card (plan server-mesh-web-ui task 04 + server-embedded-exit-node step 2.3): where
// this admin panel answers inside the mesh, and the embedded exit node's state. Reads GET /api/server/mesh
// ({ state, overlayIp?, port?, exit: { state, overlayIp?, reason? } } — null-omitted) on mount and every 30 s,
// ClientsTable's refresh cadence; no SSE event exists for node state, so polling is the sibling pattern.
import { useEffect, useState } from "react";
import type { ExitStatus, MeshStatus } from "../types";
import { useAdmin } from "../store";

// Pure view of one endpoint response — exported so all three states can be rendered against mocked payloads without fetch/context.
export function MeshStatusView({ status, reason }: { status: MeshStatus | null; reason?: string | null }) {
    const [copied, setCopied] = useState(false); // join.tsx's copy-button pattern: 1500 ms "copied" flip on the button itself

    if (status === null) return <p className="dim">…</p>; // AddDeviceCard's placeholder until the first GET lands
    const url = status.overlayIp && status.port ? `http://${status.overlayIp}:${status.port}` : "";

    if (status.state === "up" && url) {
        // join.tsx copy() verbatim incl. the execCommand fallback — the mesh URL is plain http, where clipboard needs it too.
        const copy = () => {
            const done = () => {
                setCopied(true);
                setTimeout(() => setCopied(false), 1500);
            };
            if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(url).then(done, done);
            else {
                const i = document.createElement("input");
                document.body.appendChild(i);
                i.value = url;
                i.select();
                try {
                    document.execCommand("copy");
                } catch {
                    /* leave the selectable text as the fallback */
                }
                i.remove();
                done();
            }
        };
        return (
            <>
                <div className="mesh-url-row">
                    <span className="mono">{url}</span>
                    <button id="mesh-copy" className="ghost" onClick={copy}>
                        {copied ? "copied" : "copy"}
                    </button>
                </div>
                {/* task 04's reminder, verbatim: full admin — same token as loopback */}
                <p className="dim">full admin on the mesh — sign in with the same token as loopback.</p>
            </>
        );
    }

    if (status.state === "starting") return <p className="dim">joining the mesh — the address appears once this server registers…</p>;

    // disabled, or an up payload without a usable address: say why in one muted line.
    return <p className="dim">{reason || "not on the mesh — self-node unavailable; admin stays loopback-only."}</p>;
}

// The embedded exit node's line (plan server-embedded-exit-node step 2.3): always launched by the server, so the
// interesting states are where it stands — up (with the overlay IP its :53 answers on), starting, or disabled (why).
// Exported pure like MeshStatusView above for the same render-against-mocked-payload reason.
export function ExitStatusView({ exit }: { exit: ExitStatus | null }) {
    if (exit === null) return <p className="dim">…</p>; // placeholder until the first GET lands (same as the self-node view)
    if (exit.state === "up" && exit.overlayIp)
    {
        return (
            <p className="dim">
                internet exit: <span className="mono">{exit.overlayIp}</span> — mesh dns (*.idnet + DoH) and natted egress from this server.
            </p>
        );
    }

    if (exit.state === "starting") return <p className="dim">internet exit: joining the mesh…</p>;
    return <p className="dim">{exit.reason ? `internet exit unavailable — ${exit.reason}` : "internet exit unavailable."}</p>;
}

export default function MeshAccessCard() {
    const { api } = useAdmin();
    // Last good response + a fetch-failure reason (an old server without the endpoint keeps showing its reason, not "…").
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
        <div id="mesh-access" className="mesh-card">
            <h2>mesh access</h2>
            <MeshStatusView status={status} reason={reason} />
            {/* plan server-embedded-exit-node step 2.3 — the exit node's state rides the same response */}
            <ExitStatusView exit={status?.exit ?? null} />
        </div>
    );
}
