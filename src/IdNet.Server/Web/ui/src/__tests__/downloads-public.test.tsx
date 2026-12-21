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
// origin; over http it must offer none (a piped script over cleartext is unverifiable code execution). Spec #234 adds the
// fourth row — the server bootstrap — under the SAME gate, for every visitor; spec #380's follow-up adds the fifth — the
// OpenWrt router bootstrap (plain `sh`, the router shell is root) under the same gate.
describe("public downloads — install block", () => {
    async function mount(secure: boolean) {
        const stub = stubFetch();
        stub.succeedWith(MANIFEST);
        const view = render(<Downloads secureOverride={secure} />);
        await waitFor(() => expect(view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel)")).toHaveLength(2));
        return view;
    }

    /** Every command the panel offers, rebuilt from the page's own origin (the same rule installRows applies). */
    function commands() {
        const base = encodeURIComponent(`${window.location.origin}/downloads/`);
        return {
            unix: `curl -fsSL '${window.location.origin}/downloads/install.sh?base=${base}' | sudo sh`,
            windows: `irm '${window.location.origin}/downloads/install.ps1?base=${base}' | iex`,
            server: `curl -fsSL '${window.location.origin}/downloads/install-server.sh?base=${base}' | sudo sh`,
            openwrt: `curl -fsSL '${window.location.origin}/downloads/install-openwrt.sh?base=${base}' | sh`,
        };
    }

    /** The RowsGrid label of one row, or undefined when the panel offers no such row. */
    function rowLabel(container: Element, text: string): HTMLElement | undefined {
        return [...container.querySelectorAll<HTMLElement>(".row-label")].find((l) => l.textContent === text);
    }

    it("over https renders the three client rows plus the server and OpenWrt rows, every command carrying this page's origin", async () => {
        const view = await mount(true);
        const panel = view.container.querySelector("#downloads-install-panel") as HTMLElement;
        expect(panel).not.toBeNull();
        expect(view.container.querySelector("#downloads-install-insecure")).toBeNull();

        const labels = [...panel.querySelectorAll(".row-label")].map((l) => l.textContent);
        expect(labels).toEqual(["Linux · x64 / arm64", "macOS · Apple Silicon", "Windows · x64 · elevated PowerShell", "Linux · server", "OpenWrt · arm64 / x64 · root shell"]);

        const expected = commands();
        const rendered = [...panel.querySelectorAll("pre.cfg")].map((p) => p.textContent);
        // the server command rides install-server.sh and the OpenWrt one install-openwrt.sh (plain `sh` — the router
        // shell is root, no sudo), both shown to all visitors
        expect(rendered).toEqual([expected.unix, expected.unix, expected.windows, expected.server, expected.openwrt]);
    });

    it("the server row is a copyable row like the client ones and its note names the systemd service and the in-place update", async () => {
        const view = await mount(true);
        const panel = view.container.querySelector("#downloads-install-panel") as HTMLElement;
        const label = rowLabel(view.container, "Linux · server");
        expect(label, "the Linux · server row is missing").toBeTruthy(); // the panel offers the server row over https
        expect(label?.nextElementSibling?.querySelector("button")?.textContent).toBe("copy"); // the kit CopyButton, not a new widget
        expect(label?.nextElementSibling?.nextElementSibling?.textContent).toBe(commands().server); // its command block below the row

        const note = panel.querySelector("#downloads-install-server-note")?.textContent ?? "";
        expect(note).toContain("idnet-server");
        expect(note).toContain("systemd service");
        expect(note).toContain("re-run"); // re-running updates the installed server in place
    });

    it("over http offers no command, only the https hint — the server and OpenWrt commands included", async () => {
        const view = await mount(false);
        expect(view.container.querySelector("#downloads-install")).toBeNull();
        expect(view.container.querySelector("#downloads-install-server-note")).toBeNull(); // the note belongs to the secure panel
        expect(view.container.querySelector("#downloads-install-insecure")?.textContent).toContain("only over https");
        expect(view.container.textContent).not.toContain("install.sh?base=");
        expect(view.container.textContent).not.toContain("install-server.sh");
        expect(view.container.textContent).not.toContain("install-openwrt.sh");
        expect(view.container.textContent).not.toContain("Linux · server");
        expect(view.container.textContent).not.toContain("OpenWrt");
    });

    it("the copy button puts the whole command on the clipboard", async () => {
        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (X11; Linux x86_64)", platform: "Linux x86_64", clipboard: { writeText } });
        const view = await mount(true);

        fireEvent.click(view.container.querySelector("#downloads-install button") as HTMLButtonElement);

        expect(writeText).toHaveBeenCalledWith(commands().unix);
    });

    it("the server row's copy button puts the install-server.sh command on the clipboard", async () => {
        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (X11; Linux x86_64)", platform: "Linux x86_64", clipboard: { writeText } });
        const view = await mount(true);

        const label = rowLabel(view.container, "Linux · server") as HTMLElement;
        fireEvent.click(label.nextElementSibling!.querySelector("button") as HTMLButtonElement);

        expect(writeText).toHaveBeenCalledWith(commands().server);
    });

    it("the OpenWrt row is a copyable row like the others and pipes to plain sh — the router shell is root, no sudo", async () => {
        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (X11; Linux x86_64)", platform: "Linux x86_64", clipboard: { writeText } });
        const view = await mount(true);

        const label = rowLabel(view.container, "OpenWrt · arm64 / x64 · root shell");
        expect(label, "the OpenWrt row is missing").toBeTruthy(); // the panel offers the router bootstrap over https
        expect(label?.nextElementSibling?.querySelector("button")?.textContent).toBe("copy"); // the kit CopyButton, not a new widget
        expect(label?.nextElementSibling?.nextElementSibling?.textContent).toBe(commands().openwrt); // its command block below the row
        expect(commands().openwrt).toContain("install-openwrt.sh?base="); // the same ?base= idiom as every other row
        expect(commands().openwrt.endsWith("| sh")).toBe(true); // no sudo: install-openwrt.sh expects the root shell OpenWrt already gives

        fireEvent.click(label!.nextElementSibling!.querySelector("button") as HTMLButtonElement);
        expect(writeText).toHaveBeenCalledWith(commands().openwrt);
    });
});

// Visitor platform detection + install note (plan #83 item 6): the page must mark exactly the artifact row that
// matches the browser it runs in, and never mark when it is not sure. Spec #234 adds the rule that no browser ever maps
// onto a `server-*` key — the server artifacts of a release are listed, but never claimed as "your device".
// Tests drive the real Downloads mount with a stubbed navigator + fetch — the same entry point the served downloads.html uses.
describe("public downloads — visitor platform mark + install note", () => {
    // The ReleasePublisher.PlatformOf tokens with the artifact names the real manifest ships (ReleasePublisher.cs:63-74),
    // so a false mark anywhere below would be a real visitor downloading the wrong build. The two trailing server-* rows
    // are the spec #234 pair: they render among the client rows and must stay unmarked for every browser.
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
                    { platform: "android", file: "idnet-client-android.apk", sha256: "1".repeat(64), size: 16000000 },
                    { platform: "server-linux-x64", file: "idnet-server-linux-x64", sha256: "2".repeat(64), size: 64000000 },
                    { platform: "server-linux-arm64", file: "idnet-server-linux-arm64", sha256: "3".repeat(64), size: 62000000 },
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

        expect(markedPlatforms(view.container)).toEqual(["linux-x64"]); // …and never the server-linux-x64 row sitting in the same table
    });

    it("a Linux aarch64 visitor gets linux-arm64 — the x64 row must never claim an ARM box", async () => {
        stubNavigator("Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux aarch64");
        const view = await mountCatalog();

        expect(markedPlatforms(view.container)).toEqual(["linux-arm64"]); // …same for the ARM pair: the client arm64 row, not server-linux-arm64
    });

    it("the server artifacts render in the release table under their server-* keys and no browser chips them", async () => {
        for (const ua of [
            ["Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux x86_64"],
            ["Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux aarch64"],
            ["Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "MacIntel"],
            ["Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Win32"],
        ]) {
            stubNavigator(ua[0], ua[1]);
            const view = await mountCatalog();

            // The platform cells of the server rows stay the bare key — a chip would append " your device" to the text.
            const cells = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) tr")]
                .filter((tr) => tr.querySelector("th") === null)
                .map((tr) => tr.querySelector("td")?.textContent ?? "");
            expect(cells.filter((t) => t.startsWith("server-"))).toEqual(["server-linux-x64", "server-linux-arm64"]);
            expect(markedPlatforms(view.container).every((p) => !p.startsWith("server-"))).toBe(true); // detectPlatform maps no browser to a server key
        }
    });

    it("a server artifact downloads from the public route like any other file of the release", async () => {
        stubNavigator("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36", "Linux x86_64");
        const view = await mountCatalog();

        const anchors = [...view.container.querySelectorAll("section.ui-panel:not(#downloads-install-panel) a")];
        const serverLinks = anchors.filter((a) => (a.getAttribute("href") ?? "").includes("idnet-server-"));
        expect(serverLinks.map((a) => a.getAttribute("href"))).toEqual([
            "/downloads/2026.11.05-1812/idnet-server-linux-x64",
            "/downloads/2026.11.05-1812/idnet-server-linux-arm64",
        ]);
        expect(serverLinks.every((a) => a.hasAttribute("download"))).toBe(true); // the same download attribute convention as the client files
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
