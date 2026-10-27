// Plan mesh-only-mode: the one hint every gated surface shows while the route mode is Mesh only.
export const MESH_ONLY_HINT = "mesh only — internet, DNS and exit routing are untouched";

// Plan full-tunnel-app-domain-rules: the Routing page's rule/group/observation/capture controls act in Full tunnel (every non-exit-node
// session applies the domain rules) and are inert only in Mesh only — plus, inside Full tunnel, on a host without per-destination
// routing (Android: platform.localExit === false), which explains itself with its own reason. Returns the dim hint, or null = active.
export function routingInertHint(routeMode: string, platform?: { name?: string | null; localExit?: boolean; localExitReason?: string | null } | null): string | null {
  if (routeMode === "mesh") return MESH_ONLY_HINT;
  if (platform?.localExit === false) {
    const why = platform.localExitReason?.trim();
    return `domain rules are not available on ${platform.name || "this device"}${why ? ` — ${why}` : ""}; rules are kept, not applied`;
  }
  return null;
}
