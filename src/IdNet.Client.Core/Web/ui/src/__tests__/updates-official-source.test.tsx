// Spec #461: every client checks the official feed (GitHub Releases) and nothing else. The updates card names that ONE source
// read-only — no source to edit, no plain-http badge, and none of issue #271's retired "No update source yet" warning, which a
// client can no longer be in (GET /api/update always answers the official root as `source`).
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const OFFICIAL = "https://github.com/idchrono/id-network/releases/latest/download/";

afterEach(() => {
  cleanup();
  history.replaceState(null, "", "/");
});

async function bootWithUpdate(update: Record<string, unknown>) {
  stubServer({ "/api/update": update });
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

describe("the updates card names the official feed read-only (spec #461)", () => {
  it("names GitHub Releases (official) in a dim line, with no input, badge or no-source warning", async () => {
    const c = await bootWithUpdate({ state: "up-to-date", autoUpdate: false, source: OFFICIAL });
    const card = c.querySelector("#updates-card")!;
    const line = card.querySelector("#update-source");
    expect(line).not.toBeNull();
    expect(line!.textContent).toBe("source: GitHub Releases (official)");
    expect(line!.className).toContain("dim");
    expect(card.querySelector("#update-no-source")).toBeNull();
    expect(card.querySelector("input[type=text], input[type=url]")).toBeNull(); // nothing to configure
    expect(card.textContent).not.toMatch(/not protected by TLS|insecure/i);
  });

  it("an offer names the feed it came from, not a server announcement", async () => {
    const c = await bootWithUpdate({ state: "update-available", version: "2026.12.01.0000", latestVersion: "2026.12.01.0000", autoUpdate: false, source: OFFICIAL, staged: false, downloading: false });
    const card = c.querySelector("#updates-card")!;
    expect(card.textContent).toContain("Published on GitHub Releases; verified before restarting.");
    expect(card.textContent).not.toContain("Announced by the server");
    expect(card.querySelector("#update-source")).not.toBeNull();
  });

  it("the line never waits for a snapshot — the silent GET keeps its quiet checking row", async () => {
    stubServer({ "/api/update": new Promise(() => {}) }); // the GET never answers: u stays null
    const { view } = await renderAuthed();
    await settle();
    expect(view.container.querySelector("#update-source")).toBeNull();
  });
});
