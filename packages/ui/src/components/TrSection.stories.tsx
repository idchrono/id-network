import type { Meta, StoryObj } from "@storybook/react-vite";
import { Badge } from "./Badge";
import { Button } from "./Button";
import { Table } from "./Table";
import { TableWrap } from "./TableWrap";
import { Td } from "./Td";
import { Tr } from "./Tr";
import { TrSection } from "./TrSection";
import { Sample } from "../story-support";

// The group/family header row of the kit Table (plan #66 P4): `.rt-section` renders as a section
// band in the compact card layout while the member rows below it become the cards — the sweep
// tests exempt its cells from the data-label contract. Check under both toolbar themes.
const meta = {
  title: "ui/TrSection",
  component: TrSection,
} satisfies Meta<typeof TrSection>;

export default meta;
type Story = StoryObj<typeof meta>;

export const GroupBand: Story = {
  // the exit-rule / app-group band: app class merges after rt-section, role stays "row"
  render: () => (
    <Sample>
      <TableWrap>
        <Table id="exit-rules" columns={["pattern", "gateway", ""]}>
          <TrSection className="er-group">
            <Td colSpan={3}>
              streaming <Badge tone="accent">3 rules</Badge>
            </Td>
          </TrSection>
          <Tr>
            <Td label="pattern" className="mono">*.netflix.com</Td>
            <Td label="gateway" className="mono">10.64.0.9</Td>
            <Td className="row-actions"><Button variant="danger">delete</Button></Td>
          </Tr>
          <Tr>
            <Td label="pattern" className="mono">*.spotify.com</Td>
            <Td label="gateway" className="mono">10.64.0.4</Td>
            <Td className="row-actions"><Button variant="danger">delete</Button></Td>
          </Tr>
        </Table>
      </TableWrap>
    </Sample>
  ),
};

export const DisabledBand: Story = {
  // the app's own band modifiers (the off/dim state, data-* anchors) pass through
  render: () => (
    <Sample>
      <TableWrap>
        <Table id="app-groups" columns={["app", ""]}>
          <TrSection className="er-group off" data-app-group="office-suite">
            <Td colSpan={2}>
              office-suite <span className="dim">disabled</span>
            </Td>
          </TrSection>
          <Tr>
            <Td label="app" className="mono">docs.example.ru</Td>
            <Td className="row-actions"><Button variant="danger">delete</Button></Td>
          </Tr>
        </Table>
      </TableWrap>
    </Sample>
  ),
};
