# Core bundle

| Concept | Type | One-liner |
| --- | --- | --- |
| [System-DNS redirection (IDNETDNS)](/knowledge/core/dns-redirect.md) | Component | Named iptables nat chain redirecting the host's DNS to the local resolver, with mark + overlay loop avoidance |
| [macOS system-DNS redirection (pf)](/knowledge/core/pf-dns-redirect.md) | Component | One pf rdr rule in a managed /etc/pf.conf block; loop avoidance by sender (dedicated 127.0.0.2 forward source), stub-resolver hosts only |
| [Windows adapter-DNS override](/knowledge/core/win-dns-override.md) | Component | Default-route adapter's DNS list pointed at this host via one iphlpapi call; exact snapshot/restore + state-file crash recovery, no kernel mode |
| [macOS exit-node NAT (pf)](/knowledge/core/pf-nat.md) | Component | Marker block in /etc/pf.conf: NATs the overlay space out the WAN + passes its flows — the pf twin of Linux' MASQUERADE |
