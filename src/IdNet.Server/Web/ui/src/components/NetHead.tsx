// The net head above the clients table (index.html:40-47, app.js renderNetHead :110) + rename/delete cards (:312-342).
import { useState } from "react";
import type { NetworkInfo } from "../types";
import { useAdmin } from "../store";
import ActionCard, { Field } from "./ActionCard";
import { AddDeviceCard } from "./AddDeviceFlow";

export default function NetHead() {
    const { store, openModal } = useAdmin();
    // app.js:110 — the head mirrors the selected network; empty when nothing is selected.
    const net = store.networks.find((n) => n.networkId === store.netId);

    return (
        <div className="net-head">
            <h2 id="net-title">{net ? net.name : ""}</h2>
            <span id="net-subnet" className="dim">
                {net ? net.networkId + " · " + net.subnet : ""}
            </span>
            <span className="spacer"></span>
            {/* app.js:363 — no selection, no card; the modal then owns name + read-only server address */}
            <button
                id="add-device"
                className="primary"
                onClick={() => {
                    if (!net) return; // app.js:364-365 guard verbatim
                    openModal("add-device", <AddDeviceCard net={net} />);
                }}
            >
                + add device
            </button>
            <button
                id="rename-net"
                className="ghost"
                onClick={() => {
                    if (!net) return; // app.js:312 — no selection, no card
                    openModal("rename-network", <RenameNetworkCard net={net} />);
                }}
            >
                rename
            </button>
            <button
                id="del-net"
                className="ghost danger"
                onClick={() => {
                    if (!net) return; // app.js:328
                    openModal("delete-network", <DeleteNetworkCard net={net} />);
                }}
            >
                delete
            </button>
        </div>
    );
}

function RenameNetworkCard({ net }: { net: NetworkInfo }) {
    const { api, toast, loadAll } = useAdmin();
    const [name, setName] = useState(net.name); // app.js prefilled input.value with the current name
    return (
        <ActionCard
            title={"rename network " + net.networkId}
            onOk={async () => {
                const trimmed = name.trim();
                if (!trimmed) throw new Error("name is required");
                await api(`/api/networks/${encodeURIComponent(net.networkId)}`, { method: "PATCH", body: JSON.stringify({ name: trimmed }) });
                toast("renamed");
                void loadAll();
            }}
        >
            <Field label="display name">
                <input value={name} onChange={(e) => setName(e.target.value)} />
            </Field>
        </ActionCard>
    );
}

function DeleteNetworkCard({ net }: { net: NetworkInfo }) {
    const { api, toast, loadAll, clearNetSelection } = useAdmin();
    return (
        <ActionCard
            title={"delete network " + net.networkId}
            onOk={async () => {
                await api(`/api/networks/${encodeURIComponent(net.networkId)}`, { method: "DELETE" });
                // app.js:337 — null the selection first, then toast and reload (loadAll picks a valid default).
                clearNetSelection();
                toast("network deleted");
                void loadAll();
            }}
        >
            <p>Forget network '{net.name}' ({net.subnet}). Live members are disconnected. This cannot be undone.</p>
        </ActionCard>
    );
}
