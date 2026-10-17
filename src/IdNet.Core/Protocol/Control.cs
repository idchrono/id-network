using System.Buffers.Binary;
using System.Text.Json;
using IdNet.Core.Crypto;
using System.Text.Json.Serialization;

namespace IdNet.Core.Protocol;

using Crypto = IdNet.Core.Crypto.Crypto; // the class — from within IdNet.Core.* a bare `Crypto` would bind to namespace IdNet.Core.Crypto (enclosing-namespace lookup) instead

/// <summary>Control-plane messages between a node and the coordination server over TCP. Framing on the
/// wire is [4-byte big-endian length][UTF-8 JSON]. Kept intentionally small — heavy lifting (data, relay)
/// happens on UDP.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(Register), "register")]
[JsonDerivedType(typeof(Registered), "registered")]
[JsonDerivedType(typeof(PeerJoined), "peer-joined")]
[JsonDerivedType(typeof(PeerLeft), "peer-left")]
[JsonDerivedType(typeof(PunchRequest), "punch-req")]
[JsonDerivedType(typeof(PunchHint), "punch-hint")]
[JsonDerivedType(typeof(ControlPing), "ping")]
[JsonDerivedType(typeof(ControlPong), "pong")]
[JsonDerivedType(typeof(RegisterRejected), "rejected")]
[JsonDerivedType(typeof(DnsPolicy), "dns-policy")]
[JsonDerivedType(typeof(SelectGateway), "select-gateway")]
[JsonDerivedType(typeof(DataLinkHello), "data-link")]
[JsonDerivedType(typeof(DataLinkAccepted), "data-link-ok")]
[JsonDerivedType(typeof(UpdateNotify), "update-notify")]
public abstract record ControlMessage;

/// <summary>Node -> server, as the FIRST frame of a second TCP connection (plan tcp-data-transport): turn this
/// connection into a data-link carrying mesh datagrams for the already-registered node <see cref="NodeIdHex"/>.
/// <see cref="Token"/> is the <see cref="Registered.DataToken"/> handed out on that node's control channel — it
/// binds the data-link to the authenticated registration. After <see cref="DataLinkAccepted"/> both directions
/// switch to <see cref="DataLinkFraming"/>.</summary>
public sealed record DataLinkHello : ControlMessage
{
    public required string NodeIdHex { get; init; }
    public required string Token { get; init; }
}

/// <summary>Server -> node: the <see cref="DataLinkHello"/> was accepted; the next bytes in both directions are
/// <see cref="DataLinkFraming"/> frames.</summary>
public sealed record DataLinkAccepted : ControlMessage;

/// <summary>One DNS endpoint the server tells clients to point their DNS at (plan server-controlled-dns): the
/// built-in gateway's mesh-routable overlay IP plus the server's DNS listener port. Clients never configure
/// resolvers themselves — the server is the single DNS authority for the mesh.</summary>
public sealed record DnsEndpoint(string Ip, int Port);

/// <summary>Node -> server: control-channel liveness probe. Intermediate NATs drop idle TCP flows in ~30-60 s,
/// which silently evicted quiet members (server saw the close and broadcast PeerLeft). One-way traffic already
/// refreshes conntrack state both ways via ACK replies; the Pong reply additionally lets the node detect a
/// half-open link (blackholed NAT) that never errors on its own.</summary>
public sealed record ControlPing : ControlMessage;

/// <summary>Server -> node: reply to a <see cref="ControlPing"/>. Receipt refreshes the node's liveness clock.</summary>
public sealed record ControlPong : ControlMessage;

/// <summary>Server -> node: registration refused (wrong PSK / bad membership MAC). The server closes the control
/// connection right after this frame — without it a rejected client waits forever for a Registered reply.</summary>
public sealed record RegisterRejected : ControlMessage { public required string Reason { get; init; } }

/// <summary>Server -> node: a new member joined the mesh (incremental directory update).</summary>
public sealed record PeerJoined : ControlMessage { public required PeerEntry Peer { get; init; } }

/// <summary>Server -> node: a member left and its overlay IP is now free.</summary>
public sealed record PeerLeft : ControlMessage { public required string NodeIdHex { get; init; } }

/// <summary>Node -> server: join the mesh. Proves membership with an HMAC over the registration body.</summary>
public sealed record Register : ControlMessage
{
    public required string NodeIdHex { get; init; }     // 16-byte fingerprint, hex
    public required string PubKeyHex { get; init; }      // X25519 static public key
    public required string Hostname { get; init; }
    public bool Gateway { get; init; }                   // this node offers internet exit (full-tunnel) service
    public bool Dns { get; init; }                       // this gateway serves mesh DNS on its overlay IP, forwarding foreign names over DoH (plan gateway-doh-dns); old clients omit → false
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LanSubnets { get; init; }       // physical LAN CIDRs reachable through this exit node (plan exit-node-lan-access) — sent only while the Gateway role is active, sanitized server-side; old clients omit → null. NOT part of the membership MAC: an unverified claim at the same trust level as the Gateway flag
    public string? ClientVersion { get; init; }          // app build stamp for server-side diagnostics; old clients omit it
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Network { get; init; }                // target network id — REQUIRED: a register without it is a legacy client and is refused
    public required string AuthMac { get; init; }        // HMAC-SHA256(psk, canonical) hex — see Membership
}

/// <summary>Server -> node (inside Registered): client artifacts published on the server's public download endpoint
/// (plan client-auto-update). The per-platform SHA-256 map travels over this authenticated channel while the files
/// themselves are fetched unauthenticated from BaseUrl — a MITM can swap files but cannot forge the hashes, so any
/// tamper is caught by the client's hash check. All platforms are included (a few hundred bytes) so no Register change
/// is needed; old clients ignore unknown fields.</summary>
public sealed record UpdateAnnouncement
{
    public required string Version { get; init; }                    // release stamp of the published artifacts (YYYY.MM.DD.HHMMSS, lexicographically sortable)
    public required string BaseUrl { get; init; }                    // root of the server's public /downloads endpoint (e.g. "http://<ip>:8789/downloads/")
    public required Dictionary<string, string> Artifacts { get; init; }  // platform ("linux-x64" | "linux-arm64" | "osx-arm64" | "win-x64", android later) -> SHA-256 hex of the artifact file
}

/// <summary>Server -> node: your assigned overlay IP plus the current peer directory.</summary>
public sealed record Registered : ControlMessage
{
    public required string AssignedIp { get; init; }
    public required List<PeerEntry> Peers { get; init; }
    public string? ServerVersion { get; init; }          // server build stamp so clients can log/report it
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subnet { get; init; }                 // overlay subnet CIDR of the joined network (e.g. "100.65.2.0/24"); old clients ignore it and assume 100.64.0.0/16
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DnsEndpoint? Dns { get; init; }               // the DNS endpoint to use for this network (plan server-controlled-dns); null = the server serves none (no exit node / DNS disabled) — old servers omit the field
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpdateAnnouncement? Update { get; init; }     // published client artifacts for self-update (plan client-auto-update): omitted when the server has no published artifacts or downloads are disabled — old clients ignore unknown fields. Integrity: hashes travel over this authenticated channel, files come from the unauthenticated BaseUrl
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataToken { get; init; }              // plan tcp-data-transport: hex of 32 random bytes, fresh per registration; presence = the server accepts TCP data-links (DataLinkHello). Old servers omit it (→ client stays on UDP); old clients ignore it
}

/// <summary>Server -> node: the DNS endpoint for this network changed at runtime (plan server-controlled-dns) —
/// the web UI saved new DNS settings, DNS was switched on/off, or the gateway re-registered with a new overlay
/// IP. <see cref="Dns"/> null = the server no longer serves DNS here (the client drops its redirection).</summary>
public sealed record DnsPolicy : ControlMessage
{
    public DnsEndpoint? Dns { get; init; }
}

/// <summary>Server -> node: the client-artifact announcement changed while the session was live (plan update-push-on-publish) —
/// a release was published, the latest was deleted (fallback to an older one), or the public address moved (restamped BaseUrl).
/// Mirrors <see cref="Registered.Update"/>: null = the server publishes no artifacts (downloads switched off) — the client clears its offer.</summary>
public sealed record UpdateNotify : ControlMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpdateAnnouncement? Announcement { get; init; }     // omitted on the wire when null, so an old reader never even sees the property — same convention as Registered.Update
}

/// <summary>Client -> server: the client selected a preferred exit-node gateway. The server uses this to push
/// per-client DNS policy updates pointing at the chosen gateway's overlay IP. Null nodeIdHex clears the preference.</summary>
public sealed record SelectGateway : ControlMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeIdHex { get; init; }
}

/// <summary>A single mesh member as seen in the directory (server broadcasts these on join/leave/update).</summary>
public sealed record PeerEntry
{
    public required string NodeIdHex { get; init; }
    public required string PubKeyHex { get; init; }
    public required string OverlayIp { get; init; }
    public string Hostname { get; init; } = "";            // device name reported at registration (display label)
    public bool Gateway { get; init; }                     // advertises itself as an internet exit node for full-tunnel clients
    public bool Dns { get; init; }                         // serves mesh DNS on its overlay IP with DoH egress (plan gateway-doh-dns); old peers omit → false
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LanSubnets { get; init; }         // physical LAN CIDRs this exit node can reach (plan exit-node-lan-access) — sanitized server-side, omitted when empty/absent so old peers keep their exact wire shape
    public string? ClientVersion { get; init; }            // app build stamp reported at registration (display/diagnostics)
    public List<string> Endpoints { get; init; } = new();  // "ip:port" candidates (public + punched)
}

/// <summary>In-process view-model for a presence transition, delivered by the server's and agent's events. NOT a wire message.</summary>
/// <param name="Name">Device hostname if known, else empty — callers fall back to a short node id for display.</param>
public sealed record MeshPresence(string NodeIdHex, string Name, string? OverlayIp, bool Joined, string Version = "", string NetworkId = "");

/// <summary>In-process view-model describing one peer in the local directory (for listing connected devices). NOT a wire message.
/// The last four fields are display-only liveness/identity extras for the peer panels: <see cref="LastSeenUtc"/> is when we last
/// authenticated traffic from this peer, <see cref="Online"/> whether it has a live session or was seen recently (plan mesh-inter-device-access),
/// <see cref="DnsName"/> the name it answers under (<c>&lt;device&gt;&lt;network&gt;.idnet</c>), and <see cref="LanSubnets"/> the physical LAN CIDRs its
/// exit node advertises reaching (plan exit-node-lan-access) — empty for non-gateways.</summary>
public sealed record MeshPeer(string NodeIdHex, string Name, string? OverlayIp, bool Gateway = false, string Version = "", DateTime? LastSeenUtc = null, bool Online = true, string? DnsName = null, IReadOnlyList<string>? LanSubnets = null); // nullable (no constant default is allowed for a collection): consumers treat null as "none advertised"

/// <summary>A control frame whose message type this build does not know (a NEWER peer). Produced by
/// <see cref="ControlFraming.ReadAsync"/> instead of throwing — skipped by both ends, so protocol evolution
/// (new message types) never breaks a mixed-version mesh. Never serialized: it has no wire discriminator.</summary>
public sealed record ControlUnknown(string Type) : ControlMessage;

/// <summary>In-process view of a refused control connection (bad MAC or malformed frame), delivered by the server's event. NOT a wire message.</summary>
public sealed record RegistrationRefused(string RemoteAddress, string NodeIdHex, string Hostname, string Reason, string NetworkId = "");

/// <summary>Node -> server: please tell peer X I want to reach it (kick off hole punching).</summary>
public sealed record PunchRequest : ControlMessage
{
    public required string ToNodeIdHex { get; init; }
}

/// <summary>Server -> node: peer Y wants a direct path with you — try these endpoints.</summary>
public sealed record PunchHint : ControlMessage
{
    public required string FromNodeIdHex { get; init; }
    public List<string> Endpoints { get; init; } = new();
}

/// <summary>Membership gate: the network PSK is a shared secret that authorises joining. A node proves it by
/// MAC-ing its registration (network id + node id + pubkey) with the PSK, so only key-holders can enter, each
/// join is bound to a specific identity, and a PSK stolen from one network cannot forge a join into another.</summary>
public static class Membership
{
    /// <summary>Raw HMAC-SHA256 over the canonical registration identity, network-bound: the network id is mixed
    /// into the MAC input so a PSK reused across networks cannot cross them. Callers hex-encode for the wire.</summary>
    public static byte[] ComputeMacForNetwork(byte[] psk, string networkId, string nodeIdHex, string pubKeyHex) =>
        Crypto.HmacSha256(psk, System.Text.Encoding.UTF8.GetBytes($"{networkId}|{nodeIdHex}|{pubKeyHex}"));

    /// <summary>Constant-time verification of a registration MAC (provided as raw bytes).</summary>
    public static bool VerifyMacForNetwork(byte[] psk, string networkId, string nodeIdHex, string pubKeyHex, byte[] provided) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ComputeMacForNetwork(psk, networkId, nodeIdHex, pubKeyHex), provided);
}

/// <summary>Length-prefixed JSON framing shared by the TCP control channel (server and node).</summary>
public static class ControlFraming
{
    public static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static async Task WriteAsync(Stream s, ControlMessage msg, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        var frame = new byte[4 + json.Length]; // one single write: StealthStream treats each call as exactly one frame to seal
        BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        await s.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public static async Task<ControlMessage?> ReadAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadFull(s, header, 0, 4, ct).ConfigureAwait(false))
        {
            return null; // clean EOF
        }

        int len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len is <= 0 or > 1 << 20)
        {
            throw new InvalidDataException($"bad control frame length {len}");
        }

        var buf = new byte[len];
        if (!await ReadFull(s, buf, 0, len, ct).ConfigureAwait(false))
        {
            return null;
        }
        // Protocol evolution: a newer peer may send a message type this build predates. Unknown discriminators are
        // skipped (ControlUnknown) instead of throwing — an unknown type must not kill the control link, or a
        // mixed-version mesh would loop into reconnects every time the newer side broadcasts something new.
        if (!TryGetKnownType(buf, out var type))
        {
            return new ControlUnknown(type);
        }

        return JsonSerializer.Deserialize<ControlMessage>(buf, Json);
    }

    private static readonly HashSet<string> KnownTypes = new()
    {
        "register", "registered", "peer-joined", "peer-left", "punch-req", "punch-hint",
        "ping", "pong", "rejected", "dns-policy", "select-gateway", "data-link", "data-link-ok", "update-notify",
    };

    private static bool TryGetKnownType(ReadOnlySpan<byte> json, out string type)
    {
        type = "";
        try
        {
            if (JsonSerializer.Deserialize<JsonElement>(json) is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { } name)
            {
                type = name;
                return KnownTypes.Contains(name);
            }
        }
        catch (JsonException) { /* malformed frame: surface as unknown, never fatal */ }
        return false;
    }

    private static async Task<bool> ReadFull(Stream s, byte[] dst, int off, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            int n = await s.ReadAsync(dst.AsMemory(off, count), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false; // EOF before a full frame -> peer disconnected mid-message
            }

            off += n; count -= n;
        }
        return true;
    }
}
