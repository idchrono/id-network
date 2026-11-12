// Plan #155 — design rule 3: styles come from the primitives and nowhere else. This guard fails when the server SPA
// grows a page stylesheet again: a retired `style.css`, an inline <style> in a public entry, a page importing a
// stylesheet of its own, or one of the retired legacy class names reappearing in page markup.
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

function repoRoot(): string {
    let dir = process.cwd(); // vitest runs from the app workspace; walk up to the repo root
    for (let up = 0; up < 8; up++) {
        if (existsSync(join(dir, "src/IdNet.Server/Web/ui/package.json"))) return dir;
        dir = join(dir, "..");
    }
    throw new Error("repo root not found");
}

const APP = "src/IdNet.Server/Web/ui";
// The class vocabulary the retired stylesheet owned. A page may not carry any of these again — the primitive that
// replaced each one emits its own class (Panel, PageShell, PageHeader, Table, Stats…).
const RETIRED = ["clients-tools", "dash-grid", "dash-detail", "dash-traffic-head", "dl-row-version", "client-detail", "qr-wrap"];
const classUse = (src: string, cls: string): boolean => new RegExp(`className="[^"]*\\b${cls}\\b`).test(src);

describe("no page stylesheet (plan #155)", () => {
    it("style.css is gone and the SPA entry imports only kit stylesheets", () => {
        const root = repoRoot();
        expect(existsSync(join(root, APP, "src/style.css"))).toBe(false);
        const entry = readFileSync(join(root, APP, "src/index.tsx"), "utf8");
        const imported = [...entry.matchAll(/import\s+"([^"]+\.css)"/g)].map((m) => m[1]);
        expect(imported).toEqual(["@idnet/ui/themes.css", "@idnet/ui/ui.css", "@idnet/ui/responsive.css"]);
    });

    it("the public entries carry no inline <style>", () => {
        const root = repoRoot();
        for (const file of ["join.html", "downloads.html"]) {
            const html = readFileSync(join(root, APP, file), "utf8");
            expect(html, file).not.toMatch(/<style[\s>]/);
        }
    });

    it("no page file imports its own stylesheet or carries a retired legacy class", () => {
        const root = repoRoot();
        const files = [
            ...readdirSync(join(root, APP, "src/components")).filter((f) => f.endsWith(".tsx")).map((f) => join(root, APP, "src/components", f)),
            ...["App.tsx", "join.tsx", "downloads.tsx"].map((f) => join(root, APP, "src", f)),
        ];
        for (const file of files) {
            const src = readFileSync(file, "utf8");
            expect(src, `${file} imports a stylesheet of its own`).not.toMatch(/import\s+"\.\/[^"]+\.css"/);
            for (const cls of RETIRED) {
                expect(classUse(src, cls), `${file} still carries the retired class "${cls}"`).toBe(false);
            }
        }
    });
});
