import type { Meta, StoryObj } from "@storybook/react-vite";
import ProfileSelect from "./ProfileSelect";
import type { Profile } from "../../types";

const profiles: Profile[] = [
  { id: "home", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 443, serverPubHex: "ab".repeat(32), network: "corp" },
  { id: "lab", name: "lab", host: "10.0.0.5", tcpPort: 8443, udpPort: 8443, serverPubHex: null },
];
const meta = { title: "Client/ProfileSelect", component: ProfileSelect, args: { profiles, activeId: "home", liveName: "home-network-via-frankfurt-office-gateway-primary", connected: true, onSelect: () => {}, onManage: () => {} } } satisfies Meta<typeof ProfileSelect>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Connected: Story = { render: (args) => <div style={{ background: "var(--bg)", padding: 16 }}><ProfileSelect {...args} /></div> };
export const NextConnect: Story = { render: (args) => <div style={{ background: "var(--bg)", padding: 16 }}><ProfileSelect {...args} activeId="lab" /></div> };
