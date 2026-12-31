using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Core.Protocol;

/// <summary>Control-plane messages between a node and the coordination server over TCP. Framing on the
/// wire is [4-byte big-endian length][UTF-8 JSON]. Kept intentionally small — heavy lifting (data, relay)
/// happens on UDP.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(Register), "register")]
[JsonDerivedType(typeof(Registered), "registered")]
[JsonDerivedType(typeof(PeerJoined), "peer-joined")]
[JsonDerivedType(typeof(PeerLeft), "peer-left")]
[JsonDerivedType(typeof(ControlPing), "ping")]
[JsonDerivedType(typeof(ControlPong), "pong")]
[JsonDerivedType(typeof(SelectGateway), "select-gateway")]
[JsonDerivedType(typeof(DataLinkHello), "data-link")]
[JsonDerivedType(typeof(DataLinkAccepted), "data-link-ok")]
[JsonDerivedType(typeof(UpdateNotify), "update-notify")]
[JsonDerivedType(typeof(RekeyInit), "rekey-init")]
[JsonDerivedType(typeof(RekeyOk), "rekey-ok")]
public abstract record ControlMessage;

/// <summary>Client -> server, inside the sealed control session (plan per-client-keys "Rekey"): a fresh Noise IK m1 with the
/// same static keys and a fresh TAI64N stamp (<see cref="ControlSession.BeginRekey"/>). The server answers
/// <see cref="RekeyOk"/> only when the m1's static key is the session's own node key and its stamp is newer than the last one
/// accepted for that node; otherwise it closes the connection. <see cref="M1"/> is base64.</summary>
public sealed record RekeyInit : ControlMessage
{
    public required string M1 { get; init; }
}

/// <summary>Server -> client: the m2 answering a <see cref="RekeyInit"/> (base64). The server switches its tcp send key
/// right after writing this frame; the client switches its tcp keys and its udp / link send keys right after reading it,
/// and keeps the previous udp / link receive keys for a short grace period.</summary>
public sealed record RekeyOk : ControlMessage
{
    public required string M2 { get; init; }
}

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

/// <summary>Node -> server: control-channel liveness probe. Intermediate NATs drop idle TCP flows in ~30-60 s,
/// which silently evicted quiet members (server saw the close and broadcast PeerLeft). One-way traffic already
/// refreshes conntrack state both ways via ACK replies; the Pong reply additionally lets the node detect a
/// half-open link (blackholed NAT) that never errors on its own.</summary>
public sealed record ControlPing : ControlMessage;

/// <summary>Server -> node: reply to a <see cref="ControlPing"/>. Receipt refreshes the node's liveness clock.</summary>
public sealed record ControlPong : ControlMessage;

/// <summary>Server -> node: a new member joined the mesh (incremental directory update).</summary>
public sealed record PeerJoined : ControlMessage { public required PeerEntry Peer { get; init; } }

/// <summary>Server -> node: a member left and its overlay IP is now free.</summary>
public sealed record PeerLeft : ControlMessage { public required string NodeIdHex { get; init; } }

/// <summary>Node -> server: join the mesh. Travels as the payload of the session handshake's m1 (plan per-client-keys),
/// so the server reads it only after the handshake authenticated the node's static key; <see cref="NodeIdHex"/> and
/// <see cref="PubKeyHex"/> are cross-checks that must name that same key.</summary>
public sealed record Register : ControlMessage
{
    public required string NodeIdHex { get; init; }     // 16-byte fingerprint, hex
    public required string PubKeyHex { get; init; }      // X25519 static public key
    public required string Hostname { get; init; }
    public bool Gateway { get; init; }                   // this node offers internet exit (full-tunnel) service
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LanAddresses { get; init; }     // plan lan-direct #178: "ip:port" pairs of this member's own UDP data socket on its LAN interfaces, declared so same-subnet peers can reach it directly; sanitized server-side (LanEndpoints.Sanitize), omitted when none or direct=off
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Transport { get; init; }              // plan tcp-badge #186: the data transport this node connects with — only "tcp" is ever written (the routing.json shape), absent = udp; echoed on PeerEntry so peers can tell a direct path is impossible by design
    public string? ClientVersion { get; init; }          // app build stamp for server-side diagnostics
    public required string Network { get; init; }        // target network id — must name the server's hosted network
}

/// <summary>Server -> node (inside Registered): client artifacts published on the server's public download endpoint
/// (plan client-auto-update). The per-platform SHA-256 map travels over this authenticated channel while the files
/// themselves are fetched unauthenticated from BaseUrl — a MITM can swap files but cannot forge the hashes, so any
/// tamper is caught by the client's hash check. All platforms are included (a few hundred bytes) so no Register change
/// is needed.</summary>
public sealed record UpdateAnnouncement
{
    public required string Version { get; init; }                    // release stamp of the published artifacts (YYYY.MM.DD.HHMMSS, lexicographically sortable)
    public required string BaseUrl { get; init; }                    // downloads root clients fetch from: the public source (e.g. "https://vpn.example.com/downloads/") or the web port on the mesh ("http://<overlayIp>:<web>/downloads/")
    public required Dictionary<string, string> Artifacts { get; init; }  // platform ("linux-x64" | "linux-arm64" | "osx-arm64" | "win-x64", android later) -> SHA-256 hex of the artifact file
}

/// <summary>Server -> node: your assigned overlay IP plus the current peer directory.</summary>
public sealed record Registered : ControlMessage
{
    public required string AssignedIp { get; init; }
    public required List<PeerEntry> Peers { get; init; }
    public string? ServerVersion { get; init; }          // server build stamp so clients can log/report it
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subnet { get; init; }                 // overlay subnet CIDR of the joined network (e.g. "100.65.2.0/24"); always sent by the server
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssignedIpv6 { get; init; }           // spec #639: your /128 overlay IPv6 inside the network's UULA /48; additive — an old server never sends it (the node stays v4-only), an old client ignores it
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubnetIpv6 { get; init; }             // spec #639: the joined network's IPv6 overlay CIDR (the random UULA /48, e.g. "fd6a:f42c:9107::/48"); always sent by a dual-stack server beside Subnet — additive like AssignedIpv6
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpdateAnnouncement? Update { get; init; }     // receive-only, never sent since #461: an old server's published client artifacts (plan client-auto-update). Kept so mixed fleets keep parsing; clients ignore it — updates come from the official feed only
    public required string DataToken { get; init; }      // plan tcp-data-transport: hex of 32 random bytes, fresh per registration; opens the node's TCP data-link (DataLinkHello)
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GatewayApproved { get; init; }          // plan server-admission-hardening #213: the verdict on a gateway:true claim — true = role effective, false = claim awaiting the server's approval; omitted when the registration declared no gateway (additive both directions: an old server never sends it, an old client ignores it)
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdateSignPublicHex { get; init; }    // receive-only, never sent since #461: an old server's update-signing key (spec #210). Kept so mixed fleets keep parsing; clients ignore it — manifests verify against the built-in release key only
}

/// <summary>Server -> node: the client-artifact announcement changed while the session was live (plan update-push-on-publish).
/// Receive-only, never sent since #461: the server no longer hosts client updates, but the record and its <c>update-notify</c>
/// discriminator stay so a new client still parses an old server's frame (an unknown discriminator would break the session).
/// Mirrors <see cref="Registered.Update"/>; clients ignore it.</summary>
public sealed record UpdateNotify : ControlMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpdateAnnouncement? Announcement { get; init; }     // omitted on the wire when null — same convention as Registered.Update
}

/// <summary>Client -> server: the client selected a preferred exit-node gateway. Null nodeIdHex clears the preference.</summary>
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OverlayIpv6 { get; init; }            // spec #639: the member's /128 overlay IPv6; omitted for a v4-only member (an old server's directory never carries it — receivers keep working v4-only)
    public string Hostname { get; init; } = "";            // device name reported at registration (display label)
    public bool Gateway { get; init; }                     // advertises itself as an internet exit node for full-tunnel clients
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LanAddresses { get; init; }       // plan lan-direct #178: the member's sanitized LAN endpoint claims ("ip:port"); omitted when none — presence doubles as the direct-capability marker (old builds send none)
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Transport { get; init; }                // plan tcp-badge #186: the transport the member declared at registration ("tcp" only, the server echoes Register.Transport verbatim); omitted = udp — an old member that never sent it reads as udp
    public string? ClientVersion { get; init; }            // app build stamp reported at registration (display/diagnostics)
}

/// <summary>In-process view-model for a presence transition, delivered by the server's and agent's events. NOT a wire message.</summary>
/// <param name="Name">Device hostname if known, else empty — callers fall back to a short node id for display.</param>
public sealed record MeshPresence(string NodeIdHex, string Name, string? OverlayIp, bool Joined, string Version = "", string NetworkId = "");

/// <summary>In-process view-model describing one peer in the local directory (for listing connected devices). NOT a wire message.
/// The last four fields are display-only liveness/identity extras for the peer panels: <see cref="LastSeenUtc"/> is when we last
/// authenticated traffic from this peer, <see cref="Online"/> whether it has a live session or was seen recently (plan mesh-inter-device-access),
/// <see cref="DnsName"/> the name it answers under (<c>&lt;device&gt;&lt;network&gt;.idnet</c>).</summary>
public sealed record MeshPeer(string NodeIdHex, string Name, string? OverlayIp, bool Gateway = false, string Version = "", DateTime? LastSeenUtc = null, bool Online = true, string? DnsName = null, bool SameSubnet = false, bool DirectActive = false, bool DirectEligible = false, string? OverlayIpv6 = null); // SameSubnet (plan lan-direct #178): the peer has a LAN endpoint on one of this host's subnets — reachability hint, shown even with direct=off; DirectActive: an authenticated frame arrived over the direct path — traffic to this peer actually bypasses the relay; DirectEligible (plan tcp-badge #186): a direct path is possible at all — this node's active transport and the peer's declared one are both UDP; OverlayIpv6 (spec #639): the peer's /128 overlay IPv6, null for a v4-only member — what the local resolver's AAAA answers from

/// <summary>A control frame this build skips instead of throwing for: a message type it does not know (a NEWER
/// peer), or a known type whose body fails to decode (#249). Produced by
/// <see cref="ControlFraming.ReadAsync"/> instead of throwing — skipped by both ends, so protocol evolution
/// (new message types) never breaks a mixed-version mesh. Never serialized: it has no wire discriminator.</summary>
/// <param name="Undecodable">The #249 class: a KNOWN type whose body this build could not decode. Both readers key
/// their per-frame "newer peer?" skip line on it, so that line stays reserved for a genuinely unknown discriminator —
/// the decode-failure class is reported once by <see cref="ControlFraming"/>'s throttled notice instead.</param>
public sealed record ControlUnknown(string Type, bool Undecodable = false) : ControlMessage;

/// <summary>In-process view of a refused registration (an authenticated handshake whose key has no usable record, a replayed
/// m1, a foreign network), delivered by the server's event. The client itself gets no answer — the server closes silently. NOT a wire message.</summary>
public sealed record RegistrationRefused(string RemoteAddress, string NodeIdHex, string Hostname, string Reason, string NetworkId = "");

/// <summary>Length-prefixed JSON framing shared by the TCP control channel (server and node).</summary>
public static class ControlFraming
{
    public static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Throttle modulus of the #249 skip diagnostic: the first undecodable known-type frame logs, then every
    /// <see cref="UndecodableSkipDiagThrottle"/>th one — a buggy sender stays visible without flooding the diag.</summary>
    private const int UndecodableSkipDiagThrottle = 64;

    /// <summary>Throttle counter for the #249 skip diagnostic: every <see cref="UndecodableSkipDiagThrottle"/>th
    /// undecodable known-type frame logs, plus the first.</summary>
    private static int _undecodableSkips;

    /// <summary>One message as bare JSON (no length prefix) — the session handshake's m1 / m2 payload (Register / Registered).</summary>
    public static byte[] Serialize(ControlMessage msg) => JsonSerializer.SerializeToUtf8Bytes(msg, Json);

    /// <summary>Inverse of <see cref="Serialize"/>: null when the bytes are not a known control message (garbage, an unknown
    /// type) — never throws on malformed input.</summary>
    public static ControlMessage? Deserialize(ReadOnlySpan<byte> json)
    {
        if (!TryGetKnownType(json, out _))
        {
            return null;
        }

        try { return JsonSerializer.Deserialize<ControlMessage>(json, Json); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { return null; } // #270: the never-throws promise covers the #249 InvalidOperationException twin, not just JsonException — same guard ReadAsync applies; #313: and NotSupportedException, which STJ throws when "t" is not the first property (out-of-order metadata stays off: one canonical form)
    }

    /// <summary>One whole wire frame: [4-byte big-endian length][UTF-8 JSON].</summary>
    public static byte[] Frame(ControlMessage msg)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static async Task WriteAsync(Stream s, ControlMessage msg, CancellationToken ct) =>
        await s.WriteAsync(Frame(msg), ct).ConfigureAwait(false); // one single write: a sealing stream treats each call as exactly one frame to seal

    public static async Task<ControlMessage?> ReadAsync(Stream s, CancellationToken ct, Action<string>? diag = null)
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

        try
        {
            return JsonSerializer.Deserialize<ControlMessage>(buf, Json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException)
        {
            // #313: NotSupportedException is what STJ throws for a known "t" that is not the first property (it then
            // tries to build the abstract ControlMessage) — the same undecodable-body class, so the same skip.
            // #249: the same never-fatal discipline covers a KNOWN type whose body this build cannot decode (a missing
            // required member, a wrong field type — mixed-version senders evolve message fields). Throwing here would
            // let one malformed frame from an authenticated member tear the session down into a reconnect loop; a
            // skip cannot desync the stream because the sealed session already consumed the frame before this decode.
            // Throttled one-in-N so a buggy sender stays visible in diag without flooding it; the frame's sender is
            // tagged on by the reader's diag sink (ControlFraming knows no identity).
            var n = Interlocked.Increment(ref _undecodableSkips);
            if (n == 1 || n % UndecodableSkipDiagThrottle == 0)
            {
                diag?.Invoke($"control: frame of known type '{type}' failed to decode ({e.Message}) — skipped, #{n} total");
            }

            return new ControlUnknown(type, Undecodable: true);
        }
    }

    private static readonly HashSet<string> KnownTypes = new()
    {
        "register", "registered", "peer-joined", "peer-left",
        "ping", "pong", "select-gateway", "data-link", "data-link-ok", "update-notify", "rekey-init", "rekey-ok",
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
        catch (Exception e) when (e is JsonException or InvalidOperationException) { /* malformed frame: surface as unknown, never fatal */ } // #270: the probe guard is part of the never-throws promise — same twin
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
