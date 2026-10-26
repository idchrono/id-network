// The per-app tunnel access card (plan android-web-ui-parity task 09) — the Android-only surface that replaces the old native
// AppPickerActivity: launcher-visible apps with checkboxes deciding WHOSE traffic enters the tunnel. Semantics carried over verbatim:
// NOTHING checked = every app routed (the picker's implicit ALL row); checking specific apps restricts the tunnel to exactly those,
// everything else keeps direct egress. Persisted machine-wide in routing.json via PUT /api/routing { allowedApps }, applied at the
// NEXT connect (Android bakes AddAllowedApplication into VpnService.Builder.Establish). Gated strictly on
// /api/state.platform.name === "android": on desktop this renders nothing AND fetches neither /api/apps nor anything else — the
// route itself answers 404 there (no IAppInventory capability registered), so a stale page could not misuse it either.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { AppEntry, AppsResponse } from "../../types";

export default function AppsCard() {
  const { d, api, toast } = useClient();
  // THE gate — PackageManager reports "Android", so compare lowercased; on every other platform nothing renders and nothing fetches.
  const isAndroid = useStore((s) => String(s.st.platform?.name || "").toLowerCase() === "android");
  const allowed = useStore((s) => s.allowedApps);
  const [apps, setApps] = useState<AppEntry[] | null>(null); // candidates fetched once per mount; null until the answer lands

  useEffect(() => {
    if (!isAndroid || apps !== null) return; // never reached on desktop: no /api/apps fetch while platform.name isn't android
    let dead = false;
    api<AppsResponse>("/api/apps")
      .then((r) => !dead && setApps(r.apps || []))
      .catch(() => !dead && setApps([])); // a failed enumeration leaves an empty list — saved picks still render their checks below
    return () => {
      dead = true;
    };
  }, [api, isAndroid, apps]);

  // Optimistic checkbox save mirroring the API contract (the Full-tunnel flip's pattern): patch the store, PUT the whole list,
  // revert + toast on failure. An empty result means "no restriction", exactly what the legacy picker returned for its ALL row.
  const toggle = async (pkg: string) => {
    const prev = allowed;
    const next = prev.includes(pkg) ? prev.filter((p) => p !== pkg) : [...prev, pkg];
    d({ type: "routing-patch", patch: { allowedApps: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ allowedApps: next }) });
      toast(next.length ? `${next.length} app${next.length === 1 ? "" : "s"} will use the tunnel — applies at the next connect` : "allowlist cleared — every app routes through the tunnel at the next connect");
    } catch (e) {
      d({ type: "routing-patch", patch: { allowedApps: prev } }); // the checkboxes never lie about state
      toast((e as Error).message, true);
    }
  };

  if (!isAndroid) return null;

  const selected = new Set(allowed);
  const summaryLine = allowed.length === 0 ? "all apps routed through the VPN" : `only ${allowed.length} app${allowed.length === 1 ? "" : "s"} routed through the VPN`;

  return (
    <section className="card-block" id="apps-card">
      <div className="net-head">
        <h2>Apps routed through the VPN</h2>
        <span className="spacer"></span>
        <ApplyBadge kind="next-connect" />
      </div>
      {/* content diet like the Updates card: a collapsed body keeps a long launcher list off the main view */}
      <details>
        <summary>{summaryLine}</summary>
        {apps === null ? (
          <p className="dim mono">loading apps…</p>
        ) : (
          <div className="apps-list conn-settings">
            {apps.map((a) => (
              <label key={a.package} htmlFor={"app-cb-" + a.package} className="conn-setting" title={a.package}>
                <input id={"app-cb-" + a.package} type="checkbox" checked={selected.has(a.package)} onChange={() => void toggle(a.package)} />{" "}
                {a.label} <span className="dim mono">{a.package}</span>
              </label>
            ))}
          </div>
        )}
        <Hint>Only apps with a launcher icon are listed. Checking specific apps routes ONLY those through the tunnel — everything else keeps direct egress; checking none routes every app. Applies at the next connect.</Hint>
      </details>
    </section>
  );
}
