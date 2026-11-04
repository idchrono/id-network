import { useState } from "react";
import type { ReactNode } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { NavBar } from "./NavBar";
import type { NavBarItem } from "./NavBar";
import { Sample } from "../story-support";

// One NavBar family (plan #60): the canonical unified strip `nav.tab-bar > button.tab[.active]`,
// `aria-current="page"` on the active button only — one look and one ARIA for both hosts (the old
// Client*/Server* twin presets collapsed into `Default`/`Dirty`/`Focus`) — plus the `role="tablist"`
// sub-tab mode and the compact ☰ form (`menu` + `menuInto`). Every item is a plain keyboard-focusable
// button, so hover/focus show on interaction (Tab through the strip) against the rules ui.css owns —
// check both toolbar themes via the preview's theme switcher.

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

// …and with the unsaved-changes badge on Routing (.tab-bar .dirty-dot, coloured by ui.css).
export const Dirty: Story = {
  render: () => (
    <Sample>
      <NavBar items={dirtyItems} current="connection" onSelect={() => {}} />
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

// ── Routing sub-tabs: div.subtabs[role=tablist], role="tab" + aria-selected and NO aria-current,
// ids subtab-* + data-routing-sub (App RoutingPage) — an in-card segmented control, no compact form.
const SUB_TAB_ITEMS: NavBarItem[] = [
  { id: "rules", label: "Traffic rules", attrs: { id: "subtab-rules", "data-routing-sub": "rules" } },
  { id: "dns", label: "DNS observation", attrs: { id: "subtab-dns", "data-routing-sub": "dns" } },
  { id: "capture", label: "Capture", attrs: { id: "subtab-capture", "data-routing-sub": "capture" } },
];

export const SubTabs: Story = {
  render: () => (
    <Sample>
      <NavBar tag="div" className="subtabs" role="tablist" ariaLabel="routing sections" items={SUB_TAB_ITEMS} current="dns" onSelect={() => {}} />
    </Sample>
  ),
};

export const SubTabsFocus: Story = {
  render: () => (
    <Sample>
      <NavBar
        tag="div"
        className="subtabs"
        role="tablist"
        ariaLabel="routing sections"
        items={SUB_TAB_ITEMS.map((i) => (i.id === "capture" ? { ...i, attrs: { ...i.attrs, autoFocus: true } } : i))}
        current="rules"
        onSelect={() => {}}
      />
    </Sample>
  ),
};

// ── compact form: `menu` + `menuInto` portal the ☰ toggle/backdrop/sheet into the host's <header>
// (scenario moved here with PageMenu). Below 600 px ui.css hides .tab-bar and shows the toggle, so
// at the viewer's default width the ☰ parts paint NOTHING — shrink the viewport (viewer responsive
// controls, or a narrow window) into the compact zone to see the sheet; no CSS is duplicated here.
// Open/closed is component-internal state (toggle click, backdrop click, Escape, close-on-page-change).
const footer = (
  <>
    <span>v1.4.0 · server v1.4.0</span>
    <button className="ghost" title="forget the token and sign in again">
      change token
    </button>
  </>
);

// The host's <header> stub standing in for both apps': NavBar renders the strip below it and portals
// the compact DOM into the header element once the ref resolves (hosts do this before paint too).
function CompactSample({ items, current, footer, dirty }: { items: NavBarItem[]; current: string; footer?: ReactNode; dirty?: boolean }) {
  const [header, setHeader] = useState<HTMLElement | null>(null);
  return (
    <Sample>
      <header ref={setHeader} style={{ display: "flex", alignItems: "center", background: "var(--panel)", padding: "0 var(--s4)" }}>
        <span style={{ color: "var(--dim)" }}>header</span>
      </header>
      <NavBar items={items} current={current} onSelect={() => {}} menu={{ footer, dirty }} menuInto={header} />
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

// CompactDirty: the `dirty` flag's warn dot on the closed toggle — what the client shows for unsaved
// Routing edits while another page is open (`dirty={s.trafficDirty && s.page !== "routing"}`).
export const CompactDirty: Story = {
  render: () => <CompactSample items={NAV_ITEMS} current="connection" dirty />,
};
