import type { Meta, StoryObj } from "@storybook/react-vite";
import { Badge } from "./Badge";
import { Sample } from "../story-support";

// The label chip: flat (decision 2), four colour tones absorbing both apps' drifted twins —
// key/gw/latest→accent, err-badge/rev/diag-fail→err, warn-text/transport-fallback/diag-warn→warn,
// plain/diag-skip/group-off→neutral. The dynamic compositions the apps compose today
// (`badge diag-${status}`, `badge chip transport-${kind}`) stay expressible through tone + className.
const meta = {
  title: "ui/Badge",
  component: Badge,
} satisfies Meta<typeof Badge>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Tones: Story = {
  // every tone, side by side — check all four under both toolbar themes
  render: () => (
    <Sample>
      <p>
        <Badge>neutral</Badge> <Badge tone="accent">accent</Badge> <Badge tone="warn">warn</Badge>{" "}
        <Badge tone="err">err</Badge>
      </p>
    </Sample>
  ),
};

export const HeroChips: Story = {
  // the client hero's fact-chip row: `badge chip` labels, the server one mono
  render: () => (
    <Sample>
      <p>
        <Badge chip mono>
          srv.example:7443
        </Badge>{" "}
        <Badge chip tone="accent" className="transport-tcp">
          UDP ← TCP asked
        </Badge>{" "}
        <Badge chip tone="warn" className="transport-fallback">
          TCP → UDP fallback
        </Badge>{" "}
        <Badge chip>connected</Badge>
      </p>
    </Sample>
  ),
};

export const DoctorStatuses: Story = {
  // `badge diag-${status}`: the doctor run's four verdicts, each composed dynamically via className
  // (the class stays the app-side hook) with the tone the status means
  render: () => {
    const DIAG_TONE = { pass: "accent", warn: "warn", fail: "err", skip: "neutral" } as const;
    const statuses = ["pass", "warn", "fail", "skip"] as const;
    return (
      <Sample>
        <ul style={{ listStyle: "none", margin: 0, padding: 0, display: "grid", gap: 6, width: "max-content" }}>
          {statuses.map((status) => (
            <li key={status}>
              <Badge tone={DIAG_TONE[status]} className={"diag-" + status}>
                {status}
              </Badge>{" "}
              <span className="dim mono">check-{status}</span>
            </li>
          ))}
        </ul>
      </Sample>
    );
  },
};

export const TableFlags: Story = {
  // table badges both apps hang on rows — profiles' network flag (neutral), exit/gw (accent),
  // revoked (err), the blocked access rule (err), the TLS warning (warn), an id-anchored counter
  render: () => (
    <Sample>
      <p>
        <Badge>mesh-net</Badge> <Badge tone="accent">exit</Badge> <Badge tone="err">revoked</Badge>{" "}
        <Badge tone="err" className="err-badge">
          block
        </Badge>{" "}
        <Badge id="capture-count" tone="warn" className="insecure-badge">
          HTTP — not protected by TLS
        </Badge>
      </p>
    </Sample>
  ),
};
