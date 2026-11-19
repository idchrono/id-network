// The staleness flag (issue #271): while the client's build stamp is strictly older than the server's, a warn badge rides
// the header version line (bar form #ver and the ☰ compact footer alike) — the silent NO-offer path the offer-only badges
// never covered: a server ahead of this build flags even when no source publishes an update (the badge promises navigation
// to the updates card, not an install). Judgement is stampOlder (utils): missing or dev-shaped stamps never flag — the cue
// can miss, never lie. Its own store subscriber like UpdateBadge/UnsavedDot: booleans only, so the shell never re-renders
// on it. Press dispatches the same page select the nav strip does (the shell syncs the hash from the store) and scrolls
// the always-mounted updates card into view.
import { Badge } from "@idnet/ui";
import { useClient } from "../client";
import { useStore } from "../store";
import { stampOlder } from "../utils";

export default function StaleBuildFlag() {
  const { d } = useClient();
  const stale = useStore((s) => stampOlder(s.st.appVersion, s.st.serverVersion));

  if (!stale) return null;
  return (
    <button
      type="button"
      className="stale-flag"
      onClick={() => {
        d({ type: "page", page: "connection" });
        // The page switch commits AFTER this handler returns, so the scroll waits a frame: #page-connection is still
        // display:none here, and scrolling a hidden element is a no-op in a real browser. jsdom ships no scrollIntoView —
        // the guarded call keeps the press test honest.
        requestAnimationFrame(() => document.getElementById("updates-card")?.scrollIntoView?.({ block: "start" }));
      }}
    >
      <Badge tone="warn" title="this client is older than its server — updates live on the Connection page">older</Badge>
    </button>
  );
}
