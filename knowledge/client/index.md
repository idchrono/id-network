# Client bundle

| Concept | Type | One-liner |
| --- | --- | --- |
| [Exit-node domain routing](/knowledge/client/exit-node-domain-routing.md) | Domain | Per-domain regex rules + default steer full-tunnel egress across gateways; hot-reloaded, DNS observation on all three desktop platforms |
| [Domain capture mode (observe-only)](/knowledge/client/domain-capture-mode.md) | Domain | Observe DNS with zero exit rules, record every resolved domain per session, bulk-create rules from what was captured — no routing opinion while capturing |
| [Local exit node (direct internet)](/knowledge/client/local-exit-node.md) | Domain | "local" as a first-class exit choice — per-destination kernel routing sends matching domains out this machine's own internet instead of the mesh |
| [Routing settings store (routing.json)](/knowledge/client/routing-settings.md) | Config | Machine-local routing file: LAN-bypass subnets + exit-node block, watcher-hot-reloaded into live sessions |
