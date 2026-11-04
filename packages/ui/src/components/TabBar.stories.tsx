import type { Meta, StoryObj } from "@storybook/react-vite";
import { TabBar } from "./TabBar";
import type { TabBarItem } from "./TabBar";
import { Sample } from "../story-support";

// The three nav strips of the plan #57 extraction, as props presets — each preset emits exactly the
// markup its app renders today, and every item is a plain keyboard-focusable button, so hover/focus
// show on interaction (Tab through the strip) against the rules ui.css now owns (active = accent +
// underline on #navbar/.subtabs, accent bottom-border on .tab) — check both toolbar themes.
const meta = {
  title: "ui/TabBar",
  component: TabBar,
} satisfies Meta<typeof TabBar>;

export default meta;
type Story = StoryObj<typeof meta>;

// ── client navbar: nav#navbar, aria-current on the active item, data-page per item (App.tsx NAV) ──
const NAV_ITEMS: TabBarItem[] = (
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

export const ClientNavbar: Story = {
  render: () => (
    <Sample>
      <TabBar tag="nav" id="navbar" ariaCurrent items={NAV_ITEMS} current="routing" onSelect={() => {}} />
    </Sample>
  ),
};

// …and with the unsaved-changes badge on Routing (#navbar .dirty-dot, whose colour also moved to ui.css).
export const ClientNavbarDirty: Story = {
  render: () => (
    <Sample>
      <TabBar
        tag="nav"
        id="navbar"
        ariaCurrent
        items={NAV_ITEMS.map((i) => (i.id === "routing" ? { ...i, badge: dirtyBadge } : i))}
        current="connection"
        onSelect={() => {}}
      />
    </Sample>
  ),
};

// ── Routing sub-tabs: div.subtabs[role=tablist], role="tab" + aria-selected, ids subtab-* + data-routing-sub ──
const SUB_TAB_ITEMS: TabBarItem[] = [
  { id: "rules", label: "Traffic rules", attrs: { id: "subtab-rules", "data-routing-sub": "rules" } },
  { id: "dns", label: "DNS observation", attrs: { id: "subtab-dns", "data-routing-sub": "dns" } },
  { id: "capture", label: "Capture", attrs: { id: "subtab-capture", "data-routing-sub": "capture" } },
];

export const RoutingSubTabs: Story = {
  render: () => (
    <Sample>
      <TabBar tag="div" className="subtabs" role="tablist" ariaLabel="routing sections" items={SUB_TAB_ITEMS} current="dns" onSelect={() => {}} />
    </Sample>
  ),
};

// ── server tabs: nav.tab-bar > button.tab.active, NO ARIA at all (server TabBar.tsx TABS) ──
const SERVER_TABS: TabBarItem[] = (
  [
    ["dashboard", "Dashboard"],
    ["devices", "Devices"],
    ["backups", "Backups"],
    ["downloads", "Downloads"],
    ["proxy", "Proxy"],
    ["logs", "Logs"],
    ["security", "Security"],
  ] as const
).map(([id, label]) => ({ id, label }));

export const ServerTabs: Story = {
  render: () => (
    <Sample>
      <TabBar className="tab-bar" itemClassName="tab" items={SERVER_TABS} current="backups" onSelect={() => {}} />
    </Sample>
  ),
};

// Hover/focus demos: one per preset, keyboard focus parked on a NON-active item (autoFocus through
// attrs) so the :focus ring reads against the accent-styled active item — hover moves it anywhere.
export const ClientNavbarFocus: Story = {
  render: () => (
    <Sample>
      <TabBar
        tag="nav"
        id="navbar"
        ariaCurrent
        items={NAV_ITEMS.map((i) => (i.id === "dns" ? { ...i, attrs: { ...i.attrs, autoFocus: true } } : i))}
        current="connection"
        onSelect={() => {}}
      />
    </Sample>
  ),
};

export const RoutingSubTabsFocus: Story = {
  render: () => (
    <Sample>
      <TabBar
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

export const ServerTabsFocus: Story = {
  render: () => (
    <Sample>
      <TabBar
        className="tab-bar"
        itemClassName="tab"
        items={SERVER_TABS.map((i) => (i.id === "logs" ? { ...i, attrs: { autoFocus: true } } : i))}
        current="devices"
        onSelect={() => {}}
      />
    </Sample>
  ),
};
