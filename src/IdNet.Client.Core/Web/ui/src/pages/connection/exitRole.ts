import type { StateFrame } from "../../types";

// Plan exit-node-role honesty (#181): the exit role is a PROCESS fact — DesktopApp.ExitNode, stamped by the launch line
// (--exit-node / IDNET_EXIT_NODE), reported by /api/state.exitNode in EVERY state (idle included), with no runtime toggle
// anywhere. Pages the role voids (Traffic, DNS observation) gate on THIS, never on the OS name — the role runs on any
// Linux host, and a plain Linux consumer must keep active pages.
export function exitRoleActive(st?: StateFrame | null): boolean {
  return st?.exitNode === true;
}

// The disabled-page banner (Traffic + DNS): what the role is, why the page is inert, and how to leave. Null when the role
// is off (callers render nothing). When the last exit session's NAT setup failed (`exitNat.ok === false`) the recorded
// reason rides along — the honest exit node says so right where its operators look for routing.
export function exitRoleBanner(st?: StateFrame | null): string | null {
  if (!exitRoleActive(st)) {
    return null;
  }

  const nat = st?.exitNat;
  const degraded =
    nat && nat.ok === false
      ? ` The last exit-NAT setup FAILED${nat.reason ? ` — ${nat.reason}` : ""}: mesh members can reach this host, but their traffic will not leave it until the session is re-established (the doctor's exit-nat check names the failing command).`
      : "";
  return `This device is the mesh's exit node — started with --exit-node, and it advertises itself to every member. Traffic rules and DNS observation here do not apply to its own connections: the exit session forwards what members send, nothing more. Leaving the role = restart this client WITHOUT --exit-node — there is no toggle.${degraded}`;
}
