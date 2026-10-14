
using IdNet.Core.Protocol;
namespace IdNet.Core.Coordination;

// ---- Management contracts (plan T0) ---------------------------------------------------
// The seam between the coordination core and its management consumers: web UI/API (tracks B),
// DNS-by-name (track C). CoordinationServer grows into INetworkRegistry/IDeviceDirectory with
// multi-network support (T1); everything else codes against these interfaces only, so tracks can
// build and test NOW using InMemoryNetworkRegistry below. JSON shapes of the REST/SSE surface are
// pinned in knowledge-base/server/web-api-contract.md — change both together or not at all.

/// <summary>One hosted network: stable id + display name + overlay subnet (CIDR, e.g. "100.64.1.0/24").
/// Single-network deployments map onto the implicit network with <see cref="DefaultNetworkId"/>.</summary>
public sealed record NetworkInfo(string NetworkId, string Name, string Subnet)
{
    /// <summary>Id of the implicit base network: single-network deployments live on it, and the built-in exit node
    /// (serve --exit-node) registers into it. Never deletable.</summary>
    public const string DefaultNetworkId = "default";

    /// <summary>DNS-safe label check: lowercase a-z / 0-9 / '-', starts and ends alphanumeric, length 1..32.
    /// Network ids double as DNS labels (<c>&lt;device&gt;.&lt;networkId&gt;.idnet</c>), so they must satisfy RFC 1035
    /// rules — enforced here once instead of in every consumer (T1 generates, T6 parses).</summary>
    public static bool IsSafeLabel(string s)
    {
        if (s is null || s.Length is < 1 or > 32)
        {
            return false;
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool alnum = c is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!alnum && !(c == '-' && i > 0 && i < s.Length - 1))
            {
                return false; // hyphen only in the middle
            }
        }
        return true;
    }
}

/// <summary>A mesh member as the management plane sees it — display/status projection of a server-side Member.
/// NOT a wire message: nodes never see this shape.</summary>
public sealed record DeviceStatus(
    string NodeIdHex,           // 16-byte fingerprint, hex (stable device identity)
    string Name,                // the device's effective DNS name in its network: the sanitized registration name,
                                // with a short node-id suffix when a collision needed disambiguation — exactly what
                                // <c>&lt;name&gt;.&lt;networkId&gt;.idnet</c> resolves (and what the UI shows)
    string OverlayIp,
    bool Online,                // control heartbeat seen within the presence timeout — implementations decide freshness
    DateTime LastSeenUtc,       // last control frame received; basis for both Online and a "last seen" column
    string? PublicEndpoint,     // observed public UDP endpoint "ip:port"; null until learned via whoami/relay
    bool Gateway = false,       // advertises internet exit (full-tunnel) service
    string ClientVersion = "",  // build stamp reported at registration; "" when an old client omitted it
    string Transport = "udp")   // data-plane path the server delivers this member's frames over: "tcp" while a data-link is bound, else "udp" (plan tcp-data-transport)
{ }

/// <summary>Presence transition pushed to management subscribers (bridged onto the SSE stream). Joined=true — member
/// admitted/online; false — evicted or disconnected. The label fields are best-effort for toast notifications: a
/// consumer that needs current truth refetches devices on every event.</summary>
public sealed record DeviceEvent(bool Joined, string NetworkId, string NodeIdHex, string Name, string? OverlayIp);

/// <summary>Runtime read view of hosted networks and their members — the single source of truth for GET endpoints.
/// Implemented by CoordinationServer (T1) and InMemoryNetworkRegistry (tests/dev). Implementations must be safe to
/// call from any thread while registration runs.</summary>
public interface INetworkRegistry
{
    /// <summary>All configured networks, including currently empty ones (a network with zero members still exists).</summary>
    IReadOnlyList<NetworkInfo> GetNetworks();

    NetworkInfo? FindNetwork(string networkId); // null = unknown id; callers map it to 404 before listing devices

    /// <summary>Members of one network, online and offline alike (Online flag distinguishes). Empty list for an
    /// unknown network — check FindNetwork first if the distinction matters.</summary>
    IReadOnlyList<DeviceStatus> GetDevices(string networkId);

    /// <summary>Raised on join/leave after the registry already reflects the change. Handlers must not throw back
    /// into registration; fire-and-forget semantics like CoordinationServer.PresenceChanged today.</summary>
    event Action<DeviceEvent>? PresenceChanged;
}

/// <summary>Write side of network configuration (backed by networks.json in T2). Network PSKs never surface as return
/// values — they leave only inside a generated ClientConfig, which callers must treat as sensitive material.</summary>
public interface INetworkAdmin
{
    /// <summary>Create a network: id and subnet are allocated server-side (id derived from the name slug), PSK is
    /// freshly random. Throws ArgumentException on an invalid/duplicate result or bad name.</summary>
    NetworkInfo Create(string name);

    /// <summary>Rename only — changing Subnet of a live network would invalidate leases/allocations, so it stays out
    /// of the API (delete + recreate instead). Throws on unknown id; returns the updated info.</summary>
    NetworkInfo Rename(string networkId, string newName);

    /// <summary>Forget a network's configuration. False when unknown or when refusing to delete
    /// <see cref="NetworkInfo.DefaultNetworkId"/>. Live members of a deleted network are disconnected by T1 wiring.</summary>
    bool Delete(string networkId);
}

public interface ITrafficRegistry
{
    IReadOnlyDictionary<string, ExitTrafficStats> GetExitTrafficForClient(string networkId, string nodeIdHex);
}

/// <summary>Runtime broadcast of DNS policy changes to a network's members (plan server-controlled-dns): the web
/// layer pushes it after saving new settings so members pick up the endpoint without waiting for re-registration.
/// Implemented by CoordinationServer; null in tests that don't wire a live broadcaster.</summary>
public interface IDnsPolicyBroadcaster
{
    /// <summary>Push one DNS policy to every connected member of <paramref name="networkId"/> (null = no mesh DNS).
    /// No-op for an unknown network.</summary>
    void SendDnsPolicy(string networkId, DnsEndpoint? endpoint);
}

/// <summary>A configured client (device) as the management plane sees it — the clients.json row WITHOUT the node
/// key's private half (the per-client secret, which only ever appears in the one-time CreateClient config). Live
/// presence is NOT part of this record — it is merged from <see cref="INetworkRegistry"/> into
/// <see cref="ClientStatus"/> by the web layer. NOT a wire message.</summary>
public sealed record ClientRecord(
    string ClientId,        // stable id allocated at creation ("c-" + 6 random hex); the revocation target
    string Name,            // DNS-safe label, unique among ACTIVE clients of the network — the <c>&lt;name&gt;.&lt;network&gt;.idnet</c> label
    string NetworkId,       // the network this client belongs to
    string NodeIdHex,       // 16-byte fingerprint of the client's (server-generated) pubkey; joins presence lookups
    DateTime CreatedAtUtc,
    bool Revoked)           // revoked clients can no longer connect but stay in the list (audit trail)
{ }

/// <summary>A configured client merged with its live presence — the web UI's clients-table row (GET /clients).
/// Built from <see cref="ClientRecord"/> (configuration) + <see cref="INetworkRegistry.GetDevices"/> (live); the
/// record's identity fields win, presence fields are null/false when the client is not currently registered.</summary>
public sealed record ClientStatus(
    string ClientId,
    string Name,
    string NetworkId,
    bool Online,            // a live control registration exists for this client's node id
    string? OverlayIp,      // its current overlay address; null while offline (the lease may already be reused)
    DateTime? LastSeenUtc,  // last control frame of the live session; null while offline
    DateTime CreatedAtUtc,
    bool Revoked,
    string ClientVersion = "", // build stamp of the live session; "" while offline
    bool Gateway = false,     // the live session advertises internet exit (an exit node in the mesh)
    IReadOnlyDictionary<string, ExitTrafficStats>? ExitTraffic = null, // per-exit-node traffic: key=exitNodeIdHex
    string? Transport = null) // data-plane path of the live session: "udp" | "tcp"; null while offline (plan tcp-data-transport)
{ }

public sealed record ExitTrafficStats(long TxBytes, long RxBytes);

/// <summary>Write side of client (device) configuration — the web UI's "Add device" / "Revoke", backed by
/// clients.json (plan SPLIT T1, revised). There is no per-client secret: a client's identity is its node key (a
/// server-generated X25519 pair) and its authorization is the shared network PSK. Like <see cref="INetworkAdmin"/>,
/// secrets never surface as return values EXCEPT inside the one-time ClientConfig of CreateClient — that config is
/// credential material (it carries the client's private node key) and must be delivered over a private channel,
/// never logged.</summary>
public interface IClientAdmin
{
    /// <summary>"Add device": generates the client's X25519 node keypair (its per-client identity), stores the record,
    /// and returns the ready <see cref="ClientConfig"/> (stamped with the network's shared PSK) — the ONLY moment the
    /// private key leaves the server. <paramref name="serverHost"/> = the address clients dial (required — the web
    /// layer passes its request Host). The config carries NO DNS settings (plan server-controlled-dns): the server
    /// delivers the DNS endpoint at registration instead. Throws ArgumentException on an invalid name or a name
    /// already held by an ACTIVE client of the network (a revoked holder's name may be reused), KeyNotFoundException
    /// on an unknown network.</summary>
    ClientConfig CreateClient(string networkId, string name, bool stealth, string serverHost);

    /// <summary>Configured clients of one network in creation order, secrets stripped. Empty list for an unknown
    /// network — callers map 404 via INetworkRegistry.FindNetwork before listing.</summary>
    IReadOnlyList<ClientRecord> GetClients(string networkId);

    /// <summary>Revoke a client: its config stops working — the server refuses its (re)registration and evicts the
    /// live session (server-side wiring on the store's ClientRevoked event closes the socket). Idempotent: revoking
    /// an already-revoked record succeeds. False when the (network, clientId) pair is unknown.</summary>
    bool RevokeClient(string networkId, string clientId);
}

/// <summary>Name → overlay IP lookup backing DNS-by-name (T6): resolves <c>&lt;device&gt;.&lt;networkId&gt;.idnet</c>.
/// Lookups are case-insensitive on the device name and match the normalized form (see DnsServer.NormalizeName):
/// "ALICE.PC" finds "alice-pc". Collisions are disambiguated at registration (the later joiner gets a short node-id
/// suffix on its name), so a name always resolves to a single member. Only currently registered members resolve — an
/// offline member is NXDOMAIN, never a stale answer, because its IP lease may already be handed to someone else.</summary>
public interface IDeviceDirectory
{
    bool TryResolve(string networkId, string deviceName, out string? overlayIp);
}

/// <summary>In-memory INetworkRegistry + IDeviceDirectory for tests and web/DNS development — the executable
/// semantics of these contracts (T4/T6 build against it before T1 lands). One lock guards everything: management
/// traffic is tiny, contending with it is not a real concern. Device names are assumed unique per network by
/// construction (the server enforces that at registration); resolution picks any match deterministically-by-insertion.</summary>
public sealed class InMemoryNetworkRegistry : INetworkRegistry, IDeviceDirectory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, NetworkInfo> _networks = new();
    // networkId -> nodeIdHex -> status; insertion-ordered device list per network so name resolution is stable.
    private readonly Dictionary<string, List<DeviceStatus>> _devices = new();

    public event Action<DeviceEvent>? PresenceChanged;

    // ---- INetworkRegistry ----------------------------------------------------------------

    public IReadOnlyList<NetworkInfo> GetNetworks()
    {
        lock (_gate)
        {
            return [.. _networks.Values];
        }
    }

    public NetworkInfo? FindNetwork(string networkId)
    {
        lock (_gate)
        {
            return _networks.TryGetValue(networkId, out var n) ? n : null;
        }
    }

    public IReadOnlyList<DeviceStatus> GetDevices(string networkId)
    {
        lock (_gate)
        {
            return _devices.TryGetValue(networkId, out var list) ? [.. list] : [];
        }
    }

    // ---- test/dev mutators -----------------------------------------------------------------

    /// <summary>Register a configured network. Throws on an unsafe id (labels double as DNS labels) or duplicate.</summary>
    public void AddNetwork(NetworkInfo info)
    {
        if (!NetworkInfo.IsSafeLabel(info.NetworkId))
        {
            throw new ArgumentException($"network id '{info.NetworkId}' is not a safe label");
        }

        lock (_gate)
        {
            if (!_networks.TryAdd(info.NetworkId, info))
            {
                throw new ArgumentException($"network '{info.NetworkId}' already exists");
            }

            _devices[info.NetworkId] = [];
        }
    }

    public bool RemoveNetwork(string networkId)
    {
        lock (_gate)
        {
            return _networks.Remove(networkId) && _devices.Remove(networkId);
        }
    }

    /// <summary>Add or refresh a member. Fires Joined=true only on first appearance (mirrors the server's rule:
    /// reconnects are not new joins). Returns true when the device is new.</summary>
    public bool UpsertDevice(string networkId, DeviceStatus device)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(networkId, out var list))
            {
                throw new InvalidOperationException($"unknown network '{networkId}'");
            }

            int at = list.FindIndex(d => d.NodeIdHex == device.NodeIdHex);
            bool isNew = at < 0;
            if (isNew)
            {
                list.Add(device);
            }
            else
            {
                list[at] = device; // refresh in place keeps resolution order stable across updates
            }

            if (!isNew)
            {
                return false;
            }
        }
        PresenceChanged?.Invoke(new DeviceEvent(true, networkId, device.NodeIdHex, device.Name, device.OverlayIp)); // outside the lock: handlers may call back into us
        return true;
    }

    /// <summary>Evict a member (disconnect/presence timeout). Fires Joined=false with its last known labels.
    /// False when the device was not present — double-removal must not emit a second event.</summary>
    public bool RemoveDevice(string networkId, string nodeIdHex)
    {
        DeviceStatus? last = null;
        lock (_gate)
        {
            if (!_devices.TryGetValue(networkId, out var list))
            {
                return false;
            }

            int at = list.FindIndex(d => d.NodeIdHex == nodeIdHex);
            if (at < 0)
            {
                return false;
            }

            last = list[at]; list.RemoveAt(at);
        }
        PresenceChanged?.Invoke(new DeviceEvent(false, networkId, nodeIdHex, last!.Name, last.OverlayIp)); // outside the lock — same re-entrancy rule
        return true;
    }

    // ---- IDeviceDirectory -------------------------------------------------------------------

    public bool TryResolve(string networkId, string deviceName, out string? overlayIp)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(networkId, out var list))
            {
                foreach (var d in list)
                {
                    if (string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        overlayIp = d.OverlayIp; return true; // only registered members resolve: offline == NXDOMAIN by construction
                    }
                }
            }
        }

        overlayIp = null; return false;
    }
}
