// issue #271 AC 4: a connected client whose server publishes no update manifest — the updates card must SAY so in the
// warning tone, not sit quietly on "Up to date". The line keys on the snapshot's ONE source field (plan #53: the source is
// what a check reads), and rides every state — it disappears the moment an announcement arrives with a fresh snapshot.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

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

describe("the updates card names a missing update source in the warn tone (issue #271)", () => {
  it("a snapshot with no announced source renders the line in the warning tone", async () => {
    const c = await bootWithUpdate({ state: "up-to-date", autoUpdate: false });
    const line = c.querySelector("#update-no-source");
    expect(line).not.toBeNull();
    expect(line!.classList.contains("warn-text")).toBe(true);
    expect(line!.textContent).toContain("No update source yet");
  });

  it("a snapshot WITH the announced source keeps the line away", async () => {
    const c = await bootWithUpdate({ state: "up-to-date", autoUpdate: false, source: "https://mesh.example/downloads/" });
    expect(c.querySelector("#update-no-source")).toBeNull();
  });

  it("the line never waits for a snapshot — the silent GET keeps its quiet checking row", async () => {
    stubServer({ "/api/update": new Promise(() => {}) }); // the GET never answers: u stays null
    const { view } = await renderAuthed();
    await settle();
    expect(view.container.querySelector("#update-no-source")).toBeNull();
  });
});
