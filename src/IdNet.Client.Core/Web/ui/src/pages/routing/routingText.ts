// The Traffic rules table's TEXT MODE (issue #366): the whole ordered table as grouped plain text — a pure grammar,
// two directions, no imports beyond types. `serializeRoutingTable` renders the draft (the store's working set) the way
// the format documents it below; `parseRoutingText` compiles text back into rows + default + per-line errors. The text
// is a VIEW of the draft: a valid parse lands wholesale into the store (the `rules-replace` action), so isTrafficDirty,
// saveTrafficRules and useRoutingCheck keep working unchanged — the wire shape, PUT /api/routing and routing.json are
// untouched, and the table editor stays one toggle away.
//
// The format (what the user types — the whole panel content in text mode):
//
//   # Traffic rules — one ordered table: first match wins, top to bottom.
//   # Sections: "this device" (out without the tunnel) · "node <name|id>" (through an
//   # exit node) · "block" (refused). Rows: app <id> | domain <regex> | ip <cidr>,
//   # prefixed "- " to keep a row stored but off. Whole lines starting with # are comments.
//
//   default auto
//
//   this device
//     app org.mozilla.firefox
//     ip 192.168.1.0/24
//
//   node frankfurt
//     app org.telegram.messenger
//     domain \.example\.ru$
//
//   block
//     domain \.ads\.example$
//
// Grammar rules, decided (issue #366):
// - Section headers at column 0: `this device`, `block`, `node <target>`. Rows are indented; an optional `- `
//   prefix = disabled (`enabled: false`).
// - Row = kind word `app | domain | ip` + match (rest of line, trimmed). `default <auto|local|block|node>` is a
//   column-0 line; `auto` reads as unset (`""`).
// - Whole-line comments (`#` after optional whitespace) and blank lines are ignored — NO inline comments (a domain
//   regex may contain `#`).
// - Sections keep GLOBAL table order: a repeated target opens a new section, so first-match-wins precedence survives
//   the round trip. A second `this device` section, or `this device` after any flow section, is an error mirroring
//   the store's wording.
// - Node target resolution, in order: case-insensitive name match against the live gateway list → its `nodeId`;
//   else an all-hex token → used as the id (offline/unknown nodes stay id-stable); else an error. Serialization
//   writes the name when known, the id otherwise.
// - Row ids are NOT represented in text: a parsed row arrives id-less, and the store's `rules-replace` carries the
//   saved snapshot's id back for each content-equal row (an edit→revert regains the snapshot ids and the dirty bar
//   goes quiet); only a genuinely new row stays `id: ""` and the save mints it (the check endpoint tolerates empty ids).
// - The parser checks syntax, node resolution, the structural order law, empty matches, a `new RegExp` compile check
//   for domains and a CIDR shape check for `ip` — with error wording mirroring RoutingApi.ValidateDraftRow. Deeper
//   semantic laws keep riding the EXISTING POST /api/routing/check on the parsed draft; the PUT stays the final
//   authority.
import type { Rule, RuleAction, RuleKind } from "../../types";

export interface ParsedRow {
  line: number; // 1-based — error display and the uid→line map for check errors
  kind: RuleKind; // "app" | "domain" | "ip"
  match: string;
  action: RuleAction; // derived from the section: local | gateway | block
  nodeId: string | null; // gateway rows only, name-resolved to the stored id
  enabled: boolean; // false when the row starts with "- "
}

export interface ParseError {
  line: number; // 1-based
  message: string;
}

export interface ParseResult {
  ok: boolean;
  rows: ParsedRow[]; // written order == table order (first match wins); partial while a line failed
  default: string; // "" = auto; a node word resolved to its id
  errors: ParseError[];
}

// The words the grammar itself reserves at column 0 / after `default` — a node literally named one of them
// serializes by its id instead of its name, so the text never grows an ambiguous word.
const RESERVED = new Set(["auto", "local", "block"]);

// The store's order law in the text's own words (issue #366): the same sentence the dry run answers, with the
// section's name — "this device" IS the local action.
const LOCAL_ORDER_ERROR =
  'a "this device" row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win';
const IP_GATEWAY_ERROR = "an ip row cannot send traffic to a gateway — ip rows go local or block"; // RoutingApi.ValidateDraftRow's own words
const EMPTY_MATCH_ERROR = "the match must not be empty"; // …and its neighbour's
const UNKNOWN_KIND_ERROR = "kind must be app, domain or ip";
const UNKNOWN_NODE = (tok: string) => `unknown node "${tok}" — use a name from the exit-node list or the node's id`;
const NO_SECTION_ERROR = 'a row needs a section above it — "this device", "node <name>" or "block"';
const NO_NODE_TARGET_ERROR = 'a "node" section needs a target — a node name or id';
const NO_DEFAULT_VALUE_ERROR = "default needs auto, local, block or a node name or id";
const COLUMN0_ERROR =
  'column 0 takes "default …", a section ("this device" / "node <name>" / "block"), a comment (#) or a blank line';

// The CIDR shape the store's Ipv4Cidr.TryParse accepts — 'a.b.c.d/prefix', one slash, ASCII prefix 0–32, four
// decimal octets 0–255 WITHOUT leading zeros (#428: inet_aton spellings — the octal "050", hex, short forms — are
// rejected by the parser, so the shape check rejects them here too or text mode and the store would disagree).
// A shape check only: the check endpoint and the PUT stay the authority on the address itself.
const CIDR_SHAPE = /^(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})\/(\d{1,2})$/;
function validIpv4Cidr(match: string): boolean {
  const m = CIDR_SHAPE.exec(match);
  if (!m) return false;
  if (Number(m[5]) > 32) return false;
  return [m[1], m[2], m[3], m[4]].every((o) => Number(o) <= 255);
}

// The node target resolution (issue #366), in the decided order: a case-insensitive name match against the live
// gateway list wins; then an all-hex token stands for the id itself (offline/unknown nodes — the store folds
// all-hex ids to lowercase, the grammar folds the same way); then "auto" — the editor's not-picked-yet gateway
// node — reads as no node. null when the token resolves to nothing (the caller answers the unknown-node error).
function resolveNode(tok: string, gateways: { nodeId: string; name?: string | null }[]): { nodeId: string | null } | null {
  const lower = tok.toLowerCase();
  const named = gateways.find((g) => (g.name ?? "").toLowerCase() === lower);
  if (named) return { nodeId: named.nodeId };
  if (lower === "auto") return { nodeId: null };
  if (/^[0-9a-f]+$/.test(lower)) return { nodeId: lower }; // all-hex stands for the id itself, folded like the store folds them
  return null;
}

/** Compile text into the table it describes. Never throws: every problem comes back as a `{line, message}` error
 *  and `ok: false` — the panel keeps the last-good draft while errors stand. */
export function parseRoutingText(text: string, gateways: { nodeId: string; name?: string | null }[]): ParseResult {
  const rows: ParsedRow[] = [];
  const errors: ParseError[] = [];
  let def = "";
  let section: { action: RuleAction; nodeId: string | null } | null = null; // the section rows currently belong to
  let localSeen = false; // a "this device" section opened — a second one is the order-law error
  let flowSeen = false; // a node/block section opened — "this device" after one is the order-law error

  const lines = text.split("\n");
  for (let i = 0; i < lines.length; i++) {
    const line = i + 1; // 1-based — the error display and the uid→line map speak it
    const raw = lines[i]!;
    if (raw.trim() === "") continue; // blank line
    if (/^\s*#/.test(raw)) continue; // whole-line comment (no inline comments — a domain regex may contain #)
    if (/^\s/.test(raw)) {
      // ---- a row: indented, optional "- " prefix keeps it stored but off
      let body = raw.replace(/^\s+/, "");
      let enabled = true;
      if (body.startsWith("- ")) {
        enabled = false;
        body = body.slice(2);
      }
      if (!section) {
        errors.push({ line, message: NO_SECTION_ERROR });
        continue;
      }
      const sp = body.search(/\s/);
      const kind = sp < 0 ? body : body.slice(0, sp);
      const match = (sp < 0 ? "" : body.slice(sp + 1)).trim();
      if (kind !== "app" && kind !== "domain" && kind !== "ip") {
        errors.push({ line, message: UNKNOWN_KIND_ERROR });
        continue;
      }
      if (match === "") {
        errors.push({ line, message: EMPTY_MATCH_ERROR });
        continue;
      }
      if (section.action === "gateway" && kind === "ip") {
        errors.push({ line, message: IP_GATEWAY_ERROR });
        continue;
      }
      if (kind === "domain") {
        try {
          new RegExp(match); // the compile check the dry run's pattern validation rides — JS's own answer
        } catch (e) {
          errors.push({ line, message: `bad regex '${match}': ${(e as Error).message}` }); // RoutingSettings.ValidatePattern's shape
          continue;
        }
      }
      if (kind === "ip" && !validIpv4Cidr(match)) {
        errors.push({ line, message: `'${match}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'` });
        continue;
      }
      rows.push({ line, kind: kind as RuleKind, match, action: section.action, nodeId: section.nodeId, enabled });
      continue;
    }
    // ---- column 0: a section header or the default line — anything else is a syntax error
    const content = raw.trim();
    const nodeHeader = /^node\b(.*)$/.exec(content);
    if (nodeHeader) {
      const target = (nodeHeader[1] ?? "").trim();
      if (target === "") {
        errors.push({ line, message: NO_NODE_TARGET_ERROR });
        continue;
      }
      const resolved = resolveNode(target, gateways);
      if (!resolved) {
        errors.push({ line, message: UNKNOWN_NODE(target) });
        continue;
      }
      flowSeen = true;
      section = { action: "gateway", nodeId: resolved.nodeId };
      continue;
    }
    if (content === "this device") {
      if (localSeen || flowSeen) {
        errors.push({ line, message: LOCAL_ORDER_ERROR }); // a second "this device", or one after any flow section
        continue;
      }
      localSeen = true;
      section = { action: "local", nodeId: null };
      continue;
    }
    if (content === "block") {
      flowSeen = true;
      section = { action: "block", nodeId: null };
      continue;
    }
    const defaultLine = /^default\b(.*)$/.exec(content);
    if (defaultLine) {
      const value = (defaultLine[1] ?? "").trim();
      if (value === "") {
        errors.push({ line, message: NO_DEFAULT_VALUE_ERROR });
        continue;
      }
      if (value === "auto") {
        def = ""; // auto reads as unset — the key routing.json writes only when set
        continue;
      }
      if (value === "local" || value === "block") {
        def = value;
        continue;
      }
      const resolved = resolveNode(value, gateways);
      if (!resolved) {
        errors.push({ line, message: UNKNOWN_NODE(value) });
        continue;
      }
      def = resolved.nodeId ?? ""; // a named/auto default resolves like a section target; "auto" was handled above
      continue;
    }
    errors.push({ line, message: COLUMN0_ERROR });
  }

  return { ok: errors.length === 0, rows, default: def, errors };
}

// The word a node is written as: the live name when one is known (and not a reserved word — a node literally named
// "block" would collide with the block section), the id itself otherwise — offline nodes stay id-stable across
// saves. A row with no node picked yet (the editor's auto gateway node) writes "auto".
function targetWord(nodeId: string | null, gateways: { nodeId: string; name?: string | null }[]): string {
  if (!nodeId) return "auto";
  const named = gateways.find((g) => g.nodeId === nodeId);
  if (named?.name && !RESERVED.has(named.name.toLowerCase())) return named.name;
  return nodeId;
}

// The Default's word: auto when unset, the sentinel as-is, else the node's word.
function defaultWord(exitDefault: string, gateways: { nodeId: string; name?: string | null }[]): string {
  if (!exitDefault) return "auto";
  if (exitDefault === "local" || exitDefault === "block") return exitDefault;
  return targetWord(exitDefault, gateways);
}

const rowLine = (r: Rule): string => `  ${r.enabled ? "" : "- "}${r.kind} ${r.match}`;

/** Render the draft as the text mode shows it: the header comments, the `default` line, then the sections —
 *  `this device` for the local rows (the store's law keeps them leading), the flow rows in table order under
 *  their node/block sections, a repeated target opening a new section so first-match-wins precedence survives.
 *  Row ids are not represented — the store's rules-replace carries the saved snapshot's id back for each
 *  content-equal row; only a genuinely new row is minted at save. */
export function serializeRoutingTable(
  rules: readonly Rule[],
  exitDefault: string,
  gateways: { nodeId: string; name?: string | null }[],
): string {
  const out: string[] = [
    "# Traffic rules — one ordered table: first match wins, top to bottom.",
    '# Sections: "this device" (out without the tunnel) · "node <name|id>" (through an',
    '# exit node) · "block" (refused). Rows: app <id> | domain <regex> | ip <cidr>,',
    '# prefixed "- " to keep a row stored but off. Whole lines starting with # are comments.',
    "",
    `default ${defaultWord(exitDefault, gateways)}`,
  ];
  const direct = rules.filter((r) => r.action === "local");
  if (direct.length > 0) {
    out.push("", "this device");
    for (const r of direct) out.push(rowLine(r));
  }
  let open: string | null = null; // the header of the flow section currently open
  for (const r of rules) {
    if (r.action === "local") continue;
    const head = r.action === "block" ? "block" : `node ${targetWord(r.nodeId, gateways)}`;
    if (head !== open) {
      out.push("", head);
      open = head;
    }
    out.push(rowLine(r));
  }
  return out.join("\n") + "\n";
}