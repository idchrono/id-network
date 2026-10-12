// The networks sidebar (index.html:33-37) + its "+ new network" card (app.js:294-310).
import { useState } from "react";
import type { NetworkInfo } from "../types";
import { useAdmin } from "../store";
import ActionCard, { Field } from "./ActionCard";

export default function NetworksSidebar() {
    const { store, selectNetwork, openModal } = useAdmin();
    return (
        <aside>
            <h2>Networks</h2>
            <ul id="networks">
                {store.networks.map((n) => (
                    // app.js:96-106 — li with the name text + a dim sub line; click selects and refetches clients.
                    <li key={n.networkId} className={n.networkId === store.netId ? "sel" : undefined} onClick={() => selectNetwork(n.networkId)}>
                        {n.name}
                        <span className="dim sub">
                            {n.networkId + " · "}
                            {n.subnet}
                        </span>
                    </li>
                ))}
            </ul>
            <button id="new-net" className="ghost wide" onClick={() => openModal("new-network", <NewNetworkCard />)}>
                + new network
            </button>
        </aside>
    );
}

function NewNetworkCard() {
    const { api, toast, loadAll } = useAdmin();
    const [name, setName] = useState(""); // vanilla read input.value at submit time; a draft state is the React shape of that
    return (
        <ActionCard
            title="new network"
            onOk={async () => {
                const trimmed = name.trim();
                if (!trimmed) throw new Error("name is required");
                const data = await api<{ network: NetworkInfo }>("/api/networks", { method: "POST", body: JSON.stringify({ name: trimmed }) });
                toast(`network '${data.network.name}' created (${data.network.networkId})`);
                void loadAll(); // vanilla did not await it — the modal closes while the list refetches
            }}
        >
            <p>Gets its own id, /24 subnet and a fresh PSK. The PSK is never shown here — devices are added with “+ add device”.</p>
            <Field label="name">
                <input placeholder="name (e.g. home, work-office)" value={name} onChange={(e) => setName(e.target.value)} />
            </Field>
        </ActionCard>
    );
}
