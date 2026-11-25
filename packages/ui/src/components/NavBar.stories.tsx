import { useState } from "react";
import type { ReactNode } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { NavBar } from "./NavBar";
import type { NavBarItem } from "./NavBar";
import { Sample } from "../story-support";

// One NavBar family (plan #60): the canonical unified strip `nav.tab-bar > button.tab[.active]`,
// `aria-current="page"` on the active button only — one look and one ARIA for both hosts (the old
// Client*/Server* twin presets collapsed into `Default`/`Dirty`/`Focus`) — plus the compact ☰ form
// (`menu` + `menuInto`). Every item is a plain keyboard-focusable button, so hover/focus show on
// interaction (Tab through the strip) against the rules ui.css owns — check both toolbar themes via
// the preview's theme switcher.

// The eight client pages (App.tsx NAV) replicated locally — the kit never imports app code.
// `data-page` stays per item: the client's twelve test files select through it.
const NAV_ITEMS: NavBarItem[] = (
  [
    ["connection", "Connection"],
    ["dns", "DNS"],
    ["routing", "Routing"],
    ["firewall", "Firewall"],
    ["statistics", "Statistics"],
    ["updates", "Updates"],
    ["diagnostics", "Diagnostics"],
    ["logs", "Logs"],
  ] as const
).map(([id, label]) => ({ id, label, attrs: { "data-page": id } }));

// UnsavedDot's markup, replicated locally (the kit never imports app code): the warn dot on Routing.
const dirtyBadge = (
  <span className="dirty-dot" role="img" aria-label="unsaved traffic rules" title="unsaved traffic rules — save or discard them on Routing → Traffic rules">
    •
  </span>
);
const dirtyItems = NAV_ITEMS.map((i) => (i.id === "routing" ? { ...i, badge: dirtyBadge } : i));

// An accent-chip `badge` sample (exactly what the kit Badge renders): the "new" chip the client's update badge once put on
// the nav item (plan 71-silent-state-traps task 05; the client's UpdateBadge was deleted with spec #321 item 21 — the
// always-visible Updates panel is the offer's one surface). Kept as the kit's chip-badge sample: the strip and the ☰ sheet
// render the same `badge` node, so both forms share it.
const updateBadge = <span className="badge accent" title="update available — apply it on the Updates page">new</span>;
const updateItems = NAV_ITEMS.map((i) => (i.id === "updates" ? { ...i, badge: updateBadge } : i));

// Meta-level defaults keep every story's `render` valid under strict tsc (CSF3 requires the
// component's required props somewhere; each story overrides items/current via its render).
const meta = {
  title: "ui/NavBar",
  component: NavBar,
  args: { items: NAV_ITEMS, current: "connection", onSelect: () => {} },
} satisfies Meta<typeof NavBar>;

export default meta;
type Story = StoryObj<typeof meta>;

// The canonical strip: one nav.tab-bar, active item = .tab.active[aria-current=page].
export const Default: Story = {
  render: () => (
    <Sample>
      <NavBar items={NAV_ITEMS} current="routing" onSelect={() => {}} />
    </Sample>
  ),
};

// Plan #74 task 03 — the eight client tabs overflow the narrow end of the medium zone: ui.css gives
// .tab-bar `overflow-x: auto` (tabs keep their width, the active underline stays inside the bar), so
// the strip scrolls sideways instead of clipping. This story pins the bar to 600 px (the compact ☰
// breakpoint) where the overflow is certain; drag the viewer width 600–820 px on Default for the sweep.
export const OverflowScroll: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 600 }}>
        <NavBar items={NAV_ITEMS} current="diagnostics" onSelect={() => {}} />
      </div>
    </Sample>
  ),
};

// …and with the unsaved-changes badge on Routing (.tab-bar .dirty-dot, coloured by ui.css).
export const Dirty: Story = {
  render: () => (
    <Sample>
      <NavBar items={dirtyItems} current="connection" onSelect={() => {}} />
    </Sample>
  ),
};

// …or with an accent chip on an item (the shape of the retired plan-#71 update badge): a `badge` node — a kit Badge chip,
// styled by ui.css, rendered after the label in every form.
export const UpdateBadge: Story = {
  render: () => (
    <Sample>
      <NavBar items={updateItems} current="connection" onSelect={() => {}} />
    </Sample>
  ),
};

// Keyboard-focus demo: focus parked on a NON-active item (autoFocus through attrs) so the :focus
// ring reads against the accent-styled active item — hover moves it anywhere.
export const Focus: Story = {
  render: () => (
    <Sample>
      <NavBar items={NAV_ITEMS.map((i) => (i.id === "dns" ? { ...i, attrs: { ...i.attrs, autoFocus: true } } : i))} current="connection" onSelect={() => {}} />
    </Sample>
  ),
};

// The Routing sub-tabs are just this NavBar inside a page (same component, `role="tablist"` mode) — no separate preset.

// ── compact form: `menu` + `menuInto` portal the ☰ toggle/backdrop/sheet into the host's <header>
// (scenario moved here with PageMenu). Both apps read the header as a flex row (brand left, cluster
// right), so the stub stands LEFT of the NavBar in one row and the ☰ parts land inside that row.
// Below 600 px ui.css hides .tab-bar and shows the toggle, so at the viewer's default width the ☰
// parts paint NOTHING — shrink the viewport (viewer responsive controls, or a narrow window) into
// the compact zone to see the sheet; no CSS is duplicated here.
// Open/closed is component-internal state (toggle click, backdrop click, Escape, close-on-page-change).
const footer = (
  <>
    <span>v1.4.0 · server v1.4.0</span>
    <button className="ghost" title="forget the token and sign in again">
      change token
    </button>
  </>
);

// The host's <header> stub standing in for both apps': it shares ONE flex row with the NavBar (stub
// `flex: none` on the left, the NavBar filling the rest) and NavBar portals the compact DOM into the
// header element once the ref resolves (hosts do this before paint too).
function CompactSample({ items, current, footer, dirty }: { items: NavBarItem[]; current: string; footer?: ReactNode; dirty?: boolean }) {
  const [header, setHeader] = useState<HTMLElement | null>(null);
  return (
    <Sample>
      <div style={{ display: "flex" }}>
        <header ref={setHeader} style={{ flex: "none", display: "flex", alignItems: "center", background: "var(--panel)", padding: "0 var(--s4)" }}>
          <span style={{ color: "var(--dim)" }}>header</span>
        </header>
        <div style={{ flex: 1, minWidth: 0 }}>
          <NavBar items={items} current={current} onSelect={() => {}} menu={{ footer, dirty }} menuInto={header} />
        </div>
      </div>
    </Sample>
  );
}

// Closed: the toggle alone, naming the current page — what replaces the strip in the compact zone.
export const CompactClosed: Story = {
  render: () => <CompactSample items={NAV_ITEMS} current="connection" />,
};

// Open: the full-width sheet with the eight items (Routing carrying the warn dot), aria-current on
// the active one and the footer — the state a click, not a prop, produces, so a trivial play click
// drives it (same event the reader would trigger). Only reads below 600 px: above it every part is
// display:none, so in a wide viewport the play "clicks" an invisible toggle — nothing to see there.
export const CompactOpen: Story = {
  play: ({ canvasElement }) => {
    canvasElement.querySelector<HTMLButtonElement>(".page-menu-toggle")?.click();
  },
  render: () => <CompactSample items={dirtyItems} current="connection" footer={footer} />,
};

// The same chip badge in the sheet too (the ☰ form): it rides the item exactly as on the strip — one badge node, both
// forms. Play opens the sheet (same event the reader triggers); only reads below 600 px, like CompactOpen.
export const CompactUpdateBadge: Story = {
  play: ({ canvasElement }) => {
    canvasElement.querySelector<HTMLButtonElement>(".page-menu-toggle")?.click();
  },
  render: () => <CompactSample items={updateItems} current="connection" footer={footer} />,
};

// CompactDirty: the `dirty` flag's warn dot on the closed toggle — what the client shows for unsaved
// Routing edits while another page is open (`dirty={s.trafficDirty && s.page !== "routing"}`).
export const CompactDirty: Story = {
  render: () => <CompactSample items={NAV_ITEMS} current="connection" dirty />,
};
