import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { Badge } from "./Badge";
import { Button } from "./Button";
import { Disclosure } from "./Disclosure";
import { Panel } from "./Panel";
import { RuleGroup } from "./RuleGroup";
import { SettingRow } from "./SettingRow";
import { Split, Stack } from "./Stack";
import { SummaryStrip, SummaryTile } from "./SummaryTile";
import { SegmentedControl } from "./SegmentedControl";
import { Switch } from "./Switch";
import { Sample } from "../story-support";

const meta = { title: "ui/Page primitives" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const PanelAndSettings: Story = {
  render: () => (
    <Sample>
      <Panel title="Connection settings" subtitle="machine-wide" actions={<Button variant="ghost">import config</Button>} footer="Machine-wide · stored in routing.json">
        <SettingRow label="Exit node" help="Where unmatched traffic goes" description="The tunnel decides first — app groups, then domain rules, then the target picked here.">
          <SegmentedControl value="auto" options={[{ value: "auto", label: "auto (first available)" }, { value: "gw1", label: "frankfurt" }]} onChange={() => {}} ariaLabel="exit target" />
        </SettingRow>
        <SettingRow label="Transport" description="UDP is the default data plane.">
          <SegmentedControl value="udp" options={[{ value: "udp", label: "UDP" }, { value: "tcp", label: "TCP" }]} onChange={() => {}} ariaLabel="transport" />
        </SettingRow>
      </Panel>
    </Sample>
  ),
};

export const Summary: Story = {
  render: () => (
    <Sample>
      <SummaryStrip>
        <SummaryTile label="App rules" value="on" tone="accent" detail="5 apps in 2 sections" />
        <SummaryTile label="Domain rules" value="on" tone="accent" detail="14 regex patterns" />
        <SummaryTile label="Exit sections" value="2/2" detail="0 offline" />
        <SummaryTile label="Transport" value="UDP" detail="live on this session" />
      </SummaryStrip>
    </Sample>
  ),
};

export const DisclosureAndRules: Story = {
  render: () => {
    const [open, setOpen] = useState(true);
    return (
      <Sample>
        <Stack gap="md">
          <Disclosure title="How it works" meta="mesh names first" defaultOpen>
            Names under <code>*.idnet</code> never leave the device.
          </Disclosure>
          <Panel inset title="App rules">
            <RuleGroup title="office-gateway" meta="3 apps" expanded={open} onToggleExpanded={() => setOpen(!open)} addLabel="+ add app" onAdd={() => {}}>
              <div>Firefox · all traffic</div>
              <div>Chromium · all traffic</div>
            </RuleGroup>
            <RuleGroup title="this device" meta="1 app" enabled={false} onToggleEnabled={() => {}} addLabel="+ add app" onAdd={() => {}}>
              <div>Telegram · direct</div>
            </RuleGroup>
          </Panel>
        </Stack>
      </Sample>
    );
  },
};

export const SplitLayout: Story = {
  render: () => (
    <Sample>
      <Split ratio="wide-left">
        <Panel title="Devices"><p className="dim">peer table</p></Panel>
        <Stack gap="md">
          <Panel title="Access rules"><Badge>allow</Badge></Panel>
          <Panel title="Port forwards"><Badge>8080</Badge></Panel>
        </Stack>
      </Split>
    </Sample>
  ),
};

export const SwitchAndBadge: Story = {
  render: () => (
    <Sample>
      <Switch checked ariaLabel="enabled" onChange={() => {}} label="enabled" />
      <Badge tone="accent">on</Badge>
    </Sample>
  ),
};
