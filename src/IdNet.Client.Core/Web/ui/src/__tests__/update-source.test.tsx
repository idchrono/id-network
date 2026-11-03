// The Updates card's ONE read-only source row (plan single-update-source #53), driven through the real App against fakeServer's
// /api/update mirror: the downloads root announced by the connected server renders as a read-only mono line — with the
// "HTTP — not protected by TLS" badge only while it is an http root — and nothing is editable anymore: no add field, no radio,
// no remove button. Until a connect announces a root the snapshot omits source and the card says there is none yet.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const HTTPS = "https://vpn.example.com/downloads/";
const HTTP = "http://203.0.113.7:8789/downloads/";
const idle = { state: "up-to-date", currentVersion: "1.0", autoUpdate: false };

const card = (root: HTMLElement) => root.querySelector("#updates-card")!;

describe("updates card: the read-only update source", () => {
  it("renders an announced https root read-only — no TLS badge, no hint, and no editing control anywhere in the card", async () => {
    stubServer({ "/api/update": { ...idle, source: HTTPS, sourceInsecure: false } });
    const { view } = await renderAuthed();
    const root = view.container;

    expect(card(root).querySelector("#update-source")?.textContent).toContain(HTTPS);
    expect(card(root).querySelector(".insecure-badge")).toBeNull(); // TLS root → no badge
    expect(card(root).querySelector("#update-no-source")).toBeNull(); // a source stands
    expect(card(root).querySelector("#update-source input")).toBeNull(); // the line is plain text, nothing to edit
    // the list mechanics are gone for good: no table, add field, radio or remove button exists anywhere in the card
    expect(card(root).querySelector("#update-sources")).toBeNull();
    expect(card(root).querySelector("#add-update-source")).toBeNull();
    expect(card(root).querySelector("#update-source-url")).toBeNull();
    expect(card(root).querySelector('input[type="radio"]')).toBeNull();
    expect(card(root).querySelector('button[aria-label="remove"]')).toBeNull();
  });

  it("an http root carries the TLS badge on the same read-only line", async () => {
    stubServer({ "/api/update": { ...idle, source: HTTP, sourceInsecure: true } });
    const { view } = await renderAuthed();
    const root = view.container;

    const line = card(root).querySelector("#update-source")!;
    expect(line.textContent).toContain(HTTP);
    expect(line.querySelector(".insecure-badge")?.textContent).toBe("HTTP — not protected by TLS");
    expect(root.querySelector("#update-no-source")).toBeNull();
  });

  it("with no announced root yet there is no source line; the card says the source appears on connect", async () => {
    stubServer({ "/api/update": { ...idle } }); // the host omits source/sourceInsecure until a connect announces one
    const { view } = await renderAuthed();
    const root = view.container;

    expect(card(root).querySelector("#update-source")).toBeNull();
    expect(card(root).querySelector("#update-no-source")?.textContent).toContain("No update source yet");
  });
});
