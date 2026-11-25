// Plan #171: the "download report (.md)" action on the Diagnostics page — one GET /api/diag/report with the Bearer
// header, saved under the name the server's content-disposition carries. jsdom is a browser here (no native bridge), so
// the anchor path must fire; captured exactly like spec #99's JSON-download tests (anchor-click spy + object-URL stub).
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const MD = "# idnet diagnostic report\n\n## dns\n\nreceiveErrors: 0\n";
const DISPOSITION = 'attachment; filename="idnet-diag-20261113T101010Z.md"';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  delete (URL as unknown as Record<string, unknown>).createObjectURL;
  delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  history.replaceState(null, "", "/");
});

async function openDiagnostics(view: Awaited<ReturnType<typeof renderAuthed>>["view"]) {
  act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  await settle();
}

/** The page's JSON bootstrap (diag/last = never) plus the raw attachment answer on GET /api/diag/report; every other
 *  call falls through to the canned stubServer bootstrap. */
function stubReport(state: { status?: number; disposition?: string | null; body?: string }) {
  const base = stubServer({ "/api/diag/last": { never: true } });
  const calls: { path: string; init?: RequestInit }[] = [];
  vi.stubGlobal("fetch", vi.fn(async (path: string, init?: RequestInit) => {
    calls.push({ path, init });
    if (path === "/api/diag/report") {
      const status = state.status ?? 200;
      return {
        status,
        ok: status < 400,
        statusText: "OK",
        headers: { get: (name: string) => (name.toLowerCase() === "content-disposition" ? ("disposition" in state ? state.disposition : DISPOSITION) : null) },
        json: async () => ({}),
        blob: async () => new Blob([state.body ?? MD], { type: "text/markdown" }),
      };
    }

    return base(path, init);
  }) as never);
  return { calls };
}

function stubDownload() {
  let downloadName = "";
  let saved: Blob | null = null;
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
    downloadName = this.download;
  });
  (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn((b: Blob) => {
    saved = b;
    return "blob:captured";
  });
  (URL as unknown as Record<string, unknown>).revokeObjectURL = vi.fn();
  return {
    name: () => downloadName,
    text: () =>
      new Promise<string>((resolve, reject) => {
        const fr = new FileReader();
        fr.onload = () => resolve(String(fr.result));
        fr.onerror = () => reject(fr.error);
        fr.readAsText(saved!);
      }),
  };
}

describe("diagnostics file-report download (plan #171)", () => {
  it("button is armed before any doctor run — the file report needs none", async () => {
    stubReport({});
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;

    const btn = root.querySelector("#diag-download-file") as HTMLButtonElement;
    expect(btn).not.toBeNull();
    expect(btn.disabled).toBe(false);
    expect(btn.textContent).toContain("download report (.md)");
    expect(root.querySelector("#diag-empty")).not.toBeNull(); // the checklist is still empty — deliberately independent
  });

  it("click GETs /api/diag/report with the Bearer header and saves the file named by content-disposition", async () => {
    const srv = stubReport({});
    const dl = stubDownload();
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;

    fireEvent.click(root.querySelector("#diag-download-file")!);
    await settle(); // bridge resolves false, then the anchor path runs

    const call = srv.calls.find((c) => c.path === "/api/diag/report");
    expect(call).toBeDefined();
    const auth = (call!.init?.headers as Record<string, string>)?.Authorization ?? "";
    expect(auth.startsWith("Bearer ")).toBe(true);
    expect(auth.length).toBeGreaterThan("Bearer ".length);
    expect(dl.name()).toBe("idnet-diag-20261113T101010Z.md"); // the server's stamp is the identity — no client-side rename
    expect(await dl.text()).toContain("# idnet diagnostic report");
    expect((URL as unknown as { createObjectURL: ReturnType<typeof vi.fn> }).createObjectURL).toHaveBeenCalled();
    expect((URL as unknown as { revokeObjectURL: ReturnType<typeof vi.fn> }).revokeObjectURL).toHaveBeenCalledWith("blob:captured");
  });

  it("missing content-disposition falls back to a client-stamped name — the download never silently dies", async () => {
    stubReport({ disposition: null });
    const dl = stubDownload();
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;

    fireEvent.click(root.querySelector("#diag-download-file")!);
    await settle();
    expect(dl.name()).toMatch(/^idnet-diag-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.md$/);
  });

  it("401 goes to the gate, not to a bogus file", async () => {
    stubReport({ status: 401 });
    const dl = stubDownload();
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;

    fireEvent.click(root.querySelector("#diag-download-file")!);
    await settle();
    expect(dl.name()).toBe(""); // nothing was downloaded
    expect(view.container.querySelector("#gate")).not.toBeNull(); // back at the token gate
  });
});
