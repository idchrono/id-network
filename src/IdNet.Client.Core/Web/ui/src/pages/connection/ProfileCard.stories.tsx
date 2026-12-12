import type { Meta, StoryObj } from "@storybook/react-vite";
import ProfileCard from "./ProfileCard";
import type { Profile } from "../../types";

const profile: Profile = { id: "home", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 443, serverPubHex: "ab".repeat(32), network: "corp" };
const meta = { title: "Client/ProfileCard", component: ProfileCard, args: { profile, liveName: "home-network-via-frankfurt-office-gateway-primary", connected: true, onReimport: () => {} } } satisfies Meta<typeof ProfileCard>;
export default meta;
type Story = StoryObj<typeof meta>;

export const InUse: Story = { render: (args) => <div style={{ background: "var(--bg)", padding: 16 }}><ProfileCard {...args} /></div> };
// #351: a re-import while a session runs — the live session still names the former config, the imported one applies at the next connect.
export const NextConnect: Story = { render: (args) => <div style={{ background: "var(--bg)", padding: 16 }}><ProfileCard {...args} profile={{ ...profile, name: "lab" }} /></div> };
export const NoServerKey: Story = { render: (args) => <div style={{ background: "var(--bg)", padding: 16 }}><ProfileCard {...args} profile={{ ...profile, serverPubHex: null }} connected={false} liveName={null} /></div> };
