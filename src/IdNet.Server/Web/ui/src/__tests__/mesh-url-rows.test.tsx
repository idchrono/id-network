// plan #125 C2 (task 12): the server's URL + copy rows are kit rows-grid label/control groups — the URL text
// is the label cell (no htmlFor: it labels nothing; the copy button carries its own aria-label through the kit),
// the copy button the control cell, so the button sits on the control track instead of trailing the text.
// The wrapper keeps its .mesh-url-row class (the textContent contract the dashboard tests read).
import { cleanup, render } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { MeshStatusView } from "../components/MeshAccessCard";

afterEach(cleanup);

describe("mesh URL rows are rows-grid groups (plan #125 C2)", () => {
  it("the #mesh-access row renders URL and copy button as cells of one kit rows-grid", () => {
    const { container } = render(<MeshStatusView status={{ state: "up", overlayIp: "100.64.0.1", port: 8787 }} reason={null} />);
    const row = container.querySelector(".mesh-url-row");
    expect(row).not.toBeNull();
    expect(row!.classList.contains("rows-grid"), "the kit label/control class rides the wrapper").toBe(true);
    const label = row!.querySelector(".row-label");
    expect(label, "the URL is the label cell").not.toBeNull();
    expect(row!.firstElementChild).toBe(label);
    expect(label!.textContent).toContain("100.64.0.1");
    const cell = row!.querySelector(".row-cell");
    expect(cell!.parentElement).toBe(row);
    expect(cell!.querySelector("#mesh-copy"), "the copy button is the control cell's content").not.toBeNull();
    // textContent contract: the dashboard prose survives the restructure
    expect(row!.textContent).toContain("100.64.0.1");
  });

  it("a stale card keeps the reason line above the grid and the reminder line below", () => {
    const { container } = render(<MeshStatusView status={{ state: "up", overlayIp: "100.64.0.1", port: 8787 }} reason="poll failed" />);
    const stale = container.querySelector("#mesh-stale");
    expect(stale!.textContent).toBe("stale — poll failed");
    const row = container.querySelector(".mesh-url-row.rows-grid")!;
    expect(stale!.compareDocumentPosition(row) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(container.textContent).toContain("sign in with the same token as loopback"); // the trimmed #189 reminder still renders below the grid
  });
});

// Spec #334: the embedded node is the mesh's built-in internet exit again — the up state carries one exit line whose
// three shapes are the whole operator story (approved+on / approval outstanding / approved but NAT broken).
describe("the Mesh access card's exit line (spec #334)", () => {
  const up = { state: "up" as const, overlayIp: "100.64.0.1", port: 8787 };

  it("an approved node with NAT installed reads on", () => {
    const { container } = render(<MeshStatusView status={{ ...up, gateway: true, exitNat: { ok: true } }} />);
    const line = container.querySelector("#mesh-exit")!;
    expect(line.textContent).toBe("exit node — on (this host NATs the mesh's internet)");
    expect(line.classList.contains("warn")).toBe(false);
  });

  it("an up but unapproved node asks for the Devices approval", () => {
    const { container } = render(<MeshStatusView status={{ ...up, gateway: false, exitNat: { ok: true } }} />);
    expect(container.querySelector("#mesh-exit")!.textContent).toBe("exit node — awaiting gateway approval in Devices");
  });

  it("a failed NAT setup folds its reason into a warn line, even when approved", () => {
    const { container } = render(<MeshStatusView status={{ ...up, gateway: true, exitNat: { ok: false, reason: "iptables: permission denied" } }} />);
    const line = container.querySelector("#mesh-exit")!;
    expect(line.textContent).toBe("exit node — degraded: iptables: permission denied");
    expect(line.classList.contains("warn")).toBe(true);
  });

  it("a starting or disabled node renders no exit line", () => {
    const { container } = render(<MeshStatusView status={{ state: "starting" }} />);
    expect(container.querySelector("#mesh-exit")).toBeNull();
  });

  it("a payload without the gateway field (pre-#334 or non-Linux host) renders no exit line", () => {
    const { container } = render(<MeshStatusView status={{ ...up }} />);
    expect(container.querySelector("#mesh-exit")).toBeNull();
    expect(container.textContent).not.toContain("exit node");
  });
});
