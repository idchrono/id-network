// The public downloads index (plan #81 item 13): a failed fetch renders a stated "server unreachable" with a
// retry that can succeed, while "no manifest yet" — a 404 on manifest.json or an unreadable document — keeps
// saying "nothing published yet", and a good manifest leads with the latest release (plan #84 AC4), older ones
// behind a closed-by-default toggle, sha cells quiet at a 16-char prefix with the full hash one gesture away.
// Self-contained: fetch is stubbed here, no shared fake server — this page has no store and speaks one absolute GET.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { render } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { Downloads } from "../downloads";

const MANIFEST_PATH = "/downloads/manifest.json"; // the one absolute-path GET this page makes

// Real DownloadsManifest.cs wire shape (camelCase), versions deliberately oldest-first — the page must sort them.
const MANIFEST = {
    latest: "2026.11.05-1812",
    versions: [
        {
            version: "2026.11.03-0901",
            artifacts: [
                { platform: "linux-x64", file: "idnet-2026.11.03-0901-linux-x64.tar.gz", sha256: "a".repeat(64), size: 12345678 },
            ],
        },
        {
            version: "2026.11.05-1812",
            artifacts: [
                { platform: "linux-x64", file: "idnet-2026.11.05-1812-linux-x64.tar.gz", sha256: "b".repeat(64), size: 9876543 },
                { platform: "windows-x64", file: "idnet-2026.11.05-1812-windows-x64.zip", sha256: "c".repeat(64), size: 54321 },
            ],
        },
    ],
};

/** fetch stub for the single manifest GET, initially failing like a network blip; succeedWith() brings the server back. */
function stubFetch() {
    let respond: () => Promise<unknown> = () => Promise.reject(new TypeError("Failed to fetch"));
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL) => {
        if (new URL(String(input), window.location.origin).pathname !== MANIFEST_PATH)
            return Promise.reject(new Error("unexpected fetch to " + String(input)));
        return respond();
    }));
    return {
        failWith: (status: number, json?: () => Promise<unknown>) => {
            respond = () => Promise.resolve({ ok: false, status, json: json ?? (async () => undefined) });
        },
        succeedWith: (doc: unknown) => {
            respond = () => Promise.resolve({ ok: true, status: 200, json: async () => doc });
        },
        succeedWithUnreadableBody: () => {
            respond = () => Promise.resolve({ ok: true, status: 200, json: async () => { throw new SyntaxError("Unexpected token '<', \"<!doctype\" is not valid JSON"); } });
        },
    };
}

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

describe("public downloads page", () => {
    it("a failed fetch says the server is unreachable, not that nothing is published", async () => {
        stubFetch(); // stays failing
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.querySelector("#downloads-error")).not.toBeNull());

        expect(view.container.textContent).toContain("unreachable");
        expect(view.container.textContent).not.toContain("nothing published yet"); // the old collapse lied to the visitor
        expect(view.container.querySelector("#downloads-retry")).not.toBeNull();
    });

    it("retry after the server comes back renders the catalog — newest first, latest badge, artifact links", async () => {
        const stub = stubFetch();
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.querySelector("#downloads-error")).not.toBeNull());

        stub.succeedWith(MANIFEST);
        fireEvent.click(view.container.querySelector("#downloads-retry") as HTMLButtonElement);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(2));

        const headings = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) .ui-panel-title h3")].map((h) => h.textContent);
        expect(headings[0]).toContain("2026.11.05-1812"); // sorted newest-first despite the manifest order
        expect(headings[1]).toContain("2026.11.03-0901");
        const badges = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) .badge")]; // the latest stamp carries the badge
        expect(badges).toHaveLength(1);
        expect(badges[0].textContent).toBe("latest");
        expect(badges[0].closest(".ui-panel-head")?.textContent).toContain("2026.11.05-1812");
        const hrefs = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) a")].map((a) => a.getAttribute("href"));
        expect(hrefs).toContain("/downloads/2026.11.05-1812/idnet-2026.11.05-1812-windows-x64.zip");
        expect(view.container.querySelector("#downloads-error")).toBeNull(); // the error is replaced by the catalog
        // regression guard: a // comment inside the row JSX once shipped as visible text — a row holds elements, never bare text
        const strays = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) tr")].flatMap((tr) => [...tr.childNodes].filter((n) => n.nodeType === Node.TEXT_NODE && n.textContent?.trim()));
        expect(strays).toHaveLength(0);
    });

    it("the latest release leads the first screen and every older one sits closed inside the toggle until a click opens it", async () => {
        const stub = stubFetch();
        stub.succeedWith(MANIFEST);
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(2));

        const sections = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")];
        expect(sections[0].querySelector(".ui-panel-title h3")?.textContent).toContain("2026.11.05-1812"); // the lead is the release resolveLatest marked…
        expect(sections[0].querySelector(".badge")?.textContent).toBe("latest"); // …with its badge, above the fold
        expect(sections[0].closest("details")).toBeNull(); // the latest is never collapsed

        const toggle = view.container.querySelector("details#downloads-older") as HTMLDetailsElement;
        expect(toggle.open).toBe(false); // closed by default: three published versions still read as one release on the first screen
        expect(toggle.querySelector("summary")?.textContent).toContain("older versions");
        expect(toggle.contains(sections[1])).toBe(true); // the older section lives under the toggle…
        expect(sections[1].querySelector(".ui-panel-title h3")?.textContent).toContain("2026.11.03-0901"); // …and it is the older stamp

        fireEvent.click(toggle.querySelector("summary") as HTMLElement); // the visitor's expand gesture, through the real summary
        expect(toggle.open).toBe(true);
        expect(toggle.querySelector("section.ui-panel a")?.getAttribute("href")).toBe("/downloads/2026.11.03-0901/idnet-2026.11.03-0901-linux-x64.tar.gz"); // the opened area downloads the old build like any other section
    });

    it("a sha cell reads as the 16-char prefix, keeps the full hash in its title, and copies it on click", async () => {
        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (SymbianOS/9.4; U; Series60/5.0) AppleWebKit/525.13", platform: "", clipboard: { writeText } }); // clipboard is what the copy button calls; the UA marks nothing here
        const stub = stubFetch();
        stub.succeedWith(MANIFEST);
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(2));

        const full = "b".repeat(64); // the lead release's linux-x64 artifact from MANIFEST
        const cell = [...view.container.querySelectorAll("td.sha")].find((td) => td.getAttribute("title") === full) as HTMLTableCellElement;
        expect(cell.textContent).toContain("bbbbbbbbbbbbbbbb…"); // 16 chars + ellipsis — the admin versions-table convention, no 64-char wall on the first screen
        expect(cell.textContent).not.toContain(full); // the full hash is never rendered as text — the page stays quiet
        fireEvent.click(cell.querySelector("button") as HTMLButtonElement); // the one gesture to the full hash
        expect(writeText).toHaveBeenCalledWith(full); // …lands the complete 64-char hash on the clipboard
        await waitFor(() => expect(cell.querySelector("button")?.textContent).toBe("copied")); // and the button says so, this page having no toast kit
    });

    it("a 404 manifest is no manifest yet — the unchanged empty message, not an error", async () => {
        const stub = stubFetch();
        stub.failWith(404);
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.textContent).toContain("nothing published yet"));

        expect(view.container.querySelector("#downloads-error")).toBeNull();
    });

    it("a 200 with an unreadable document is no manifest too — corrupt JSON never reads as unreachable", async () => {
        const stub = stubFetch();
        stub.succeedWithUnreadableBody();
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.textContent).toContain("nothing published yet"));

        expect(view.container.querySelector("#downloads-error")).toBeNull();
    });
});

// Spec #215: the one-command install block. Over https the page offers a copyable command per OS built from its own
// origin; over http it must offer none (a piped script over cleartext is unverifiable code execution).
describe("public downloads — install block", () => {
    async function mount(secure: boolean) {
        const stub = stubFetch();
        stub.succeedWith(MANIFEST);
        const view = render(<Downloads secureOverride={secure} />);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(2));
        return view;
    }

    it("over https renders three OS rows whose commands carry this page's origin", async () => {
        const view = await mount(true);
        const panel = view.container.querySelector("#downloads-install-panel") as HTMLElement;
        expect(panel).not.toBeNull();
        expect(view.container.querySelector("#downloads-install-insecure")).toBeNull();

        const labels = [...panel.querySelectorAll(".row-label")].map((l) => l.textContent);
        expect(labels[0]).toContain("Linux");
        expect(labels[1]).toContain("macOS");
        expect(labels[2]).toContain("Windows");

        const base = encodeURIComponent(`${window.location.origin}/downloads/`);
        const unix = `curl -fsSL '${window.location.origin}/downloads/install.sh?base=${base}' | sudo sh`;
        const commands = [...panel.querySelectorAll("pre.cfg")].map((p) => p.textContent);
        expect(commands).toEqual([unix, unix, `irm '${window.location.origin}/downloads/install.ps1?base=${base}' | iex`]);
    });

    it("over http offers no command, only the https hint", async () => {
        const view = await mount(false);
        expect(view.container.querySelector("#downloads-install")).toBeNull();
        expect(view.container.querySelector("#downloads-install-insecure")?.textContent).toContain("only over https");
        expect(view.container.textContent).not.toContain("install.sh?base=");
    });

    it("the copy button puts the whole command on the clipboard", async () => {
        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (X11; Linux x86_64)", platform: "Linux x86_64", clipboard: { writeText } });
        const view = await mount(true);

        fireEvent.click(view.container.querySelector("#downloads-install button") as HTMLButtonElement);

        const base = encodeURIComponent(`${window.location.origin}/downloads/`);
        expect(writeText).toHaveBeenCalledWith(`curl -fsSL '${window.location.origin}/downloads/install.sh?base=${base}' | sudo sh`);
    });
});

// Visitor platform detection + install note (plan #83 item 6): the page must mark exactly the artifact row that
// matches the browser it runs in, and never mark when it is not sure. Tests drive the real Downloads mount with a
// stubbed navigator + fetch — the same entry point the served downloads.html uses.
describe("public downloads — visitor platform mark + install note", () => {
    // The five ReleasePublisher.PlatformOf tokens with the artifact names the real manifest ships (ReleasePublisher.cs:63-74),
    // so a false mark anywhere below would be a real visitor downloading the wrong build.
    const PLATFORMS = {
        latest: "2026.11.05-1812",
        versions: [
            {
                version: "2026.11.05-1812",
                artifacts: [
                    { platform: "linux-x64", file: "idnet-client-linux-x64", sha256: "d".repeat(64), size: 20000000 },
                    { platform: "linux-arm64", file: "idnet-client-linux-arm64", sha256: "e".repeat(64), size: 19000000 },
                    { platform: "osx-arm64", file: "idnet-client-mac", sha256: "f".repeat(64), size: 18000000 },
                    { platform: "win-x64", file: "idnet-client-win.exe", sha256: "0".repeat(64), size: 17000000 },
                    { platform: "android", file: "idnet-android.apk", sha256: "1".repeat(64), size: 16000000 },
                ],
            },
        ],
    };

    /** The browser identity detectPlatform reads at render time. */
    function stubNavigator(userAgent: string, platform: string) {
        vi.stubGlobal("navigator", { userAgent, platform });
    }

    async function mountCatalog() {
        const stub = stubFetch();
        stub.succeedWith(PLATFORMS);
        const view = render(<Downloads />);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(1));
        return view;
    }

    /** Platform cells carrying the "your device" chip. */
    function markedPlatforms(container: HTMLElement): string[] {
        return [...container.querySelectorAll("section.ui-panel tr")]
            .filter((tr) => tr.querySelector("th") === null)
            .map((tr) => tr.querySelector("td")?.textContent ?? "")
            .filter((t) => t.includes("your device"))
            .map((t) => t.replace("your device", "").trim());
    }

    it("a Linux x86-64 visitor sees the linux-x64 row marked and every other row left alone", async () => {
        stubNavigator("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux x86_64");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual(["linux-x64"]);
    });

    it("a Linux aarch64 visitor gets linux-arm64 — the x64 row must never claim an ARM box", async () => {
        stubNavigator("Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux aarch64");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual(["linux-arm64"]);
    });

    it("an unrecognized userAgent marks nothing and keeps the note generic", async () => {
        stubNavigator("Mozilla/5.0 (SymbianOS/9.4; U; Series60/5.0) AppleWebKit/525.13", "");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual([]); // degrade to no mark, not a wrong one
        expect(view.container.querySelector("#downloads-install-note")).toBeNull(); // the static note is replaced by the install block (spec #215)
    });

    it("an iPhone visitor is never marked as a Mac despite the 'like Mac OS X' in its UA", async () => {
        stubNavigator("Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.6 Mobile/15E148 Safari/604.1", "iPhone");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual([]); // no iOS artifact ships — the spoofed Mac UA must not hit the osx-arm64 row
    });

    it("the install block replaces the old note and leads the release tables", async () => {
        stubNavigator("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Win32");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual(["win-x64"]);
        const install = view.container.querySelector("#downloads-install-panel") as HTMLElement;
        expect(install).not.toBeNull();
        expect(view.container.querySelector("#downloads-install-note")).toBeNull();
        const release = view.container.querySelector("section.ui-panel:not(#downloads-install-panel)") as HTMLElement;
        expect(install.compareDocumentPosition(release) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy(); // the one-command install comes first
    });
});
