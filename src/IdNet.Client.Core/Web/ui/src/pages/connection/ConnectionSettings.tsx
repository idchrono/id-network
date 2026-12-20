// The Connection settings card (plan #146): the mock's machine-wide panel, composed from kit controls.
import { ApplyBadge, InlineNotice, Panel, SegmentedControl, SettingRow } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore, type Transport } from "../../store";
import { exitRoleActive } from "./exitRole";
import ExitNodeSetting, { TITLE as EXIT_NODE_HELP } from "./ExitNodeSetting";

export default function ConnectionSettings() {
  const { d, api, toast } = useClient();
  const s = useStore((x) => ({ transport: x.transport }), shallowEqual);
  // Plan #181: under the exit role the whole "Exit node" row is meaningless (the role forwards, never selects) — the row
  // goes away, its description/status mirror with it.
  const exitRole = useStore((x) => exitRoleActive(x.st));

  const setTransport = async (next: Transport) => {
    const prev = s.transport;
    if (next === prev) return;
    d({ type: "routing-patch", patch: { transport: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ transport: next }) });
      d({ type: "reconnect-pending", reason: "transport" });
      toast(next === "tcp"
        ? "transport TCP — all mesh traffic over one TCP link to the server; applies at the next connect"
        : "transport UDP — mesh traffic as UDP datagrams relayed by the server; applies at the next connect");
    } catch (e) {
      d({ type: "routing-patch", patch: { transport: prev } });
      toast((e as Error).message, true);
    }
  };

  return (
    <Panel
      id="settings-card"
      title="Connection settings"
      subtitle="machine-wide"
      footer={<span className="dim small">Machine-wide · stored in routing.json</span>}
    >
      <SettingRow
        label="Transport"
        help="UDP is the default. TCP helps where UDP is blocked or lossy."
        description="UDP is the default data plane. TCP sends mesh traffic over one link to the server."
      >
        <SegmentedControl
          id="transport-select"
          ariaLabel="transport"
          value={s.transport}
          options={[{ value: "udp", label: "UDP" }, { value: "tcp", label: "TCP" }]}
          onChange={(v) => void setTransport(v as Transport)}
        />
        <ApplyBadge kind="next-connect" />
      </SettingRow>
      {!exitRole && (
        <SettingRow label="Exit node" help={EXIT_NODE_HELP} description={<ExitNodeSetting part="status" />}>
          <ExitNodeSetting part="control" />
        </SettingRow>
      )}
      <InlineNotice title="Apply semantics">
        transport and the exit-node target both apply at the next connect — a change saved while a session runs raises the
        shell&apos;s reconnect banner.
      </InlineNotice>
    </Panel>
  );
}
