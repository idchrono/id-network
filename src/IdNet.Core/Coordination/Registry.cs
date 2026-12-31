
using IdNet.Core.Protocol;
namespace IdNet.Core.Coordination;

// ---- Management contracts ------------------------------------------------------------------
// The seam between the coordination core and its management consumers: web UI/API and DNS-by-name.
// CoordinationServer implements INetworkRegistry/IDeviceDirectory; everything else codes against these
// interfaces only. JSON shapes of the REST/SSE surface are pinned in
// knowledge-base/server/web-api-contract.md — change both together or not at all.

/// <summary>One hosted network: stable id + display name + overlay subnet (CIDR, e.g. "100.64.0.0/16").
/// The server hosts exactly one — the implicit network with <see cref="DefaultNetworkId"/>; the record and its
/// DNS label rules stay because device names double as DNS labels.</summary>
public sealed record NetworkInfo(string NetworkId, string Name, string Subnet)
{
    /// <summary>Id of the only hosted network: every deployment is single-network, and the built-in exit node
    /// registers into it. Never deletable.</summary>
    public const string DefaultNetworkId = "default";

    /// <summary>DNS-safe label check: lowercase a-z / 0-9 / '-', starts and ends alphanumeric, length 1..32.
    /// Device names double as DNS labels (<c><device>.<networkId>.idnet</c>), so they must satisfy RFC 1035
    /// rules — enforced here once instead of in every consumer.</summary>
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
    string Name,                // the device's effective DNS name: the sanitized registration name,
                                // with a short node-id suffix when a collision needed disambiguation — exactly what
                                // <c><name>.<networkId>.idnet</c> resolves (and what the UI shows)
    string OverlayIp,
    bool Online,                // control heartbeat seen within the presence timeout — implementations decide freshness
    DateTime LastSeenUtc,       // last control frame received; basis for both Online and a "last seen" column
    bool Gateway = false,       // advertises internet exit (full-tunnel) service — the EFFECTIVE role (claim && approval, plan #213)
    bool GatewayClaimed = false, // the raw registration claim beside the effective flag: an unapproved claim shows here (plan #213)
    string ClientVersion = "",  // build stamp reported at registration
    string Transport = "udp",   // data-plane path the server delivers this member's frames over: "tcp" while a data-link is bound, else "udp" (plan tcp-data-transport)
    string? OverlayIpv6 = null  // spec #639: the member's /128 overlay IPv6 inside the network's UULA /48 — null while the network is v4-only or the member never registered one
)
{ }

/// <summary>Presence transition pushed to management subscribers (bridged onto the SSE stream). Joined=true — member
/// admitted/online; false — evicted or disconnected. The label fields are best-effort for toast notifications: a
/// consumer that needs current truth refetches devices on every event.</summary>
public sealed record DeviceEvent(bool Joined, string NodeIdHex, string Name, string? OverlayIp);

/// <summary>Runtime read view of the hosted network's members — the single source of truth for GET endpoints.
/// Implemented by CoordinationServer and InMemoryNetworkRegistry (tests/dev). Implementations must be safe to
/// call from any thread while registration runs.</summary>
public interface INetworkRegistry
{
    /// <summary>Members of the hosted network, online and offline alike (the Online flag distinguishes).</summary>
    IReadOnlyList<DeviceStatus> GetDevices();

    /// <summary>Raised on join/leave after the registry already reflects the change. Handlers must not throw back
    /// into registration; fire-and-forget semantics like CoordinationServer.PresenceChanged today.</summary>
    event Action<DeviceEvent>? PresenceChanged;
}

public interface ITrafficRegistry
{
    IReadOnlyDictionary<string, ExitTrafficStats> GetExitTrafficForClient(string nodeIdHex);
}

/// <summary>A configured client (device) as the management plane sees it — the clients.json row WITHOUT the node
/// key's private half (the per-client secret, which only ever appears in the one-time CreateClient config). Live
/// presence is NOT part of this record — it is merged from <see cref="INetworkRegistry"/> into
/// <see cref="ClientStatus"/> by the web layer. NOT a wire message.</summary>
public sealed record ClientRecord(
    string ClientId,        // stable id allocated at creation ("c-" + 6 random hex); the revocation target
    string Name,            // DNS-safe label, unique among ACTIVE clients — the <c><name>.<networkId>.idnet</c> label
    string NodeIdHex,       // 16-byte fingerprint of the client's (server-generated) pubkey; joins presence lookups
    DateTime CreatedAtUtc,
    bool Revoked,           // revoked clients can no longer connect but stay in the list (audit trail)
    bool EverConnected = false, // the identity has been used at least once (a registration persisted an overlay IP) — #197
    bool ApprovedGateway = false) // the server-APPROVED gateway role of the device record (plan server-admission-hardening #213)
{ }

/// <summary>A configured client merged with its live presence — the web UI's clients-table row (GET /clients).
/// Built from <see cref="ClientRecord"/> (configuration) + <see cref="INetworkRegistry.GetDevices"/> (live); the
/// record's identity fields win, presence fields are null/false when the client is not currently registered.</summary>
public sealed record ClientStatus(
    string ClientId,
    string Name,
    bool Online,            // a live control registration exists for this client's node id
    string? OverlayIp,      // its current overlay address; null while offline (the lease may already be reused)
    DateTime? LastSeenUtc,  // last control frame of the live session; null while offline
    DateTime CreatedAtUtc,
    bool Revoked,
    string ClientVersion = "", // build stamp of the live session; "" while offline
    bool Gateway = false,     // the live session advertises internet exit (an exit node in the mesh)
    IReadOnlyDictionary<string, ExitTrafficStats>? ExitTraffic = null, // per-exit-node traffic: key=exitNodeIdHex
    string? Transport = null, // data-plane path of the live session: "udp" | "tcp"; null while offline (plan tcp-data-transport)
    string? NodeIdHex = null, // the record's node key fingerprint — the id identity rotation (#197) keys on
    bool EverConnected = false, // the record's identity has been used at least once (joined before) — #197's destructive row gate
    bool ApprovedGateway = false, // the record's server-approved gateway flag (plan #213) — the UI toggle and the effective role's approval half
    bool GatewayClaimed = false, // the live session's raw gateway CLAIM beside the effective flag: true + Gateway false = waiting for approval (plan #213, display-only)
    string? OverlayIpv6 = null) // spec #639: the live session's /128 overlay IPv6 beside OverlayIp; null while offline or v4-only
{ }

public sealed record ExitTrafficStats(long TxBytes, long RxBytes);

/// <summary>Write side of client (device) configuration — the web UI's "Add device" / "Revoke", backed by
/// clients.json (plan SPLIT T1, revised). There is no per-client secret: a client's identity is its node key (a
/// server-generated X25519 pair), proven by the Noise IK session handshake against the server's static key. Secrets never surface as return
/// values EXCEPT inside the one-time ClientConfig of CreateClient — that config is credential material (it carries
/// the client's private node key) and must be delivered over a private channel, never logged.</summary>
public interface IClientAdmin
{
    /// <summary>"Add device": generates the client's X25519 node keypair (its per-client identity), stores the record,
    /// and returns the ready <see cref="ClientConfig"/> (stamped with the server's static public key) — the ONLY moment the
    /// private key leaves the server. <paramref name="serverHost"/> = the address clients dial (required — the web
    /// layer passes its request Host). The config carries NO DNS settings: clients resolve the mesh themselves.
    /// Throws ArgumentException on an invalid name or a name
    /// already held by an ACTIVE client (a revoked holder's name may be reused).</summary>
    ClientConfig CreateClient(string name, string serverHost);

    /// <summary>Configured clients in creation order, secrets stripped.</summary>
    IReadOnlyList<ClientRecord> GetClients();

    /// <summary>Revoke a client: its config stops working — the server refuses its (re)registration and evicts the
    /// live session (server-side wiring on the store's ClientRevoked event closes the socket). Idempotent: revoking
    /// an already-revoked record succeeds. False when the clientId is unknown.</summary>
    bool RevokeClient(string clientId);

    /// <summary>Rename a client (plan server-ux-mesh-tiles-device-tools #83): control-plane metadata only — the persisted
    /// record's <c>Name</c> (the UI label and the DNS label the NEXT registration projects) changes while the node
    /// keypair/identity, the revocation flag and the live session stay untouched: a live device keeps answering under the
    /// name it registered with until it rejoins. Validates the name exactly like <see cref="CreateClient"/> — throws
    /// <see cref="ArgumentException"/> on an unsafe label or a name already held by another ACTIVE client (the same
    /// message shape), <see cref="KeyNotFoundException"/> for an unknown clientId and <see cref="InvalidOperationException"/>
    /// when the record is revoked. Implementations without a persisted store keep the default: it throws.</summary>
    void RenameClient(string clientId, string name) =>
        throw new NotSupportedException("this client store cannot rename a client");

    /// <summary>Approve or revoke the gateway role of a device record (plan server-admission-hardening #213): control-plane
    /// metadata only — the effective LIVE role is recomputed by the host from this approval AND the session's own gateway
    /// claim. Throws <see cref="KeyNotFoundException"/> for an unknown clientId and <see cref="InvalidOperationException"/>
    /// for a revoked record; setting the value the record holds is a no-op. Stores without persistence keep the default: it throws.</summary>
    void SetApprovedGateway(string clientId, bool approved) =>
        throw new NotSupportedException("this client store cannot change a client's gateway approval");

    /// <summary>Re-issue support (plan server-ux-silent-state-traps #81; extended by #197 to a device that has already
    /// connected): mints a FRESH node keypair in place and returns the ready <see cref="ClientConfig"/> under the SAME
    /// clientId, name, created date and persisted overlay IP, so a lost, spent or replaced config can be regenerated.
    /// Rotating a joined identity is destructive — the previous config stops working and the host evicts its live session
    /// on <see cref="ClientStore.ClientIdentityRotated"/> — so the caller is responsible for the confirmed-replacement
    /// gate; the store cannot distinguish a never-connected record from a joined one. Credential material with the same
    /// one-time rule as <see cref="CreateClient"/>. Throws <see cref="KeyNotFoundException"/> for an unknown clientId and
    /// <see cref="InvalidOperationException"/> when the client was revoked.
    /// Implementations without a persisted store simply keep the default: it throws.</summary>
    ClientConfig RotateClientIdentity(string clientId, string serverHost) =>
        throw new NotSupportedException("this client store cannot rotate a client identity for join-link re-issue");
}

/// <summary>Name → overlay IP lookup backing DNS-by-name: resolves <c><device>.<networkId>.idnet</c>.
/// Lookups are case-insensitive on the device name and match the normalized form (see DnsServer.NormalizeName):
/// "ALICE.PC" finds "alice-pc". Collisions are disambiguated at registration (the later joiner gets a short node-id
/// suffix on its name), so a name always resolves to a single member. Only currently registered members resolve — an
/// offline member is NXDOMAIN, never a stale answer, because its IP lease may already be handed to someone else.
/// <see cref="TryResolveIpv6"/> is the spec #639 twin: the same name against the member's /128 overlay IPv6 — a
/// dual-stack network answers both, a v4-only one answers the AAAA lookup with nothing (the resolver then answers
/// NODATA, never a wrong family).</summary>
public interface IDeviceDirectory
{
    bool TryResolve(string deviceName, out string? overlayIp);

    bool TryResolveIpv6(string deviceName, out string? overlayIpv6);
}

/// <summary>In-memory INetworkRegistry + IDeviceDirectory for tests and web/DNS development — the executable
/// semantics of these contracts. One lock guards everything: management traffic is tiny, contending with it is not
/// a real concern. Device names are assumed unique by construction (the server enforces that at registration);
/// resolution picks any match deterministically-by-insertion.</summary>
public sealed class InMemoryNetworkRegistry : INetworkRegistry, IDeviceDirectory
{
    private readonly object _gate = new();
    // insertion-ordered device list so name resolution is stable
    private readonly List<DeviceStatus> _devices = [];

    public event Action<DeviceEvent>? PresenceChanged;

    // ---- INetworkRegistry ----------------------------------------------------------------

    public IReadOnlyList<DeviceStatus> GetDevices()
    {
        lock (_gate)
        {
            return [.. _devices];
        }
    }

    // ---- test/dev mutators -----------------------------------------------------------------

    /// <summary>Add or refresh a member. Fires Joined=true only on first appearance (mirrors the server's rule:
    /// reconnects are not new joins). Returns true when the device is new.</summary>
    public bool UpsertDevice(DeviceStatus device)
    {
        bool isNew;
        lock (_gate)
        {
            int at = _devices.FindIndex(d => d.NodeIdHex == device.NodeIdHex);
            isNew = at < 0;
            if (isNew)
            {
                _devices.Add(device);
            }
            else
            {
                _devices[at] = device; // refresh in place keeps resolution order stable across updates
            }
        }
        if (isNew)
        {
            PresenceChanged?.Invoke(new DeviceEvent(true, device.NodeIdHex, device.Name, device.OverlayIp)); // outside the lock: handlers may call back into us
        }

        return isNew;
    }

    /// <summary>Evict a member (disconnect/presence timeout). Fires Joined=false with its last known labels.
    /// False when the device was not present — double-removal must not emit a second event.</summary>
    public bool RemoveDevice(string nodeIdHex)
    {
        DeviceStatus? last = null;
        lock (_gate)
        {
            int at = _devices.FindIndex(d => d.NodeIdHex == nodeIdHex);
            if (at < 0)
            {
                return false;
            }

            last = _devices[at]; _devices.RemoveAt(at);
        }
        PresenceChanged?.Invoke(new DeviceEvent(false, nodeIdHex, last!.Name, last.OverlayIp)); // outside the lock — same re-entrancy rule
        return true;
    }

    // ---- IDeviceDirectory -------------------------------------------------------------------

    public bool TryResolve(string deviceName, out string? overlayIp)
    {
        lock (_gate)
        {
            foreach (var d in _devices)
            {
                if (string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    overlayIp = d.OverlayIp; return true; // only registered members resolve: offline == NXDOMAIN by construction
                }
            }
        }

        overlayIp = null; return false;
    }

    public bool TryResolveIpv6(string deviceName, out string? overlayIpv6)
    {
        lock (_gate)
        {
            foreach (var d in _devices)
            {
                if (string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    overlayIpv6 = d.OverlayIpv6; return true; // spec #639: the same member walk — null when the device has no v6 half
                }
            }
        }

        overlayIpv6 = null; return false;
    }
}
