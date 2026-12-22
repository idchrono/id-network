// The Server updates card (spec #461), modelled on the client's Updates panel: the server checks the official feed (GitHub
// Releases) for its own artifact and installs it on ONE confirmed press. The card shows the running build, a "check now"
// button, the #301 last-check line (warn tone only when the feed could not be read, dim for "not newer" / "no artifact"),
// and — only while an offer stands — the Update button behind a confirm that warns about the restart. A server that cannot
// replace its own binary (not root, not started by systemd, an unwritable binary dir) keeps Update disabled and names the
// first failing condition plus the INSTALL.md command that fixes it. While an install runs the card polls the PUBLIC
// GET /api/auth/status until the build stamp changes, then reloads the page into the new build.
// Data: GET /api/server/update on mount and on every SSE `server-update` record (store.serverUpdateRev); the check and run
// replies are the fresh snapshot themselves. No page-specific stylesheet — kit Panel/Button/MonoBlock/CopyButton only.
import { useCallback, useEffect, useRef, useState } from "react";
import { Button, CopyButton, MonoBlock, Panel, useConfirm } from "@idnet/ui";
import { authStatus, checkServerUpdate, getServerUpdate, runServerUpdate } from "../api";
import { useAdmin } from "../store";
import type { ServerUpdateResponse } from "../types";

/** INSTALL.md's server one-liner with `--force` — what re-writes the unit to the root default that can update itself. */
export const SERVER_INSTALL_COMMAND = "curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh -s -- --force";

/** How often the `updating` state asks GET /api/auth/status whether the new build answers. */
export const SERVER_UPDATE_POLL_MS = 2000;

/** The relative age of a check stamp (the client panel's #301 helper): "just now" (< 60 s), "N min ago" (< 60 min),
 *  "N h ago" (< 48 h), otherwise the local date-time; an unparseable stamp answers "" so the line drops its lead. */
export function fmtCheckAge(atUtc: string, now: number = Date.now()): string {
    const at = Date.parse(atUtc);
    if (Number.isNaN(at)) {
        return "";
    }
    const secs = Math.max(0, Math.floor((now - at) / 1000));
    if (secs < 60) {
        return "just now";
    }
    const mins = Math.floor(secs / 60);
    if (mins < 60) {
        return `${mins} min ago`;
    }
    const hours = Math.floor(mins / 60);
    if (hours < 48) {
        return `${hours} h ago`;
    }
    return new Date(at).toLocaleString();
}

/** The last-check line (#301 wording, the official feed named). Spec #461 wants it in EVERY state — unlike the client's
 *  panel, an `ok` check (an offer found) and a `rejected` one (the error line carries the reason) still get their line;
 *  null only before the first check. */
export function serverCheckLine(u: ServerUpdateResponse | null): { tone: string; text: string } | null {
    const check = u?.lastCheck;
    if (!check) {
        return null;
    }
    const when = fmtCheckAge(check.atUtc);
    const lead = when ? `last check ${when} — ` : "";
    if (check.outcome === "ok") {
        return { tone: "dim small", text: `${lead}the official feed offers ${check.detail ? `v${check.detail}` : "a newer build"}` };
    }
    if (check.outcome === "rejected") {
        return { tone: "warn-text", text: `${lead}the official feed's manifest was rejected` };
    }
    if (check.outcome === "unreachable") {
        return { tone: "warn-text", text: `${lead}could not read the official feed${check.detail ? `: ${check.detail}` : ""}` };
    }
    if (check.outcome === "not-newer") {
        const newest = check.detail && check.detail !== u?.latestVersion ? ` (v${check.detail})` : "";
        return { tone: "dim small", text: `${lead}the official feed publishes nothing newer for this server${newest}` };
    }
    if (check.outcome === "no-artifact") {
        return { tone: "dim small", text: `${lead}${check.detail || "the official feed publishes no server build for this host"}` };
    }
    return null; // an outcome this build does not know yet stays silent rather than inventing a reason
}

export interface ServerUpdatePanelProps {
    onState?: (u: ServerUpdateResponse | null) => void; // the Maintenance page's state strip mirrors the snapshot (no second GET)
    pollMs?: number; // the `updating` poll cadence — tests shorten it
    onReload?: () => void; // what a changed build stamp triggers — location.reload() unless a test observes it
}

const reloadPage = (): void => window.location.reload();

export default function ServerUpdatePanel({ onState, pollMs = SERVER_UPDATE_POLL_MS, onReload = reloadPage }: ServerUpdatePanelProps) {
    const { api, toast, store } = useAdmin();
    const ask = useConfirm();
    const [u, setU] = useState<ServerUpdateResponse | null>(null);
    const [checking, setChecking] = useState(false);
    const [running, setRunning] = useState(false);
    const [failed, setFailed] = useState(false); // the last GET failed — a retry line instead of a blank card

    const pull = useCallback(async () => {
        try {
            setU(await getServerUpdate(api));
            setFailed(false);
        } catch {
            setFailed(true);
        }
    }, [api]);

    // First load + every SSE `server-update` record (the store bumps serverUpdateRev) — events are cache invalidation.
    useEffect(() => {
        void pull();
    }, [pull, store.serverUpdateRev]);

    useEffect(() => {
        onState?.(u);
    }, [u, onState]);

    // The restart watch: the process exits after the replace and systemd starts the new binary — the public status probe
    // answers again with a different stamp, and the page reloads into it. Failures while it is down are the expected gap.
    // The watch remembers the build that was running when `updating` began: an SSE-triggered pull can replace the
    // `updating` snapshot with the NEW server's snapshot before the probe sees the stamp change, and that snapshot's
    // different currentVersion reloads too — the watch never ends without reloading once another build answered.
    const updating = u?.state === "updating";
    const current = u?.currentVersion;
    const [watchFrom, setWatchFrom] = useState<string | null>(null);
    const reloaded = useRef(false);
    const reloadOnce = useCallback(() => {
        if (reloaded.current) return;
        reloaded.current = true;
        onReload();
    }, [onReload]);
    useEffect(() => {
        if (!current) return;
        if (watchFrom === null) {
            if (updating) setWatchFrom(current);
            return;
        }
        if (current !== watchFrom) reloadOnce();
        else if (!updating) setWatchFrom(null); // the same build answers without updating — nothing to reload into
    }, [updating, current, watchFrom, reloadOnce]);
    useEffect(() => {
        if (watchFrom === null) return;
        const t = setInterval(() => {
            authStatus()
                .then((st) => {
                    if (st.version && st.version !== watchFrom) reloadOnce();
                })
                .catch(() => {}); // the server is restarting — keep asking
        }, pollMs);
        return () => clearInterval(t);
    }, [watchFrom, pollMs, reloadOnce]);

    const checkNow = async () => {
        setChecking(true);
        try {
            setU(await checkServerUpdate(api)); // the reply IS the fresh snapshot
        } catch (e) {
            toast((e as Error).message, true);
        } finally {
            setChecking(false);
        }
    };

    const install = async () => {
        const version = u?.version ?? "?";
        if (!(await ask({ title: "Update the server", message: `Install v${version}? The server restarts and every client reconnects.`, confirmLabel: "install" }))) return;
        setRunning(true);
        try {
            setU(await runServerUpdate(api)); // 202 + the `updating` snapshot — the restart watch above takes over
            toast(`installing v${version} — the server restarts`);
        } catch (e) {
            toast((e as Error).message, true); // 409/502: the server's actionable reason verbatim
            void pull();
        } finally {
            setRunning(false);
        }
    };

    const available = u?.state === "update-available";
    const outcome = serverCheckLine(u);
    const blocked = u !== null && !u.canInstall && !updating;

    return (
        <Panel
            id="server-update-card"
            title="Server updates"
            subtitle="this server's own build, checked against the official GitHub Releases feed"
            actions={
                <>
                    <Button id="check-server-update" disabled={!u || checking || running || updating} onClick={() => void checkNow()}>
                        {checking ? "checking…" : "check now"}
                    </Button>
                    {available && (
                        <Button
                            id="run-server-update"
                            variant="primary"
                            disabled={running || !u?.canInstall}
                            title={u?.canInstall ? undefined : (u?.installUnavailable ?? undefined)}
                            onClick={() => void install()}
                        >
                            {running ? "installing…" : "Update"}
                        </Button>
                    )}
                </>
            }
        >
            {!u && !failed && <div className="dim">loading…</div>}
            {!u && failed && (
                <p id="server-update-load-failed" className="dim">
                    the server update state could not be read — <Button id="server-update-retry" onClick={() => void pull()}>retry</Button>
                </p>
            )}
            {u && (
                <>
                    <div id="server-update-version" className="mono">running v{u.currentVersion}</div>
                    {u.state === "up-to-date" && <div><b>Up to date</b></div>}
                    {u.state === "error" && <div id="server-update-error" className="warn-text">{u.error || "the last server update check failed"}</div>}
                    {available && (
                        <>
                            <div><b>Update available</b> <span className="dim">— v{u.version || "?"}</span></div>
                            <div className="dim small">Published on GitHub Releases; verified before it replaces this server&rsquo;s binary.</div>
                        </>
                    )}
                    {updating && (
                        <div id="server-update-updating">
                            <b>updating… the server is restarting</b>
                            <div className="dim small">every client reconnects; this page reloads once the new build answers.</div>
                        </div>
                    )}
                    {/* the feed's newest build, unless the offer line or an `ok` check line already names it */}
                    {u.latestVersion && !(available && u.version === u.latestVersion) && !updating && u.lastCheck?.outcome !== "ok" && (
                        <div className="dim mono">feed latest v{u.latestVersion}</div>
                    )}
                    {outcome && <div id="server-update-last-check" className={outcome.tone}>{outcome.text}</div>}
                    {blocked && (
                        <div id="server-update-unavailable">
                            <p className="warn-text">{u.installUnavailable || "this server cannot install updates itself"}</p>
                            <p className="dim small">update this host with INSTALL.md&rsquo;s server command, adding the flags it was installed with:</p>
                            <MonoBlock id="server-update-command">{SERVER_INSTALL_COMMAND}</MonoBlock>
                            <CopyButton id="copy-server-update-command" text={SERVER_INSTALL_COMMAND} />
                        </div>
                    )}
                </>
            )}
        </Panel>
    );
}
