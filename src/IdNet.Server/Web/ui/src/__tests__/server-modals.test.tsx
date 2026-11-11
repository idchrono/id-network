// plan #125 C5 (task 15, spec AC8 server half): every server footer is the ONE ModalFooter contract —
// a `.btns` container (the kit class rides the component), the actions right-aligned, the PRIMARY button
// LAST (the kit's `order` rule pins the error left, so the DOM assertion is the order itself), the error
// line a `.btns .error` sibling when the form has one. Renders every footer the pages own: the security
// enable/setup footers, the proxy save, the backups settings row, both downloads cards, the add-device
// modal and the rename card.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle } from "./fakeServer";

const { toCanvasMock } = vi.hoisted(() => ({ toCanvasMock: vi.fn(async (..._args: unknown[]): Promise<void> => undefined) }));
vi.mock("qrcode", () => ({ toCanvas: toCanvasMock })); // the security setup QR needs no 2d context

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

// The contract for one footer: it is the kit container; of its buttons the LAST is the primary action
// (variant primary rides the `primary` class — kit Button). `of` scopes the lookup to one card's footer.
function expectPrimaryLast(label: string, of?: Element) {
  const bars: Element[] = of ? [of] : [...document.querySelectorAll(".btns")];
  expect(bars.length, label).toBeGreaterThan(0);
  const bar = bars[0];
  const btns = [...bar.querySelectorAll("button")];
  expect(btns.length, `${label}: has buttons`).toBeGreaterThan(0);
  expect(btns[btns.length - 1].classList.contains("primary"), `${label}: the primary button is LAST`).toBe(true);
}

const byText = (text: string): HTMLButtonElement | undefined =>
  [...document.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === text);
const hasText = (text: string): HTMLButtonElement | undefined =>
  [...document.querySelectorAll<HTMLButtonElement>("button")].find((b) => (b.textContent ?? "").includes(text));

async function boot() {
  return renderAuthed({
    "/api/security/status": { enabled: false, hasPendingSetup: false },
    "/api/backups": { config: { enabled: false, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [] },
    "/api/downloads": { enabled: true, dir: "/var/lib/idnet/downloads", versions: [] },
    "/api/clients": {
      clients: [{ clientId: "c-joined", name: "laptop", nodeIdHex: "aa01", online: true, overlayIp: "100.64.0.2", lastSeenUtc: "2026-01-15T11:59:00.000Z" }],
    },
  });
}

const openTab = async (label: string) => {
  const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label)!;
  fireEvent.click(btn);
  await settle();
};

describe("server footers are the shared ModalFooter contract (plan #125 C5)", () => {
  it("proxy save, security enable and the security setup panel all end with their primary button", async () => {
    await boot();
    await openTab("Access");
    // proxy form footer: the single #proxy-save primary is the last control; the error line stays a .btns sibling
    const proxyBar = document.querySelector("#proxy-save")!.closest(".btns")!;
    expectPrimaryLast("proxy save footer", proxyBar);
    expect(proxyBar.querySelector(".error"), "the proxy error line rides the footer").not.toBeNull();
    // security footer (disabled state): the enable primary is last; #security-error is the .btns error
    const secBar = document.querySelector("#security-enable")!.closest(".btns")!;
    expectPrimaryLast("security enable footer", secBar);
    expect(secBar.querySelector("#security-error")).not.toBeNull();
    // the setup panel (regenerate/cancel/confirm): confirm closes the row
    fireEvent.click(document.querySelector("#security-enable")!);
    await settle();
    const setupBar = document.querySelector("#security-confirm")!.closest(".btns")!;
    expectPrimaryLast("security setup footer", setupBar);
    expect(setupBar.querySelector("#security-setup-regenerate"), "regenerate reads before the primary").not.toBeNull();
    expect(setupBar.querySelector("#security-cancel")!.compareDocumentPosition(document.querySelector("#security-confirm")!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("backups settings and both downloads cards keep their primaries last with the error inside the row", async () => {
    await boot();
    await openTab("Maintenance");
    const bkBtn = byText("create now");
    if (!bkBtn) throw new Error("no create-now: " + [...document.querySelectorAll("button")].map((b) => b.textContent).join("|"));
    const bkBar = bkBtn.closest(".btns")!;
    expectPrimaryLast("backups footer", bkBar);
    expect(bkBar.querySelectorAll("button")[0].textContent, "save settings reads first").toBe("save settings");
    expect(bkBar.querySelector(".error"), "the backups error line is a footer sibling").not.toBeNull();

    if (!document.querySelector("#dl-source-error")) throw new Error("no #dl-source-error; sections: " + [...document.querySelectorAll("[id^='dl-']")].map((e) => e.id).join(",") + " | btns: " + document.querySelectorAll(".btns").length);
    const dlBar = document.querySelector("#dl-source-error")!.closest(".btns")!;
    expectPrimaryLast("downloads source footer", dlBar);
    // the publish footer: upload & publish primary is the bar's last control
    const pubBar = hasText("upload & publish")!.closest(".btns")!;
    expectPrimaryLast("downloads publish footer", pubBar);
  });

  it("the add-device and rename cards close with OK after cancel", async () => {
    await boot();
    fireEvent.click(document.querySelector("[id^='add-device'], #add-device") ?? byText("+ add device")!);
    await settle();
    const ok = byText("OK")!;
    const bar = ok.closest(".btns")!;
    expect(bar, "the add-device modal footer").not.toBeNull();
    const cancel = [...bar.querySelectorAll("button")].find((b) => b.textContent === "cancel")!;
    const barButtons = [...bar.querySelectorAll("button")];
    expect(barButtons[barButtons.length - 1]).toBe(ok); // cancel → OK: primary LAST
    expect(cancel.compareDocumentPosition(ok) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    // the rename card opens from a joined client's row action
    await openTab("Overview");
    const rename = [...document.querySelectorAll<HTMLButtonElement>("#clients .row-actions button")].find((b) => (b.textContent ?? "").includes("rename"));
    if (!rename) throw new Error("the rename row action is missing from the joined client's row");
    fireEvent.click(rename);
    await settle();
    const renameOk = [...document.querySelectorAll<HTMLButtonElement>(".btns button")].filter((b) => b.textContent === "OK").pop()!;
    const rbar = renameOk.closest(".btns")!;
    const rbtns = [...rbar.querySelectorAll("button")];
    expect(rbtns[rbtns.length - 1]).toBe(renameOk);
  });
});
