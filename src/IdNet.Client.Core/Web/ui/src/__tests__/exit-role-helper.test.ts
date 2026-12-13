// Plan exit-node-role honesty (#181), task 05: the shared gate + banner the disabled pages key off. The gate is the PROCESS
// role flag — never the OS name; the banner names --exit-node, the restart-to-leave path, and folds in the recorded NAT
// degradation (reason verbatim, no crash when the field or reason is absent).
import { describe, expect, it } from "vitest";
import { exitRoleActive, exitRoleBanner } from "../pages/connection/exitRole";
import type { StateFrame } from "../types";

const frame = (st: Partial<StateFrame>): StateFrame => ({ state: "idle", ...st });

describe("exitRoleActive", () => {
  it("is the role flag only — idle included, OS never consulted", () => {
    expect(exitRoleActive(frame({ exitNode: true }))).toBe(true);
    expect(exitRoleActive(frame({ state: "connected", exitNode: true }))).toBe(true);
    expect(exitRoleActive(frame({ exitNode: false }))).toBe(false);
    expect(exitRoleActive(frame({}))).toBe(false); // absent field (older server) is never a pretend role
    expect(exitRoleActive(null)).toBe(false);
    expect(exitRoleActive(undefined)).toBe(false);
  });
});

describe("exitRoleBanner", () => {
  it("null while the role is off", () => {
    expect(exitRoleBanner(frame({ exitNode: false }))).toBeNull();
    expect(exitRoleBanner(null)).toBeNull();
  });

  it("names the flag, the restart-to-leave path and says there is no toggle", () => {
    const b = exitRoleBanner(frame({ exitNode: true, exitNat: { ok: true } }))!;
    expect(b).toContain("--exit-node");
    expect(b).toContain("WITHOUT --exit-node");
    expect(b).toContain("no toggle");
    expect(b).not.toContain("FAILED"); // a clean NAT adds no degradation sentence
    expect(b).not.toContain("DNS observation"); // #357: the banner names no retired surface
  });

  it("folds in the NAT degradation with the recorded reason", () => {
    const b = exitRoleBanner(frame({ exitNode: true, exitNat: { ok: false, reason: "sysctl net.ipv4.ip_forward=1 failed: read-only fs" } }))!;
    expect(b).toContain("exit-NAT setup FAILED — sysctl net.ipv4.ip_forward=1 failed: read-only fs");
  });

  it("survives a reason-less or absent exitNat without crashing", () => {
    expect(exitRoleBanner(frame({ exitNode: true, exitNat: { ok: false } }))!).toContain("exit-NAT setup FAILED:");
    expect(exitRoleBanner(frame({ exitNode: true }))).toContain("exit node"); // exitNat absent (no exit session yet) → clean copy
  });
});
