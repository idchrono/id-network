import type { Meta, StoryObj } from "@storybook/react-vite";
import { PageMenu } from "./PageMenu";
import type { PageMenuItem } from "./PageMenu";
import { Sample } from "../story-support";

// The compact ☰ menu both headers render below 600 px (plan #57 task 04 moved it here with its
// .page-menu* rules in ui.css) — so at the viewer's default width every story below paints NOTHING:
// ui.css keeps .page-menu-toggle/-backdrop/-panel display:none above 599.98 px. Shrink the viewport
// (viewer viewport/responsive controls, or a narrow window) into the compact zone to see the sheet;
// no CSS is duplicated here. Open/closed is component-internal state (toggle click, backdrop click,
// Escape, close-on-page-change) — hover/click drive it in the viewer; Open uses a one-line play
// click so the panel shows on load. Items mirror the client's eight pages; check both toolbar themes
// via the preview's theme switcher.
const meta = {
  title: "ui/PageMenu",
  component: PageMenu,
} satisfies Meta<typeof PageMenu>;

export default meta;
type Story = StoryObj<typeof meta>;

// The client's eight pages (App.tsx NAV) replicated locally — the kit never imports app code.
const MENU_ITEMS: PageMenuItem[] = (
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
).map(([id, label]) => ({ id, label }));

// UnsavedDot's markup, replicated locally (same as TabBar.stories' dirtyBadge): the warn dot on the
// Routing item, coloured by ui.css's `.page-menu-panel .dirty-dot` rule.
const dirtyBadge = (
  <span className="dirty-dot" role="img" aria-label="unsaved traffic rules" title="unsaved traffic rules — save or discard them on Routing → Traffic rules">
    •
  </span>
);
const dirtyItems = MENU_ITEMS.map((i) => (i.id === "routing" ? { ...i, badge: dirtyBadge } : i));

// The client header's footer as the real call passes it: version string + "change token" ghost
// button (ui.css styles button.ghost; the panel rule lays the footer out below the list).
const footer = (
  <>
    <span>v1.4.0 · server v1.4.0</span>
    <button className="ghost" title="forget the token and sign in again">
      change token
    </button>
  </>
);

// Closed: the toggle alone, naming the current page — what replaces #navbar/.tab-bar in the compact zone.
export const Closed: Story = {
  render: () => (
    <Sample>
      <PageMenu items={MENU_ITEMS} current="connection" onSelect={() => {}} />
    </Sample>
  ),
};

// Open: the full-width sheet with the eight items (Routing carrying the warn dot), aria-current on
// the active one and the footer — the state a click, not a prop, produces, so a trivial play click
// drives it (same event the reader would trigger). Only reads below 600 px: above it every part is
// display:none, so in a wide viewport the play "clicks" an invisible toggle — nothing to see there.
export const Open: Story = {
  play: ({ canvasElement }) => {
    canvasElement.querySelector<HTMLButtonElement>(".page-menu-toggle")?.click();
  },
  render: () => (
    <Sample>
      <PageMenu items={dirtyItems} current="connection" onSelect={() => {}} footer={footer} />
    </Sample>
  ),
};

// ToggleDirty: the `dirty` prop's warn dot on the closed toggle — what the client shows for unsaved
// Routing edits while another page is open (`dirty={s.trafficDirty && s.page !== "routing"}`).
export const ToggleDirty: Story = {
  render: () => (
    <Sample>
      <PageMenu items={MENU_ITEMS} current="connection" onSelect={() => {}} dirty />
    </Sample>
  ),
};
