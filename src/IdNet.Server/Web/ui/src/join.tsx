import "@idnet/ui/themes.css"; // plan #66 P7 (decision 8): the join page reads the token home now — dark as before, light with the OS; join.html keeps only layout, no palette
import { useEffect, useState } from "react";
import type { ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { CopyButton, MonoBlock, Text } from "@idnet/ui"; // plan #66 P1: kit atoms only — the page stays standalone (no app stylesheet; themes.css carries the tokens)
import type { JoinLinkStatus } from "./types";

// Port of the join-page script in Web/static/join.html:54-83. There is no server substitution anymore, so the token
// IS the last path segment; all config urls are built from location, so reverse-proxied hosts "just work" client-side.
// The page now asks GET <url>/status first (plan #81 item 3): a dead link renders the same shell with a stated reason
// instead of the phone landing on a bare 404, and the download control fetches the config — so a link spent between
// the probe and the click shows the server's error visibly instead of saving a 404 body as a .json file.

const REASONS: Record<string, string> = {
    expired: "This join link has expired.",
    "already used": "This join link has already been used — the config was delivered once.",
    replaced: "This join link was replaced — the server administrator generated a new one.",
    unknown: "This join link is unknown to this server — it was never issued here, or the server has restarted since.",
};

function statusHeadline(status: JoinLinkStatus): string {
    const reason = status.reason ?? "unknown";
    return REASONS[reason] ?? `This join link no longer works (${reason}).`;
}

export function Join(): ReactNode {
    // The template compared the path token against its embedded one — with no embedding left, this keeps a url sanity
    // check: without a usable token in the path fail clearly instead of building a dead deep link (same card/message).
    const pathToken = location.pathname.split("/").pop() || "";
    const matchesUrl = pathToken !== "" && location.pathname.endsWith("/" + pathToken);

    const [status, setStatus] = useState<JoinLinkStatus | null>(null); // null: the probe is still in flight
    const [probeFailed, setProbeFailed] = useState(false); // server unreachable / not wired — say so instead of hanging
    const [downloadError, setDownloadError] = useState<string | null>(null); // surfaced in place of saving a file

    useEffect(() => {
        if (!matchesUrl) {
            return;
        }
        let open = true;
        // The probe must never consume: /status is non-consuming by contract, same rule as viewing the page.
        fetch(`${location.origin}${location.pathname}/status`, { cache: "no-store" })
            .then((res) => (res.ok ? (res.json() as Promise<JoinLinkStatus>) : Promise.reject(new Error(String(res.status)))))
            .then((s) => {
                if (open) setStatus(s);
            })
            .catch(() => {
                if (open) setProbeFailed(true);
            });
        return () => {
            open = false;
        };
    }, []);

    if (!matchesUrl) {
        return (
            <>
                <h1>idnet</h1>
                <p>This page does not match its url — open the join link again from the server web ui.</p>
            </>
        );
    }

    if (probeFailed) {
        return (
            <>
                <h1>idnet <span className="dim">join a network</span></h1>
                <p>Could not reach the server to check this link — reload the page to try again.</p>
            </>
        );
    }

    if (status === null) {
        return (
            <>
                <h1>idnet <span className="dim">join a network</span></h1>
                <p>Checking this join link…</p>
            </>
        );
    }

    if (!status.live) {
        // Dead link: the shell with the truth, and no controls that could only fail — the download button and the
        // app deep link would just hand the phone a 404 or a stale url.
        return (
            <>
                <h1>idnet <span className="dim">join a network</span></h1>
                <Text tone="warn" as="p" id="join-reason">{statusHeadline(status)}</Text>
                <p>If this device still needs to join, ask the server administrator to generate a new join link in the web ui.</p>
            </>
        );
    }

    const cfgUrl = location.origin + location.pathname + "/config";

    const download = async () => {
        setDownloadError(null);
        try {
            const res = await fetch(cfgUrl, { cache: "no-store" });
            if (!res.ok) {
                // The link died after the probe said live (raced redemption) — surface the server's reason on the
                // page instead of letting the browser save the 404 body as a config file.
                const body = (await res.json().catch(() => null)) as { error?: string } | null;
                setDownloadError(body?.error || `The server refused the download (HTTP ${res.status}).`);
                return;
            }
            const name = /filename="?([^"]+)"?/.exec(res.headers.get("Content-Disposition") ?? "")?.[1] ?? "idnet-config.json";
            const url = URL.createObjectURL(await res.blob());
            const a = document.createElement("a");
            a.href = url;
            a.download = name;
            a.click();
            URL.revokeObjectURL(url);
        } catch {
            setDownloadError("Could not download the config — check your connection and try again.");
        }
    };

    return (
        <>
            <h1>idnet <span className="dim">join a network</span></h1>
            <p>This is a <strong>one-time</strong> join link for a new device: the first import consumes it, and it expires 10 minutes after it was created.</p>
            <MonoBlock variant="link">{location.href}</MonoBlock>
            <a id="open-app" className="act primary" href={"idnet://join?url=" + encodeURIComponent(cfgUrl)}>Open in idnet app</a>
            <button id="download" className="act" type="button" onClick={download}>Download config (.json)</button>
            {downloadError !== null && <Text tone="warn" as="p" id="download-error">{downloadError}</Text>}
            <CopyButton id="copy" className="act" text={location.href} copiedLabel="copied">Copy link</CopyButton>
            {/* plan #83 item 6: the page cannot know what the device has installed, so the downloads index is always
                offered as the not-installed fallback — absolute path, same style as the downloads page's own links. */}
            <p>Don't have the idnet app on this device yet? <a id="get-app" href="/downloads/">Download it</a>, then open this link again to finish joining.</p>
            <Text tone="warn" as="p">The link carries this device's private key — keep it to yourself. If it stops working, generate a new one in the server web ui.</Text>
        </>
    );
}

// The generated single-file page (join.html) owns a #root div; the vitest tests import Join directly and mount
// their own container, so the auto-mount must not fire (nor throw) without one.
const root = document.getElementById("root");
if (root) {
    createRoot(root).render(<Join />);
}
