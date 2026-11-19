import { cx } from "../cx";
import { fmtBytes } from "../format";
import type { ReactNode } from "react";
import { Button } from "./Button";
import { EmptyState } from "./EmptyState";
import { Hint } from "./Hint";
import { Panel } from "./Panel";
import { Spinner } from "./Spinner";
import { Stack } from "./Stack";
import { SummaryStrip, SummaryTile } from "./SummaryTile";
import { Table } from "./Table";
import { TableWrap } from "./TableWrap";
import { Td } from "./Td";
import { Tr } from "./Tr";

// The temporary-files card (spec #237 S3): one shared face for both hosts' debris inventory — the client's Diagnostics →
// Storage sub-tab and the server's Maintenance panel render THIS from their GET /api/temp answer. Presentational only:
// it never fetches, never confirms, never toasts — the app owns the confirm + clean round trip and feeds `busy` while it
// runs. What the rows mean is the scanner's contract (S2): one row per debris class with matches, bytes already skipping
// live work, so "clean" here can never be offered for bytes the report did not count.
export interface TempFilesPanelItem {
  id: string; // the debris class id (update-downloads, exe-leftovers, …) — stable, from the source owner
  label: string; // human name of the class
  root: string; // the folder the class lives in — shown so the operator sees what a clean would walk
  bytes: number; // total size of the class's stale entries (recursive for directory classes)
  count: number; // how many entries that size is made of
}

export interface TempFilesPanelProps {
  items: TempFilesPanelItem[]; // one row per class with debris; [] renders the empty state
  busy?: boolean; // the clean POST is in flight: the button shows its spinner and nothing else is offered
  onClean?: () => void; // the clean press — the app confirms, POSTs, toasts and reloads; the panel just asks
  hint?: ReactNode; // the "what clean removes" hint body — each host names ITS debris classes and windows (spec #237 S4); defaults to the client's
  emptyText?: ReactNode; // the empty-state line — same host-specific classes as the hint (spec #237 S4); defaults to the client's
  id?: string;
  className?: string;
}

export function TempFilesPanel({ items, busy = false, onClean, hint, emptyText, id, className }: TempFilesPanelProps) {
  const empty = items.length === 0;
  const totalBytes = items.reduce((a, i) => a + i.bytes, 0);
  const totalCount = items.reduce((a, i) => a + i.count, 0);
  return (
    <Panel
      id={id}
      className={cx("temp-files-panel", className)}
      title="Temporary files"
      actions={
        <Button id="temp-clean" variant="primary" disabled={busy || empty} onClick={onClean} title="removes abandoned debris only — live downloads and staged updates are never touched">
          {busy && <Spinner />} {busy ? "cleaning…" : "clean"}
        </Button>
      }
    >
      {empty ? (
        <EmptyState id="temp-empty">
          {emptyText ?? "no temporary files — abandoned downloads, crashed-update binaries and stale settings writes all left no debris."}
        </EmptyState>
      ) : (
        <Stack gap="md">
          <SummaryStrip>
            <SummaryTile label="To reclaim" value={fmtBytes(totalBytes)} tone="accent" />
            <SummaryTile label="Entries" value={totalCount} />
          </SummaryStrip>
          <TableWrap>
            <Table id="temp-items" columns={["source", "size", "files", "folder"]}>
              {items.map((i) => (
                <Tr key={i.id}>
                  <Td label="source">{i.label}</Td>
                  <Td label="size" className="mono">{fmtBytes(i.bytes)}</Td>
                  <Td label="files" className="mono">{i.count}</Td>
                  <Td label="folder" className="mono dim">{i.root}</Td>
                </Tr>
              ))}
            </Table>
          </TableWrap>
          <Hint summary="what clean removes">
            {hint ?? (
              <p>
                Each row is one class of abandoned debris — downloads of updates nobody installed, binaries a crashed self-update
                left next to the program, half-written settings files. Clean deletes exactly the rows listed: a download still
                running, the staged update waiting for its Install press, and anything younger than an hour is never listed and
                never removed. A file that refuses deletion — another user&rsquo;s under a shared temp, the running image parked by
                Windows — stays and the rest of the sweep still goes.
              </p>
            )}
          </Hint>
        </Stack>
      )}
    </Panel>
  );
}
