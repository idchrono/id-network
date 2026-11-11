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
import { afterEach, describe, expect, it } from "vitest";
import { cleanup } from "@testing-library/react";
import { renderAuthed, settle, stubServer } from "./fakeServer";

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
    const root = repoRoot("src/IdNet.Client.Core/Web/ui/src/style.css");
    expect(root, "repo root located").not.toBeNull();
    const found = [
      ...rawSpacing(readFileSync(join(root!, "packages/ui/src/ui.css"), "utf8"), "ui.css"),
      ...rawSpacing(readFileSync(join(root!, "packages/ui/src/responsive.css"), "utf8"), "responsive.css"),
      ...rawSpacing(readFileSync(join(root!, "src/IdNet.Client.Core/Web/ui/src/style.css"), "utf8"), "style.css"),
    ];
    const foundKeys = found.map(key).sort();
    const wantKeys = ALLOW_LIST.map(key).sort();
    const surprise = foundKeys.filter((k) => !wantKeys.includes(k));
    const stale = wantKeys.filter((k) => !foundKeys.includes(k));
    expect(surprise.join("\n"), "raw-px spacing declarations outside the allow-list (C6): tokenize to --s1…--s6 or carry a task").toBe("");
    expect(stale.join("\n"), "allow-list entries no longer in the stylesheets — delete them (a migration landed)").toBe("");
  });

});
// ---- plan #125 task 17: the markup half of AC5 + kit rule pins (jsdom has no layout — pin rule text) ----

const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true }, gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }], routeMode: "full" };
const ROUTING = { localSubnets: [], exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } };
const FIREWALL = { enabled: true, defaultAction: "deny", profileCount: 0, ruleCount: 0, profiles: [], apps: [] };

async function boot(hash: string) {
  stubServer({ "/api/state": STATE, "/api/routing": ROUTING, "/api/firewall": FIREWALL });
  history.replaceState(null, "", hash);
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

afterEach(() => {
  cleanup();
  history.replaceState(null, "", "/");
});

// A label/control row is aligned when the control lives inside one of the contract wrappers: the rows-grid
// (label sibling + row-cell), the kit .field/.check stacked form, or a .grid-toolbar cell. A raw <label>
// pairing a control OUTSIDE those wrappers is the C2 defect class — the sweep fails on it.
function alignmentViolations(root: Element): string[] {
  const bad: string[] = [];
  for (const label of root.querySelectorAll<HTMLLabelElement>("label[for]")) {
    const ctl = root.querySelector(`[id="${label.htmlFor}"]`);
    if (!ctl) continue;
    // .conn-setting is the connect-bar labelled-line idiom (plan #125 task 06): a flex row on the same
    // token gaps — an aligned line, not the stacked C2 defect; the wrapping label carries the class.
    if (!ctl.closest(".rows-grid, .field, .check, .grid-toolbar, .conn-setting")) bad.push(`#${label.htmlFor}: control outside any alignment wrapper`);
  }
  for (const sel of root.querySelectorAll(".rows-grid")) {
    const kids = [...sel.children];
    for (const k of kids) {
      if (k.classList.contains("row-span")) continue;
      if (!(k.classList.contains("row-label") || k.classList.contains("row-cell"))) bad.push(`.rows-grid child without .row-label/.row-cell: ${k.className || k.tagName}`);
    }
  }
  return bad;
}

describe("markup sweep — no unaligned label/control rows survive (plan #125 AC5)", () => {
  it("connection, routing (peers + capture sub-tab) and firewall render every labelled control inside a contract wrapper", async () => {
    const routing = await boot("/#/routing"); // the capture panel is the default routing sub-tab
    expect(routing.querySelector("#capture-filter"), "the capture panel is on screen").not.toBeNull();
    const rv = alignmentViolations(routing);
    if (rv.length) throw new Error("routing: " + rv.join(" | "));
    cleanup();
    const conn = await boot("/#/connection");
    expect(alignmentViolations(conn)).toEqual([]);
    cleanup();
    const fw = await boot("/#/firewall");
    expect(alignmentViolations(fw)).toEqual([]);
  });

  it("the kit rule texts the migration rests on are pinned (ui.css, responsive.css, themes.css)", () => {
    const root = repoRoot("src/IdNet.Client.Core/Web/ui/src/style.css")!;
    const ui = readFileSync(join(root, "packages/ui/src/ui.css"), "utf8");
    const resp = readFileSync(join(root, "packages/ui/src/responsive.css"), "utf8");
    const themes = readFileSync(join(root, "packages/ui/src/themes.css"), "utf8");
    // C2 rows-grid: max-content label column + fluid cell, collapsing to one column on compact
    expect(ui).toContain(".rows-grid { display: grid; grid-template-columns: max-content minmax(0, 1fr);");
    expect(resp).toContain(".rows-grid { grid-template-columns: minmax(0, 1fr); }");
    // C3 grid-toolbar: single 1fr track + one .gt-fill; the centered variant for count rows
    expect(ui).toContain(".grid-toolbar { display: grid; grid-template-columns: 1fr; grid-auto-flow: column; grid-auto-columns: max-content;");
    expect(ui).toContain(".grid-toolbar > .gt-fill { width: 100%; min-width: 0; }");
    expect(ui).toContain(".grid-toolbar.gt-center { grid-template-columns: none; justify-content: center; }");
    // C4 shared action tracks: right-anchored max-content column grid
    expect(ui).toContain("table .row-actions { display: grid; grid-auto-flow: column; grid-auto-columns: max-content; justify-content: end;");
    // C5 footer contract: actions right, the error pinned LEFT via order
    expect(ui).toContain(".btns { display: flex;");
    expect(ui).toContain("justify-content: flex-end; }");
    expect(ui).toContain(".btns .error { flex: 1; margin: 0; order: -1; }");
    // C8 centered .net-head (control boxes share the title line)
    expect(ui).toContain(".net-head { display: flex; align-items: center;");
    // C7 width-scale tokens
    expect(themes).toContain("--w-field: 560px;");
    expect(themes).toContain("--w-control-min: 220px; --w-control: 340px;");
  });
});
