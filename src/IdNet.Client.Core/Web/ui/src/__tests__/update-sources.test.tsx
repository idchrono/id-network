// The Updates card's source list (plan client-update-sources #38), driven through the real App against fakeServer's stateful
// /api/update + /api/update/sources[/select|/remove] mirror of UpdatesApi: the list with its selected radio, the kind label, the
// "HTTP — not protected by TLS" badge on an http entry, the no-selection message, and add / select / remove posting the right route
// with { url } and rendering the snapshot each reply carries.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const HTTPS = "https://vpn.example.com/downloads/";
const HTTP = "http://203.0.113.7:8789/downloads/";
const idle = { state: "up-to-date", currentVersion: "1.0", autoUpdate: false };

const rows = (root: HTMLElement) => [...root.querySelectorAll<HTMLTableRowElement>("#update-sources tbody tr")];
const rowFor = (root: HTMLElement, url: string) => rows(root).find((r) => r.querySelector('[data-label="source"]')?.textContent?.startsWith(url));
const posts = (fetchMock: ReturnType<typeof stubServer>, path: string) =>
  fetchMock.mock.calls.filter(([p, init]) => p === path && (init as RequestInit | undefined)?.method === "POST").map(([, init]) => JSON.parse(String((init as RequestInit).body)));

describe("updates card: update sources", () => {
  it("lists the sources with the selected one checked, its kind, and the TLS badge only on the http entry", async () => {
    stubServer({
      "/api/update": {
        ...idle,
        sources: [
          { url: HTTPS, kind: "server", insecure: false },
          { url: HTTP, kind: "manual", insecure: true },
        ],
        selectedSource: HTTPS,
      },
    });
    const { view } = await renderAuthed();
    const root = view.container;

    expect(rows(root)).toHaveLength(2);
    const secure = rowFor(root, HTTPS)!;
    const plain = rowFor(root, HTTP)!;
    expect(secure.querySelector<HTMLInputElement>('input[type="radio"]')!.checked).toBe(true);
    expect(plain.querySelector<HTMLInputElement>('input[type="radio"]')!.checked).toBe(false);
    expect(secure.querySelector('[data-label="kind"]')?.textContent).toBe("server");
    expect(plain.querySelector('[data-label="kind"]')?.textContent).toBe("manual");
    expect(secure.querySelector(".insecure-badge")).toBeNull();
    expect(plain.querySelector(".insecure-badge")?.textContent).toBe("HTTP — not protected by TLS");
    expect(root.querySelector("#update-no-source")).toBeNull(); // something is selected
  });

  it("says no update source is selected — with an empty list and with an unselected entry", async () => {
    stubServer({ "/api/update": { ...idle, sources: [] } });
    let { view } = await renderAuthed();
    expect(view.container.querySelector("#update-sources")).toBeNull();
    expect(view.container.querySelector("#update-no-source")?.textContent).toContain("No update source selected");
    cleanup();

    stubServer({ "/api/update": { ...idle, sources: [{ url: HTTPS, kind: "server", insecure: false }] } });
    ({ view } = await renderAuthed());
    expect(rows(view.container)).toHaveLength(1);
    expect(view.container.querySelector("#update-no-source")?.textContent).toContain("No update source selected");
  });

  it("add posts /api/update/sources with the typed url and renders the reply: the first source is listed and selected", async () => {
    const fetchMock = stubServer({ "/api/update": { ...idle, sources: [] } });
    const { view } = await renderAuthed();
    const root = view.container;

    fireEvent.change(root.querySelector("#update-source-url")!, { target: { value: "  HTTPS://Vpn.Example.com/downloads  " } });
    act(() => (root.querySelector("#add-update-source") as HTMLButtonElement).click());
    await settle();

    expect(posts(fetchMock, "/api/update/sources")).toEqual([{ url: "HTTPS://Vpn.Example.com/downloads" }]); // trimmed; the server normalizes
    expect(rows(root)).toHaveLength(1);
    expect(rowFor(root, HTTPS)!.querySelector<HTMLInputElement>('input[type="radio"]')!.checked).toBe(true);
    expect(root.querySelector("#update-no-source")).toBeNull();
    expect((root.querySelector("#update-source-url") as HTMLInputElement).value).toBe(""); // the draft clears after a successful add

    fireEvent.change(root.querySelector("#update-source-url")!, { target: { value: "ftp://nope.example/" } }); // the route's 400…
    act(() => (root.querySelector("#add-update-source") as HTMLButtonElement).click());
    await settle();
    expect(root.querySelector("#toasts")?.textContent).toContain("is not an absolute http(s) URL"); // …toasts verbatim
    expect(rows(root)).toHaveLength(1);
    expect((root.querySelector("#update-source-url") as HTMLInputElement).value).toBe("ftp://nope.example/"); // kept for a fix
  });

  it("picking a radio posts /api/update/sources/select; remove posts /api/update/sources/remove and the selection goes with it", async () => {
    const fetchMock = stubServer({
      "/api/update": {
        ...idle,
        sources: [
          { url: HTTPS, kind: "server", insecure: false },
          { url: HTTP, kind: "manual", insecure: true },
        ],
        selectedSource: HTTPS,
      },
    });
    const { view } = await renderAuthed();
    const root = view.container;

    act(() => rowFor(root, HTTP)!.querySelector<HTMLInputElement>('input[type="radio"]')!.click());
    await settle();
    expect(posts(fetchMock, "/api/update/sources/select")).toEqual([{ url: HTTP }]);
    expect(rowFor(root, HTTP)!.querySelector<HTMLInputElement>('input[type="radio"]')!.checked).toBe(true);
    expect(rowFor(root, HTTPS)!.querySelector<HTMLInputElement>('input[type="radio"]')!.checked).toBe(false);

    act(() => rowFor(root, HTTP)!.querySelector<HTMLButtonElement>('button[aria-label="remove"]')!.click());
    await settle();
    expect(posts(fetchMock, "/api/update/sources/remove")).toEqual([{ url: HTTP }]);
    expect(rows(root).map((r) => r.querySelector('[data-label="source"]')?.textContent?.trim())).toEqual([HTTPS]);
    expect(root.querySelector("#update-no-source")?.textContent).toContain("No update source selected"); // removing the selected one leaves none
  });
});
