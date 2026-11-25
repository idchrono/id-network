import type { Meta, StoryObj } from "@storybook/react-vite";
import { LogConsole } from "./LogConsole";
import type { PageParams, PageResult, WireLogEntry } from "./types";

// The shared log console (plan log-search-console, in the kit since plan #66 P6) on a scripted
// fetcher: newest-first rows with level colouring, manual search (submit only), the kit-ChipGroup
// time presets, match cycling (prev/next / Enter in the list), the no-match note for a committed search
// that returns nothing, the truncated banner + load-older cursor, and the polling follow toggle.
// Since plan #74 task 03 exclude + ci/re sit in the
// collapsed "advanced" disclosure — open it here to watch draft/commit stay submit-only. Check the
// controls and hits against both toolbar themes.
const at = (sec: number, ms = 123): string => new Date(Date.UTC(2026, 10, 5, 6, 0) + sec * 1000).toISOString().slice(0, -5) + `.${String(ms).padStart(3, "0")}Z`;

const ROWS: WireLogEntry[] = [
  // plan #230 long-line material on top: a >1 000-char sentence (wrapped continuations align under the message column) and a
  // 4 000-char whitespace-free token (hard-breaks at the console edge instead of scrolling sideways).
  { tsUtc: at(11), level: "warn", message: `route audit: ${"the exit path through the european gateway cluster crossed a reevaluated latency budget while the mesh recomputed preferred peers and the failover ranking stayed stable across the whole window ".repeat(6)}(word-wrap proof, plan #230)` },
  { tsUtc: at(10), level: "info", message: `server key : ${"0123456789abcdef".repeat(250)}  (hard-break proof, plan #230)` },
  { tsUtc: at(9), level: "error", message: "peer gw-2 handshake failed: timeout after 10s" },
  { tsUtc: at(8), level: "warn", message: "slow handshake with gw-1: 812ms" },
  { tsUtc: at(7), level: "info", message: "session established with gw-1 (10.64.0.2), noise state handshaked" },
  { tsUtc: at(6), level: "debug", message: "route update: 10.64.0.0/24 via gw-1 metric 5" },
  { tsUtc: at(5), level: "info", message: "peer gw-2 connected (192.0.2.41:51820)" },
  { tsUtc: at(4), level: "warn", message: "retry handshake with gw-2: token rejected — regenerate the join link" },
  { tsUtc: at(3), level: "info", message: "a moderately long line that wraps to the console width: " + "detail=".repeat(40) },
  { tsUtc: at(2), level: "debug", message: "stats frame: rx 4821330 tx 1102904 bytes" },
  { tsUtc: at(1), level: "info", message: "starting up — idnet-server v0.9.4" },
];

const ok = (entries: WireLogEntry[]): PageResult => ({ entries });

const meta = {
  title: "ui/LogConsole",
  component: LogConsole,
  args: {
    fetchPage: (async (p: PageParams): Promise<PageResult> => {
      const q = p.q ? ROWS.filter((r) => r.message.toLowerCase().includes(p.q!.toLowerCase())) : ROWS;
      return ok(p.cursor ? ROWS.slice(ROWS.length - 20) : q);
    }) satisfies ((p: PageParams) => Promise<PageResult>),
    storageKeyPrefix: "story-logconsole",
  },
} satisfies Meta<typeof LogConsole>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

export const Matches: Story = {
  // committed `q` from the initial hash: highlighted hits, the n/m counter and prev/next cycling
  args: { initialHashState: "#/logs?q=handshake", hashBase: "#/logs" },
};

export const Advanced: Story = {
  // plan #74 task 03: exclude + ci/re committed from the hash — they live in the collapsed "advanced"
  // disclosure (open it to see the restored values); the download filters read the same committed state
  args: { initialHashState: "#/logs?q=gw&exclude=heartbeat&ci=1&re=1", hashBase: "#/logs" },
};

export const NoMatches: Story = {
  // a committed search (q restored from the hash) whose page comes back empty: the dim relax-the-filters
  // note instead of a blank strip — distinct from the Failed error line and the Truncated banner
  args: {
    initialHashState: "#/logs?q=handshake",
    hashBase: "#/logs",
    fetchPage: (async (): Promise<PageResult> => ok([])),
  },
};

export const Truncated: Story = {
  // flag-only banner + a nextCursor to load older pages from
  args: {
    fetchPage: (async (): Promise<PageResult> => ({ entries: ROWS, truncated: true, nextCursor: "c1" })),
  },
};

export const Failed: Story = {
  // endpoint errors pass their own text through verbatim
  args: {
    fetchPage: (async (): Promise<PageResult> => {
      throw new Error("bad regex: missing ) at offset 4");
    }),
  },
};

export const WithFollow: Story = {
  // the follow toggle polls newest-since every ~2 s — the fake source grows the tail one line per tick
  args: {
    follow: {
      pollNewer: (async (sinceTs: string): Promise<WireLogEntry[]> => {
        const next = ROWS.filter((r) => String(r.tsUtc) > sinceTs); // "" asks for everything; repeat calls return the newest row only
        const fresh: WireLogEntry = { tsUtc: new Date().toISOString().slice(0, -5) + `.${String(Date.now() % 1000).padStart(3, "0")}Z`, level: "info", message: "follow: heartbeat frame" };
        return sinceTs ? [fresh] : next;
      }),
    },
  },
};
