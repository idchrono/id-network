# Client bundle

| Concept | Type | One-liner |
| --- | --- | --- |
| [Exit-node domain routing](/knowledge/client/exit-node-domain-routing.md) | Domain | Per-domain regex rules + default steer full-tunnel egress across gateways; hot-reloaded, Linux-only DNS observation in v1 |
| [Routing settings store (routing.json)](/knowledge/client/routing-settings.md) | Config | Machine-local routing file: LAN-bypass subnets + exit-node block, watcher-hot-reloaded into live sessions |
