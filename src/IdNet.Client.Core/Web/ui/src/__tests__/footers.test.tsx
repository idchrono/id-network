// plan #125 C5 (task 11): every client modal footer renders through the kit ModalFooter — the `.btns`
// contract container, actions right-aligned (a CSS fact, pinned by the kit story), the PRIMARY BUTTON LAST
// in DOM order, the error line passed through the `error` prop (reserved left slot via CSS order). Each test
// opens its modal for real and reads the footer markup; the restart overlay is store-dispatch-only state
// (no fetch seed reaches it — the dismiss-only footer is reviewed in code, deviation note in the task file).
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  document.body.innerHTML = ""; // portals out of the container go too
  history.replaceState(null, "", "/");
});

const STATE = {
  state: "connected", status: "connected", peers: [], appVersion: "1.0",
  platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true },
  gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }], routeMode: "full",
};
const ROUTING = { localSubnets: [], exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } };
const PROFILES = { profiles: [{ id: "p1", name: "home", host: "h", tcpPort: 1, udpPort: 2 }], activeId: "p1" };

async function boot(hash: string) {
  stubServer({ "/api/state": STATE, "/api/routing": ROUTING, "/api/profiles": PROFILES });
  history.replaceState(null, "", hash);
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

const dlg = () => document.querySelector('[role="dialog"]')!;
const footer = (label: string) => {
  const box = dlg().querySelector(".btns");
  expect(box, `${label}: the footer is the kit contract container`).not.toBeNull();
  const buttons = [...box!.querySelectorAll("button")];
  expect(buttons.length, label).toBeGreaterThan(0);
  return { box: box!, buttons };
};

describe("client modal footers follow the C5 contract (plan #125)", () => {
  it("profile modal: cancel first, primary save last, reserved #m-error line", async () => {
    const c = await boot("/#/profiles");
    const edit = [...c.querySelectorAll<HTMLButtonElement>("#page-profiles button")].find((b) => b.getAttribute("aria-label") === "edit this profile")!;
    act(() => edit.click());
    const { box, buttons } = footer("profile modal");
    expect(buttons.map((b) => b.id)).toEqual(["m-cancel", "m-save"]);
    expect(buttons[buttons.length - 1].classList.contains("primary")).toBe(true);
    expect(box.querySelector("p.error#m-error")).not.toBeNull();
  });

  it("import modal: cancel first, primary import last, reserved #i-error line", async () => {
    const c = await boot("/#/connection");
    act(() => (c.querySelector('[data-page="profiles"]') as HTMLButtonElement).click());
    await settle();
    act(() => (c.querySelector("#import-cfg") as HTMLButtonElement).click());
    const { box, buttons } = footer("import modal");
    expect(buttons.map((b) => b.id)).toEqual(["i-cancel", "i-ok"]);
    expect(buttons[buttons.length - 1].classList.contains("primary")).toBe(true);
    expect(box.querySelector("p.error#i-error")).not.toBeNull();
  });

  it("add-app modal: the single close button is the whole footer, no error line", async () => {
    stubServer({ "/api/state": STATE, "/api/routing": ROUTING, "/api/apps": { apps: [] } });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    await settle();
    act(() => (view.container.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    const { box, buttons } = footer("add-app modal");
    expect(buttons.map((b) => b.id)).toEqual(["add-app-close"]);
    expect(box.querySelector("p.error")).toBeNull(); // no error prop → no reserved line
  });

  it("firewall add-rule modal: cancel first, primary add last, reserved #ar-error line", async () => {
    const c = await boot("/#/firewall");
    act(() => (c.querySelector("#add-access-rule") as HTMLButtonElement).click());
    const { box, buttons } = footer("access-rule modal");
    expect(buttons.map((b) => b.id)).toEqual(["ar-cancel", "ar-save"]);
    expect(buttons[buttons.length - 1].classList.contains("primary")).toBe(true);
    expect(box.querySelector("p.error#ar-error")).not.toBeNull();
  });

  it("useConfirm dialog (kit footer): cancel first, the confirming action LAST", async () => {
    const c = await boot("/#/profiles");
    const del = [...c.querySelectorAll<HTMLButtonElement>("#page-profiles button")].find((b) => b.getAttribute("aria-label") === "delete this profile")!;
    act(() => del.click());
    const { buttons } = footer("useConfirm dialog");
    expect(buttons.map((b) => b.id)).toEqual(["confirm-cancel", "confirm-ok"]);
    expect(buttons[buttons.length - 1].classList.contains("danger")).toBe(true); // profile delete is a danger action
  });

  it("port-forward modal: cancel first, primary add last, reserved #pf-error line", async () => {
    const c = await boot("/#/firewall");
    act(() => (c.querySelector("#add-port-forward") as HTMLButtonElement).click());
    const { box, buttons } = footer("port-forward modal");
    expect(buttons.map((b) => b.id)).toEqual(["pf-cancel", "pf-save"]);
    expect(buttons[buttons.length - 1].classList.contains("primary")).toBe(true);
    expect(box.querySelector("p.error#pf-error")).not.toBeNull();
  });
});
