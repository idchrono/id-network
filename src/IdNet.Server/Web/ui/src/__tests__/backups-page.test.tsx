// Backups tab form persistence (plan #81 item 10): a store.backupsData refresh while the tab is open — the end of
// "create now", a backup SSE frame — must not overwrite edited interval/keep/directory; a pristine form keeps
// following the server; a discard control restores the server values while dirty; "save settings" PATCHes only the
// fields that differ from the loaded snapshot (plan #84 — PATCH-partial, the diffSettings convention) and leaves
// the form pristine. Driven through the real page mounted in <AdminProvider>.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BackupsResponse } from "../types";
import { FakeEventSource, renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const FIRST = { fileName: "idnet-backup-2026-01-15.tar.gz", createdAtUtc: "2026-01-15T12:00:00.000Z", sizeBytes: 51_234, sha256: "ab".repeat(32) };
const SECOND = { fileName: "idnet-backup-2026-01-16.tar.gz", createdAtUtc: "2026-01-16T09:00:00.000Z", sizeBytes: 51_999, sha256: "cd".repeat(32) };

const PAYLOAD_1: BackupsResponse = { config: { enabled: false, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [FIRST] };

async function openTab(label: string): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label);
    if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle(); // the page's mount-time GETs land before assertions run
}

/** Field(label, Input) rows: locate the page's input by its field label, the way the operator reads the form. */
function fieldInput(label: string): HTMLInputElement {
    const field = [...document.querySelectorAll<HTMLElement>(".field")].find((el) => el.querySelector("label")?.textContent === label);
    const input = field?.querySelector("input");
    if (!input) throw new Error(`the "${label}" field or its input is missing`);
    return input;
}

const backupsCard = (): HTMLElement => {
    // Maintenance carries more than one card (spec #236, spec #461) — a document-wide .btns query can land on the wrong
    // card, so the helpers below address the backups card by its title, the way the operator reads it.
    const card = [...document.querySelectorAll<HTMLElement>(".ui-panel")].find((c) => c.querySelector("h3")?.textContent === "backups");
    if (!card) throw new Error("the backups card is not rendered");
    return card;
};

const pageButton = (text: string): HTMLButtonElement | undefined =>
    [...backupsCard().querySelectorAll<HTMLButtonElement>(".btns button")].find((b) => b.textContent?.includes(text));
const createBtn = (): HTMLButtonElement => backupsCard().querySelector<HTMLButtonElement>(".btns button.primary")!; // plan #125 C5: the footer orders primary LAST — the create-now pick is class-based, not position
const errorLine = (): string => backupsCard().querySelector(".btns .error")?.textContent ?? "";

/** Shadows GET/POST /api/backups with a live payload (POST = a snapshot landing, GET = the list after it), delegating
 *  every other route to fakeServer's fetch. Each GET answers a fresh JSON round-trip — like fetch()+JSON.parse, a new
 *  object per response, so the page sees refreshes exactly as it does against the real server. createConflict makes
 *  POST answer the endpoint's 409 {error:"a backup is already running"} — the single-flight gate an operator hits by
 *  clicking while a backup runs. `creates` records every POST /api/backups body (spec #638: the passphrase rides it). */
function armBackups(fetchMock: ReturnType<typeof vi.fn>, opts: { createConflict?: boolean } = {}): { set(payload: BackupsResponse): void; creates: (string | undefined)[] } {
    let payload = PAYLOAD_1;
    const creates: (string | undefined)[] = [];
    const ok = (obj: unknown) => ({ status: 200, ok: true, statusText: "OK", json: async () => obj });
    const wrapper = vi.fn(async (path: string | URL, init?: RequestInit): Promise<unknown> => {
        const p = String(path);
        if (p === "/api/backups" && init?.method === "POST") {
            creates.push(init.body === undefined ? undefined : String(init.body));
            return opts.createConflict
                ? { status: 409, ok: false, statusText: "Conflict", json: async () => ({ error: "a backup is already running" }) }
                : ok({ backup: SECOND }); // CreateBackupResult — what POST /api/backups answers
        }
        if (p === "/api/backups" && !init?.method) return ok(JSON.parse(JSON.stringify(payload)));
        return fetchMock(path, init);
    });
    vi.stubGlobal("fetch", wrapper);
    return { set: (p) => { payload = p; }, creates };
}

describe("backups page form", () => {
    it("keeps the edited interval across the loadBackups() refresh at the end of \"create now\" while the archives list follows the new payload", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)
        expect(fieldInput("interval (hours)").value).toBe("24"); // seeded from the first payload

        fireEvent.change(fieldInput("interval (hours)"), { target: { value: "6" } });
        srv.set({ config: PAYLOAD_1.config, running: false, backups: [SECOND, FIRST] }); // the snapshot lands server-side
        fireEvent.click(createBtn());
        await settle();

        expect(fieldInput("interval (hours)").value).toBe("6"); // the refresh must not wipe the unsaved edit
        expect(document.querySelectorAll("tbody tr")).toHaveLength(2); // …while the archives list updates from the new payload
        expect(createBtn().disabled).toBe(false); // "creating…" cleared by the payload's running:false — creating stays server-driven
    });

    it("a backup SSE refresh re-seeds a pristine form when the server config changed elsewhere", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        srv.set({ config: { enabled: true, intervalHours: 48, keep: 5, directory: "/srv/bk" }, running: false, backups: [FIRST] });
        FakeEventSource.last!.fire("backup", { status: "completed", fileName: SECOND.fileName });
        await settle();

        expect(fieldInput("interval (hours)").value).toBe("48"); // pristine → the form follows the server
        expect(fieldInput("keep (count)").value).toBe("5");
        expect(fieldInput("directory (optional)").value).toBe("/srv/bk");
        expect(pageButton("discard")).toBeUndefined(); // and the form is pristine, so no discard control
    });

    it("shows discard while an edit is unsaved; pressing it restores the server values and hides itself", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        fireEvent.change(fieldInput("keep (count)"), { target: { value: "3" } });
        const discard = pageButton("discard");
        expect(discard).toBeDefined(); // dirty → the control appears

        fireEvent.click(discard!);
        expect(fieldInput("keep (count)").value).toBe("7"); // server values restored
        expect(pageButton("discard")).toBeUndefined(); // pristine again → control gone
    });

    it("save settings PATCHes only the changed fields and returns the form to pristine", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        fireEvent.change(fieldInput("interval (hours)"), { target: { value: "6" } });
        fireEvent.change(fieldInput("directory (optional)"), { target: { value: "/mnt/bk" } });
        // A real server stores the PATCH — answer the follow-up loadBackups() with the saved config, as the next GET would show it.
        srv.set({ config: { enabled: false, intervalHours: 6, keep: 7, directory: "/mnt/bk" }, running: false, backups: [FIRST] });
        fireEvent.click(pageButton("save settings")!);
        await settle();

        const patch = fetchMock.mock.calls.find(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");
        expect(patch).toBeDefined(); // the PATCH went through the shared fake, recorded there
        // Exactly the two edited fields: enabled and keep match the loaded snapshot, so they are omitted — the
        // PATCH-partial endpoint reads missing fields as null and keeps their current server values.
        expect(JSON.parse(String((patch![1] as RequestInit).body))).toEqual({ intervalHours: 6, directory: "/mnt/bk" });
        expect(pageButton("discard")).toBeUndefined(); // snapshot advanced — the form is pristine again
        expect(fieldInput("interval (hours)").value).toBe("6"); // and the refresh that followed the save kept the saved values
        expect(fieldInput("directory (optional)").value).toBe("/mnt/bk");
    });

    it("the schedule-enable line is a ui/Switch and flipping it puts enabled into the PATCH (plan #156)", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        const sw = document.querySelector<HTMLElement>("#backups-enabled")!;
        expect(sw.tagName).toBe("BUTTON");
        expect(sw.getAttribute("role")).toBe("switch");
        expect(sw.getAttribute("aria-checked")).toBe("false"); // PAYLOAD_1.config.enabled === false
        fireEvent.click(sw);
        expect(sw.getAttribute("aria-checked")).toBe("true");
        srv.set({ config: { enabled: true, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [FIRST] }); // a real server stores the PATCH
        fireEvent.click(pageButton("save settings")!);
        await settle();

        const patch = fetchMock.mock.calls.find(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");
        expect(JSON.parse(String((patch![1] as RequestInit).body))).toEqual({ enabled: true }); // only the flipped field rides
    });

    it("save settings on a pristine form toasts \"nothing to save\" and sends no PATCH", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)
        const patchCalls = () =>
            fetchMock.mock.calls.filter(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");

        fireEvent.click(pageButton("save settings")!); // nothing differs from the loaded snapshot
        await settle();

        expect(patchCalls()).toHaveLength(0); // the partial-patch path — no round trip, the server config is left untouched
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("nothing to save"));
    });

    it("flags out-of-range or relative settings in plain words on the error line and sends no PATCH", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)
        const patchCalls = () =>
            fetchMock.mock.calls.filter(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");

        fireEvent.change(fieldInput("interval (hours)"), { target: { value: "0" } }); // min=1 never fires — the input is outside a <form>
        fireEvent.click(pageButton("save settings")!);
        expect(errorLine()).toContain("interval must be a whole number of hours, 1 to 8760");

        fireEvent.change(fieldInput("interval (hours)"), { target: { value: "24" } });
        fireEvent.change(fieldInput("keep (count)"), { target: { value: "0" } });
        fireEvent.click(pageButton("save settings")!);
        expect(errorLine()).toContain("keep must be a whole number of archives to keep, 1 to 100");

        fireEvent.change(fieldInput("keep (count)"), { target: { value: "7" } });
        fireEvent.change(fieldInput("directory (optional)"), { target: { value: "backups/rel" } });
        fireEvent.click(pageButton("save settings")!);
        expect(errorLine()).toContain("directory must be empty or an absolute path");

        expect(patchCalls()).toHaveLength(0); // every attempt was stopped client-side — the server's developer-toned 400 never happens
    });

    it("keeps the button at \"creating…\" when the server answers 409 \"already running\" — a backup IS running", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock, { createConflict: true }); // someone else started a backup; this POST hits the single-flight gate
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)
        expect(createBtn().disabled).toBe(false); // idle payload → the button is live

        fireEvent.click(createBtn());
        await settle();

        expect(errorLine()).toContain("a backup is already running"); // the server's text still surfaces
        expect(createBtn().disabled).toBe(true); // but the running flag survives the failed POST
        expect(createBtn().textContent).toBe("creating…");
    });

    it("the restore paragraph names the concrete host command and the sealed-archive decrypt step", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        const intro = [...document.querySelectorAll("p")].find((p) => p.textContent?.includes("Restoring"));
        expect(intro).toBeDefined();
        expect(intro!.textContent).toContain("sudo idnet-server restore <archive>.tar.gz");
        expect(intro!.textContent).toContain(".idnetenc"); // spec #656: the sealed archive needs the passphrase decrypt step before restore
        expect(intro!.textContent).toContain("passphrase");
        expect(intro!.textContent).toContain("decrypted");
    });

    // Spec #412 — the backup dir unavailable state: GET /api/backups carries directoryProblem (the operator text of a
    // configured dir that is missing or unmarked — an unmounted disk), and the card shows it as a warn notice above the
    // form. The healthy payload omits the field entirely (the server's serializer ignores nulls) — no notice then.
    it("a directoryProblem payload shows the \"backup directory unavailable\" warn notice; the healthy payload shows none", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed
        expect(document.querySelector("#backups-dir-problem")).toBeNull(); // healthy payload — no notice

        const problem = "D:\\bk\\production does not exist — mount the disk, or save the directory again to create it";
        srv.set({ config: PAYLOAD_1.config, running: false, backups: [], directoryProblem: problem });
        FakeEventSource.last!.fire("backup", { status: "completed", fileName: SECOND.fileName }); // the refresh re-reads the payload
        await settle();

        const notice = document.querySelector("#backups-dir-problem");
        expect(notice).toBeDefined();
        expect(notice!.className).toContain("warn");
        expect(notice!.textContent).toContain("backup directory unavailable");
        expect(notice!.textContent).toContain(problem); // the server's text rides verbatim into the notice
        expect(backupsCard().querySelector("#backups-enabled")).not.toBeNull(); // the form still renders above which the notice sits
    });

    // plan #92 — the archives table's sha-256 cell is the kit ShaCell: 16-char prefix shown, one click copies
    // the FULL hash, and the page's toast fires through ShaCell's onCopied hook (the admin reporting idiom —
    // this is the wiring the three duplicated inline cells used to leave untested).
    it("the sha-256 cell shows the 16-char prefix, copies the full hash on click and toasts \"sha-256 copied\"", async () => {
        const { fetchMock } = await renderAuthed();
        armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "jsdom", platform: "", clipboard: { writeText } });

        const cell = document.querySelector('[data-label="sha-256"]') as HTMLTableCellElement;
        expect(cell.textContent).toContain("abababababababab…"); // FIRST.sha256's 16-char prefix, not the 64-char hash
        expect(cell.textContent).not.toContain("ab".repeat(32));
        fireEvent.click(cell.querySelector("button") as HTMLButtonElement);

        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("sha-256 copied"));
        expect(writeText).toHaveBeenCalledWith("ab".repeat(32));
    });
});

// Plan #103 (issue #103): the full credential-dump warning has exactly one owner — the intro paragraph. The two
// archive actions say only what they do in their tooltips, so the warning words appear once on the rendered page.
describe("the credential-dump warning is said once (plan #103)", () => {
    it("the intro holds the full warning while create-now and download tooltips say only the action", async () => {
        await renderAuthed({ "/api/backups": { config: { enabled: false, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [FIRST] } });
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed — the form is seeded, not still "loading…" (a fixed settle() raced the shared worker pool under load)

        expect(createBtn().getAttribute("title")).toBe("snapshot the data dir now");
        const link = [...document.querySelectorAll<HTMLAnchorElement>(".row-actions a")].find((a) => a.textContent === "download")!;
        if (!link) throw new Error("the archive row renders no download link");
        expect(link.getAttribute("title")).toBe("download the archive");

        const body = document.body.textContent!;
        expect(body.match(/credential dump/g)!.length).toBe(1); // the intro's sentence — the tooltips no longer echo it
        expect(body.match(/as a secret/g)!.length).toBe(1);
    });
});

// Spec #638 — the opt-in passphrase encryption on the Backups card: the settings form's toggle (saved via the
// PATCH diff) + the create-only passphrase field (rides the POST body, never saved, never seeded, cleared on use).
describe("backups encryption (spec #638)", () => {
    const ENCRYPTED_PAYLOAD = (enabled: boolean): BackupsResponse => ({
        config: { enabled: false, intervalHours: 24, keep: 7, directory: "", encryption: { enabled, iterations: 600000 } },
        running: false,
        backups: [FIRST],
    });

    it("the encryption toggle is a ui/Switch and flipping it puts encryption.enabled into the PATCH", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24")); // the mount GET landed

        const sw = document.querySelector<HTMLElement>("#backups-encryption")!;
        expect(sw.tagName).toBe("BUTTON");
        expect(sw.getAttribute("role")).toBe("switch");
        expect(sw.getAttribute("aria-checked")).toBe("false"); // PAYLOAD_1.config carries no encryption block — reads off
        fireEvent.click(sw);
        expect(sw.getAttribute("aria-checked")).toBe("true");

        srv.set(ENCRYPTED_PAYLOAD(true)); // a real server stores the PATCH
        fireEvent.click(pageButton("save settings")!);
        await settle();

        const patch = fetchMock.mock.calls.find(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");
        expect(JSON.parse(String((patch![1] as RequestInit).body))).toEqual({ encryption: { enabled: true } }); // only the flipped field rides
    });

    it("the passphrase field shows while encryption is on, rides the create request only and is never saved", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24"));

        expect(document.querySelector("#backups-passphrase")).toBeNull(); // encryption off (the default payload) — no field
        fireEvent.click(document.querySelector("#backups-encryption")!); // the toggle on → the field appears
        const field = document.querySelector<HTMLInputElement>("#backups-passphrase");
        if (!field) throw new Error("the passphrase field did not appear with the toggle");
        expect(field.type).toBe("password");
        fireEvent.change(field, { target: { value: "s3cret-passphrase" } });

        // "save settings" never carries the passphrase — the settings PATCH has no such field at all
        srv.set(ENCRYPTED_PAYLOAD(true));
        fireEvent.click(pageButton("save settings")!);
        await settle();
        const patch = fetchMock.mock.calls.find(([p, init]) => String(p) === "/api/backups/config" && (init as RequestInit | undefined)?.method === "PATCH");
        expect(String((patch![1] as RequestInit).body)).not.toContain("s3cret-passphrase");
        expect(JSON.parse(String((patch![1] as RequestInit).body))).toEqual({ encryption: { enabled: true } });

        // "create now" rides it in the POST body — and the field is single use: cleared once the archive lands
        fireEvent.click(createBtn());
        await settle();
        expect(srv.creates).toHaveLength(1);
        expect(JSON.parse(String(srv.creates[0]))).toEqual({ passphrase: "s3cret-passphrase" });
        expect(field.value).toBe("");
    });

    it("create now with the toggle on but an empty passphrase sends no body — the server's env seam or its 400 decides", async () => {
        const { fetchMock } = await renderAuthed();
        const srv = armBackups(fetchMock);
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24"));

        fireEvent.click(document.querySelector("#backups-encryption")!);
        fireEvent.click(createBtn());
        await settle();

        expect(srv.creates).toHaveLength(1);
        expect(srv.creates[0]).toBeUndefined(); // no body — the IDNET_BACKUP_PASSPHRASE seam (or the 400) answers server-side
    });

    it("a payload with the encryption block on seeds the toggle on and the field visible", async () => {
        await renderAuthed({ "/api/backups": ENCRYPTED_PAYLOAD(true) });
        await openTab("Maintenance");
        await waitFor(() => expect(fieldInput("interval (hours)").value).toBe("24"));

        expect(document.querySelector("#backups-encryption")!.getAttribute("aria-checked")).toBe("true");
        expect(document.querySelector<HTMLInputElement>("#backups-passphrase")).not.toBeNull();
    });
});
