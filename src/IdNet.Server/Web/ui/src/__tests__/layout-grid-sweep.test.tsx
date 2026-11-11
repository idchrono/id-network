// Plan #125 C6 — the raw-px rhythm allow-list sweep. Every margin/padding/gap/row-gap/column-gap
// declaration in the three stylesheets that renders every page (the kit's ui.css + responsive.css and THIS app's
// style.css) must use the --s1…--s6 spacing scale (or a token that resolves to it). A raw px value sneaks a
// hand-tuned rhythm back in — the class of drift the audit counted at 93 declarations across the two apps.
// Task 05 seeds the list with the audit's count; the screen tasks (06…15) delete their own entries as they
// migrate, and task 16 zeroes the list entirely. Adding a raw-px spacing declaration anywhere in these files
// fails this test — tokenize it, or add an entry ONLY with a migration task number to carry it.
//
// Parser: comments stripped; declaration owners are the enclosing rule's selector (at-rule wrappers like
// @media contribute no label — zone rules carry their own selector). A value already containing var( or calc(
// counts as tokenized and is out of scope here (task 16 tightens the calc rule when the list empties).
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

interface Entry {
  file: "ui.css" | "responsive.css" | "style.css";
  sel: string; // the owning rule's selector, whitespace-normalized
  decl: string; // "prop: value", whitespace-normalized
  task: string; // the implement-task that deletes this entry when it tokenizes the declaration
}

function rawSpacing(css: string, file: Entry["file"]): Entry[] {
  const src = css.replace(/\/\*[\s\S]*?\*\//g, "");
  const out: Entry[] = [];
  let buf = "";
  let sel: string | null = null;
  const commit = () => {
    for (const part of buf.split(";")) {
      const m = /^\s*((?:margin|padding|gap|row-gap|column-gap)(?:-(?:top|bottom|left|right))?)\s*:\s*(.+)$/s.exec(part);
      if (!m) continue;
      const value = m[2].replace(/\s+/g, " ").trim();
      if (/\d+(?:\.\d+)?px/.test(value) && !value.includes("var(") && !value.includes("calc(")) {
        out.push({ file, sel: sel ?? "?", decl: m[1] + ": " + value, task: "?" });
      }
    }
  };
  for (const ch of src) {
    if (ch === "{") {
      const s = buf.trim().replace(/\s+/g, " ");
      sel = s.startsWith("@") ? null : s; // at-rule wrappers size their rules by nesting, not by label
      buf = "";
    } else if (ch === "}") {
      commit();
      buf = "";
      sel = null;
    } else {
      buf += ch;
    }
  }
  return out;
}

const key = (e: { file: string; sel: string; decl: string }) => e.file + "  " + e.sel + "  { " + e.decl + " }";

function repoRoot(marker: string): string | null {
  let dir = process.cwd(); // vitest runs from the app workspace; walk up to the repo root
  for (let up = 0; up < 8; up++) {
    if (existsSync(join(dir, marker))) return dir;
    dir = join(dir, "..");
  }
  return null;
}

const ALLOW_LIST: Entry[] = [] as Entry[]; /* plan #125 task 16: the audit's 93 raw-px spacing declarations are gone — the array stays so a future one-off gets a named, reviewable entry */

describe("layout-grid sweep (plan #125 C6)", () => {
  it("the raw-px rhythm allow-list matches the stylesheets exactly — no new raw px, no stale entries", () => {
    const root = repoRoot("src/IdNet.Server/Web/ui/src/style.css");
    expect(root, "repo root located").not.toBeNull();
    const found = [
      ...rawSpacing(readFileSync(join(root!, "packages/ui/src/ui.css"), "utf8"), "ui.css"),
      ...rawSpacing(readFileSync(join(root!, "packages/ui/src/responsive.css"), "utf8"), "responsive.css"),
      ...rawSpacing(readFileSync(join(root!, "src/IdNet.Server/Web/ui/src/style.css"), "utf8"), "style.css"),
    ];
    const foundKeys = found.map(key).sort();
    const wantKeys = ALLOW_LIST.map(key).sort();
    const surprise = foundKeys.filter((k) => !wantKeys.includes(k));
    const stale = wantKeys.filter((k) => !foundKeys.includes(k));
    expect(surprise.join("\n"), "raw-px spacing declarations outside the allow-list (C6): tokenize to --s1…--s6 or carry a task").toBe("");
    expect(stale.join("\n"), "allow-list entries no longer in the stylesheets — delete them (a migration landed)").toBe("");
  });

});

// ---- plan #125 task 17: server markup pins + the shared kit rule pins ----

import { cleanup, render } from "@testing-library/react";
import { afterEach } from "vitest";
import { MeshStatusView } from "../components/MeshAccessCard";

afterEach(cleanup);

function kitCss(root: string): { ui: string; resp: string; themes: string } {
  return {
    ui: readFileSync(join(root, "packages/ui/src/ui.css"), "utf8"),
    resp: readFileSync(join(root, "packages/ui/src/responsive.css"), "utf8"),
    themes: readFileSync(join(root, "packages/ui/src/themes.css"), "utf8"),
  };
}

describe("markup sweep — server rows ride the kit contracts (plan #125 AC5)", () => {
  it("the mesh URL row is a rows-grid group: URL label cell first, copy button in the control cell", () => {
    const { container } = render(<MeshStatusView status={{ state: "up", overlayIp: "100.64.0.1", port: 8787 }} reason={null} />);
    const row = container.querySelector(".mesh-url-row")!;
    expect(row.classList.contains("rows-grid")).toBe(true);
    const cells = [...row.children];
    expect(cells[0].classList.contains("row-label")).toBe(true);
    expect(cells[1].classList.contains("row-cell")).toBe(true);
    expect(cells[1].querySelector("#mesh-copy")).not.toBeNull();
  });

  it("the clients-page count row is a centered grid-toolbar and the tables emit kit row-actions cells (source pins)", () => {
    const root = repoRoot("src/IdNet.Server/Web/ui/src/style.css")!;
    const ct = readFileSync(join(root, "src/IdNet.Server/Web/ui/src/components/ClientsTable.tsx"), "utf8");
    expect(ct).toContain('<GridToolbar center id="clients-page"'); // the C3 count + show-more row (live render: server-toolbars.test)
    expect(ct).toContain('<Td className="row-actions">'); // the C4 shared action track — buttons are direct cells
    const bk = readFileSync(join(root, "src/IdNet.Server/Web/ui/src/components/BackupsPage.tsx"), "utf8");
    expect(bk).toContain('<Td className="row-actions">'); // archives: the download link shares the cell (rendered contract: server-toolbars.test)
  });

  it("the kit rule texts the migration rests on are pinned (shared with the client sweep)", () => {
    const root = repoRoot("src/IdNet.Server/Web/ui/src/style.css")!;
    const { ui, resp, themes } = kitCss(root);
    expect(ui).toContain(".rows-grid { display: grid; grid-template-columns: max-content minmax(0, 1fr);");
    expect(resp).toContain(".rows-grid { grid-template-columns: minmax(0, 1fr); }");
    expect(ui).toContain(".grid-toolbar { display: grid; grid-template-columns: 1fr; grid-auto-flow: column; grid-auto-columns: max-content;");
    expect(ui).toContain(".grid-toolbar.gt-center { grid-template-columns: none; justify-content: center; }");
    expect(ui).toContain("table .row-actions { display: grid; grid-auto-flow: column; grid-auto-columns: max-content; justify-content: end;");
    expect(ui).toContain(".btns .error { flex: 1; margin: 0; order: -1; }");
    expect(themes).toContain("--w-field: 560px;");
    expect(themes).toContain("--w-control-min: 220px; --w-control: 340px;");
  });
});
