import type { Meta, StoryObj } from "@storybook/react-vite";
import { renderToStaticMarkup } from "react-dom/server";
import { Badge } from "./Badge";
import { Button } from "./Button";
import { Dot } from "./Dot";
import { MonoBlock } from "./MonoBlock";
import { Table } from "./Table";
import { TableWrap } from "./TableWrap";
import { Td } from "./Td";
import { Th } from "./Th";
import { Tr } from "./Tr";
import { Sample } from "../story-support";

// The compact-card table (plan #66 P4, AC3): `Table` + `Tr`/`Td` emit the whole contract —
// `class="rt"`, the ARIA roles (`table`/`rowgroup`/`row`/`columnheader`/`cell`) and each
// `td[data-label]` — from the props alone, exactly what the two apps' responsive-conventions
// sweeps pin and what responsive.css rearranges into row-cards. Check under both toolbar themes;
// narrow the viewport to see every row become a label/value card.
const meta = {
  title: "ui/Table",
  component: Table,
} satisfies Meta<typeof Table>;

export default meta;
type Story = StoryObj<typeof meta>;

const COLUMNS = ["name", "status", "overlay ip", "last seen", ""];

const rows = [
  { name: "laptop", online: true, ip: "10.64.0.2", seen: "just now" },
  { name: "phone", online: false, ip: "10.64.0.7", seen: "2h ago" },
];

function DevicesBody() {
  return (
    <>
      {rows.map((r) => (
        <Tr key={r.name}>
          <Td label="name" className="name">{r.name}</Td>
          <Td label="status">
            <Dot state={r.online ? "on" : "off"} /> {r.online ? "online" : "offline"}
          </Td>
          <Td label="overlay ip" className="mono">{r.ip}</Td>
          <Td label="last seen" className="dim">{r.seen}</Td>
          <Td className="row-actions">
            <Button variant="danger">revoke</Button>
          </Td>
        </Tr>
      ))}
    </>
  );
}

export const Default: Story = {
  // the server Devices table shape: id on the table, the action column with no header → data-label=""
  render: () => (
    <Sample>
      <TableWrap>
        <Table id="clients" columns={COLUMNS}>
          <DevicesBody />
        </Table>
      </TableWrap>
    </Sample>
  ),
};

export const RichColumns: Story = {
  // string columns become <Th>; a column passes a <Th> for its className / interactive header
  render: () => (
    <Sample>
      <TableWrap>
        <Table
          id="capture-table"
          columns={[
            <Th key="c" className="mono dim">pattern</Th>,
            "gateway",
            "count",
          ]}
        >
          <Tr>
            <Td label="pattern" className="mono">example.ru</Td>
            <Td label="gateway" className="mono">10.64.0.9</Td>
            <Td label="count">42</Td>
          </Tr>
        </Table>
      </TableWrap>
    </Sample>
  ),
};

export const HiddenToggle: Story = {
  // className merges after rt (the Statistics drops table shows/hides the whole table this way)
  render: () => (
    <Sample>
      <TableWrap>
        <Table id="drops" className="hidden" columns={["reason", "count"]}>
          <Tr>
            <Td label="reason">no route</Td>
            <Td label="count">3</Td>
          </Tr>
        </Table>
        <p className="dim">the table renders but stays `.hidden` — the `rt` class keeps `hidden` as an extra.</p>
      </TableWrap>
    </Sample>
  ),
};

// AC3 demonstration: the markup the components EMIT, straight from renderToStaticMarkup — every
// attribute the responsive-conventions sweeps assert appears with no app-side hand-writing:
// table.rt[role=table], thead/tbody/tfoot[role=rowgroup] (tfoot only when `foot` is passed — P5,
// the traffic table's totals row), tr[role=row], th[role=columnheader], td[role=cell][data-label]
// (the action column's label is "").
export const EmittedContract: Story = {
  render: () => {
    const html = renderToStaticMarkup(
      <Table id="clients" columns={["name", ""]} foot={<Tr className="totals"><Td label="name">total</Td><Td>2</Td></Tr>}>
        <Tr>
          <Td label="name">laptop</Td>
          <Td className="row-actions"><Badge tone="err">revoked</Badge></Td>
        </Tr>
      </Table>,
    );
    return (
      <Sample>
        <Table id="clients-live" columns={["name", ""]} foot={<Tr className="totals"><Td label="name">total</Td><Td>2</Td></Tr>}>
          <Tr>
            <Td label="name">laptop</Td>
            <Td className="row-actions"><Badge tone="err">revoked</Badge></Td>
          </Tr>
        </Table>
        <MonoBlock>{html.replaceAll("><", ">\n<")}</MonoBlock>
      </Sample>
    );
  },
};

export const FootTotals: Story = {
  // foot= renders <tfoot role="rowgroup"> after the body — the server traffic table's total row,
  // provably not movable into tbody (sweeps pin tbody rows), so the shell goes kit with `foot`
  render: () => (
    <Sample>
      <TableWrap>
        <Table
          id="traffic"
          columns={["domain", "queries", "bytes"]}
          foot={
            <Tr>
              <Td label="domain" className="name">total</Td>
              <Td label="queries">1 248</Td>
              <Td label="bytes">3.2 MB</Td>
            </Tr>
          }
        >
          <Tr>
            <Td label="domain" className="mono">example.ru</Td>
            <Td label="queries">1 043</Td>
            <Td label="bytes">2.9 MB</Td>
          </Tr>
          <Tr>
            <Td label="domain" className="mono">idk.bot</Td>
            <Td label="queries">205</Td>
            <Td label="bytes">310 kB</Td>
          </Tr>
        </Table>
      </TableWrap>
    </Sample>
  ),
};
