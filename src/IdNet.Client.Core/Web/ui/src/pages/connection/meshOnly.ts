// Plan mesh-only-mode: the one hint every gated surface shows while the route mode is Mesh only.
export const MESH_ONLY_HINT = "mesh only — internet, DNS and exit routing are untouched";

// Plan route-mode-selector: the Routing page's rule/group/observation controls act only in Domain routing — the dim hint they
// show in every other mode (Mesh only keeps its own words above).
export const DOMAIN_ONLY_HINT = "applies only in Domain routing — pick it as the Routing mode on the Connection page; rules are kept, not applied";

export function routingInertHint(routeMode: string): string | null {
  if (routeMode === "domains") return null;
  return routeMode === "mesh" ? MESH_ONLY_HINT : DOMAIN_ONLY_HINT;
}
