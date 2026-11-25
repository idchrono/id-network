// Spec #301: a check that finds nothing must say why. The panel renders the retired card's dim "source latest vX" line plus
// ONE #update-last-check line whose tone follows lastCheck.outcome: warn tone when the source could not be read, dim for
// "not newer" / "no artifact", and NOTHING when another line already names the reason (no-source → #update-no-source,
// rejected / state:error → the error line, ok → the offer + Download). Android's host omits lastCheck entirely (optional on
// the wire) and its snapshot must render exactly as before. The relative-time helper is exported for its boundaries.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";
import { fmtCheckAge } from "../pages/updates/UpdatePanel";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const RUNNING = "2026.10.26-9f8e7d";
const NEWEST = "2026.11.23.191455";
const MIN = 60_000;
const HOUR = 60 * MIN;
const ago = (ms: number) => new Date(Date.now() - ms).toISOString();

/** The quiet snapshot the panel shows after a check that found no offer — the state #301 exists to explain. */
const QUIET = {
  state: "up-to-date",
  currentVersion: RUNNING,
  latestVersion: NEWEST,
  source: "https://updates.example",
  autoUpdate: false,
};
const withCheck = (outcome: string, detail?: string, atUtc = ago(5 * MIN)) => ({
  ...QUIET,
  lastCheck: { atUtc, outcome, ...(detail ? { detail } : {}) },
});

const cardOf = (container: HTMLElement): HTMLElement => {
  const card = container.querySelector("#updates-card");
  expect(card).not.toBeNull();
  return card as HTMLElement;
};

describe("Updates panel: the last check's outcome (spec #301)", () => {
  it("not-newer: the dim reason line plus 'source latest vX', no Download", async () => {
    stubServer({ "/api/update": withCheck("not-newer", NEWEST) });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.textContent).toContain(`source latest v${NEWEST}`); // the retired card's wording (plan #102 dedupe)
    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.className).toContain("dim");
    expect(line!.className).toContain("small");
    expect(line!.className).not.toContain("warn-text");
    expect(line!.textContent).toContain("the source publishes nothing newer for this machine");
    expect(line!.textContent).not.toContain(`v${RUNNING}`); // plan #102/#113: the panel never re-prints the running build (the header does)
    expect(line!.textContent).not.toContain(`(${NEWEST})`); // detail === latestVersion → "source latest" already names it
    expect(line!.textContent).toContain("last check"); // a fresh stamp reads as a relative age
    expect(card.querySelector("#download-update")).toBeNull(); // no invented offer
    expect(card.querySelector("#run-update")).toBeNull();
  });

  it("not-newer: the parenthetical names the newest applicable stamp only when it differs from 'source latest'", async () => {
    const newestHere = "2026.11.20.101010";
    stubServer({ "/api/update": withCheck("not-newer", newestHere) }); // QUIET.latestVersion is NEWEST, a newer release for another platform
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.textContent).toContain(`source latest v${NEWEST}`);
    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.textContent).toContain(`nothing newer for this machine (v${newestHere})`);
  });

  it("unreachable: the warn-tone line names the detail, and the error state line stays away", async () => {
    const detail = "TLS handshake failed: the remote certificate has expired";
    stubServer({ "/api/update": withCheck("unreachable", detail) });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.className).toContain("warn-text");
    expect(line!.textContent).toContain("could not read the update source");
    expect(line!.textContent).toContain(detail); // the root cause, not a bare "failed"
    expect(card.textContent).toContain("Up to date"); // a failed check never turns the panel red
    expect(card.querySelector(".update-copy .warn-text:not(#update-last-check)")).toBeNull(); // no duplicate reason
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("unreachable after a successful check: 'source latest vX' and the warn line render together", async () => {
    // A later check failed, but the last successful read's stamp is still in the snapshot — both lines describe it, no duplicate.
    stubServer({ "/api/update": withCheck("unreachable", "connection reset by peer") });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.textContent).toContain(`source latest v${NEWEST}`);
    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.className).toContain("warn-text");
    expect(line!.textContent).toContain("could not read the update source");
    expect(line!.textContent).toContain("connection reset by peer");
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("no-artifact: a dim line naming the platform limit", async () => {
    const detail = "the selected source publishes no client artifact for osx-arm64";
    stubServer({ "/api/update": withCheck("no-artifact", detail) });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.className).toContain("dim");
    expect(line!.className).toContain("small");
    expect(line!.textContent).toContain(detail);
    expect(card.textContent).toContain(`source latest v${NEWEST}`);
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("no-source: no outcome line — the existing #update-no-source warning is the single reason", async () => {
    stubServer({ "/api/update": { state: "up-to-date", currentVersion: RUNNING, autoUpdate: false, lastCheck: { atUtc: ago(5 * MIN), outcome: "no-source" } } });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.querySelector("#update-last-check")).toBeNull();
    expect(card.querySelector("#update-no-source")).not.toBeNull();
    expect(card.textContent).not.toContain("source latest"); // nothing was read, so no stamp is invented
  });

  it("rejected: no outcome line — the error wording stays the single reason", async () => {
    const error = "the manifest is not signed by the pinned key";
    stubServer({ "/api/update": { ...QUIET, state: "error", error, lastCheck: { atUtc: ago(5 * MIN), outcome: "rejected" } } });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.querySelector("#update-last-check")).toBeNull();
    expect(card.textContent).toContain(error);
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("state:error suppresses even an explaining outcome — the error line is the one reason", async () => {
    const error = "an update was rejected: sha256 mismatch";
    stubServer({ "/api/update": { ...QUIET, state: "error", error, lastCheck: { atUtc: ago(5 * MIN), outcome: "unreachable", detail: "connection refused" } } });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.querySelector("#update-last-check")).toBeNull();
    expect(card.textContent).not.toContain("connection refused");
    expect(card.textContent).toContain(error);
  });

  it("ok: no outcome line — the offer line plus Download is the feedback (and it dedupes 'source latest')", async () => {
    stubServer({ "/api/update": { state: "update-available", currentVersion: RUNNING, version: NEWEST, latestVersion: NEWEST, source: "https://updates.example", autoUpdate: false, lastCheck: { atUtc: ago(MIN), outcome: "ok", detail: NEWEST } } });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.querySelector("#update-last-check")).toBeNull();
    expect(card.textContent).toContain("Update available");
    expect(card.querySelector("#download-update")).not.toBeNull(); // the offer/Download path is untouched
    expect(card.textContent).not.toContain("source latest"); // the offer line already prints that stamp
  });

  it("Android's shape (no lastCheck) renders exactly as before", async () => {
    stubServer({ "/api/update": QUIET });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    expect(card.textContent).toContain("Up to date");
    expect(card.textContent).toContain(`source latest v${NEWEST}`);
    expect(card.querySelector("#update-last-check")).toBeNull();
    expect(card.querySelector("#download-update")).toBeNull();
    expect(card.querySelector("#run-update")).toBeNull();
  });

  it("an unparseable stamp drops the 'last check' lead instead of printing Invalid Date", async () => {
    stubServer({ "/api/update": withCheck("unreachable", "connection refused", "not a timestamp") });
    const { view } = await renderAuthed();
    const card = cardOf(view.container);

    const line = card.querySelector("#update-last-check");
    expect(line).not.toBeNull();
    expect(line!.textContent).toContain("could not read the update source: connection refused");
    expect(line!.textContent).not.toContain("last check");
    expect(line!.textContent).not.toContain("Invalid Date");
  });
});

describe("fmtCheckAge (spec #301)", () => {
  const NOW = Date.parse("2026-11-23T12:00:00Z");
  const at = (msAgo: number) => new Date(NOW - msAgo).toISOString();

  it("reads just now under a minute", () => {
    expect(fmtCheckAge(at(0), NOW)).toBe("just now");
    expect(fmtCheckAge(at(59_000), NOW)).toBe("just now");
    expect(fmtCheckAge(at(59_999), NOW)).toBe("just now"); // floor, not round: a sub-minute age never reads "1 min ago"
  });

  it("reads N min ago under an hour", () => {
    expect(fmtCheckAge(at(60_000), NOW)).toBe("1 min ago"); // the first full minute
    expect(fmtCheckAge(at(MIN), NOW)).toBe("1 min ago");
    expect(fmtCheckAge(at(59 * MIN), NOW)).toBe("59 min ago");
  });

  it("reads N h ago under 48 hours", () => {
    expect(fmtCheckAge(at(HOUR), NOW)).toBe("1 h ago");
    expect(fmtCheckAge(at(47 * HOUR), NOW)).toBe("47 h ago");
  });

  it("falls back to the local date-time at 48 hours and beyond", () => {
    expect(fmtCheckAge(at(48 * HOUR), NOW)).toBe(new Date(NOW - 48 * HOUR).toLocaleString());
  });

  it("answers '' for an unparseable stamp and 'just now' for a future one", () => {
    expect(fmtCheckAge("not a timestamp", NOW)).toBe("");
    expect(fmtCheckAge(at(-5 * MIN), NOW)).toBe("just now"); // a host clock behind the server's stamp never shows a negative age
  });
});
