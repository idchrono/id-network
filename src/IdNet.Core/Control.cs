using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Core;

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
[JsonDerivedType(typeof(UpdateRequest), "upd-req")]
[JsonDerivedType(typeof(UpdateData), "upd-data")]
[JsonDerivedType(typeof(UpdateEnd), "upd-end")]
[JsonDerivedType(typeof(UpdateError), "upd-err")]
[JsonDerivedType(typeof(RoutingUpdated), "routing")]
public abstract record ControlMessage;

/// <summary>Server -> node: the network's exit-routing policy changed — or was CLEARED (Routing absent/null).
/// Full-tunnel clients re-route from the next packet on; no re-registration needed. A newer server may send
/// message types an older build does not know — those are skipped as <see cref="ControlUnknown"/>, never fatal
/// (an unknown type must not kill the control link into a reconnect storm).</summary>
public sealed record RoutingUpdated : ControlMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoutingPolicy? Routing { get; init; }
}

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
    public string? ClientVersion { get; init; }          // app build stamp for server-side diagnostics; old clients omit it
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Platform { get; init; }               // client build platform for update offers: "android" | "darwin" | "linux" | "windows"; old clients omit it (no offer then)
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Network { get; init; }                // target network id; null/absent = legacy default network (old clients)
    public required string AuthMac { get; init; }        // HMAC-SHA256(psk, canonical) hex — see Membership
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
    public UpdateOffer? LatestUpdate { get; init; }      // a newer client build for this node's platform is on the server (null = up to date / unknown platform); bytes travel via UpdateRequest/UpdateData
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoutingPolicy? Routing { get; init; }         // the network's exit-routing policy (null = unset — first advertised exit carries everything); live changes arrive as RoutingUpdated
}

/// <summary>A client-update artifact offered at registration — metadata only (the file itself streams on demand
/// through <see cref="UpdateRequest"/>). Omitted on the wire when absent, so old clients never see the field.</summary>
public sealed record UpdateOffer
{
    public required string UpdateId { get; init; }       // the id to pass to UpdateRequest
    public required string Platform { get; init; }       // what the artifact is for ("android" | "darwin" | "linux" | "windows")
    public required string Version { get; init; }        // the build stamp the artifact carries
    public long Size { get; init; }                      // artifact size in bytes (progress denominator)
    public required string Sha256 { get; init; }         // lowercase hex over the whole artifact — the node verifies it after download
    public DateTime UploadedAtUtc { get; init; }
}

/// <summary>Node -> server: stream me artifact <see cref="UpdateId"/> (offered in Registered, or re-requested).
/// The control channel is already authenticated by the registration, so no separate transport or credential is
/// needed; the server answers with UpdateData frames followed by exactly one UpdateEnd (or one UpdateError).</summary>
public sealed record UpdateRequest : ControlMessage
{
    public required string UpdateId { get; init; }
}

/// <summary>Server -> node: one artifact chunk (base64; 128 KiB of bytes -> ~175 KiB of JSON, well under the
/// 1 MiB control-frame limit). Offsets are contiguous starting at 0.</summary>
public sealed record UpdateData : ControlMessage
{
    public required string UpdateId { get; init; }
    public long Offset { get; init; }
    public required string Data { get; init; }           // base64
}

/// <summary>Server -> node: the artifact stream is complete. The node verifies <see cref="Sha256"/> over the
/// reassembled bytes (and that <see cref="Size"/> matches what it received) before trusting the file.</summary>
public sealed record UpdateEnd : ControlMessage
{
    public required string UpdateId { get; init; }
    public long Size { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>Server -> node: the requested artifact is unknown or was deleted between the offer and the request.
/// No UpdateData/UpdateEnd follows.</summary>
public sealed record UpdateError : ControlMessage
{
    public required string UpdateId { get; init; }
    public required string Reason { get; init; }
}

/// <summary>A single mesh member as seen in the directory (server broadcasts these on join/leave/update).</summary>
public sealed record PeerEntry
{
    public required string NodeIdHex { get; init; }
    public required string PubKeyHex { get; init; }
    public required string OverlayIp { get; init; }
    public string Hostname { get; init; } = "";            // device name reported at registration (display label)
    public bool Gateway { get; init; }                     // advertises itself as an internet exit node for full-tunnel clients
    public string? ClientVersion { get; init; }            // app build stamp reported at registration (display/diagnostics)
    public List<string> Endpoints { get; init; } = new();  // "ip:port" candidates (public + punched)
}

/// <summary>In-process view-model for a presence transition, delivered by the server's and agent's events. NOT a wire message.</summary>
/// <param name="Name">Device hostname if known, else empty — callers fall back to a short node id for display.</param>
public sealed record MeshPresence(string NodeIdHex, string Name, string? OverlayIp, bool Joined, string Version = "", string NetworkId = "");

/// <summary>In-process view-model describing one peer in the local directory (for listing connected devices). NOT a wire message.</summary>
public sealed record MeshPeer(string NodeIdHex, string Name, string? OverlayIp, bool Gateway = false, string Version = "");

/// <summary>In-process view-model describing one advertised exit node (for client UIs): the display name, overlay
/// IP, whether it is the routing default, and whether its session is live right now. NOT a wire message.</summary>
public sealed record MeshExit(string Name, string? OverlayIp, bool IsDefault, bool SessionReady, bool Usable);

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
/// MAC-ing its registration (node id + pubkey) with the PSK, so only key-holders can enter and each join is
/// bound to a specific identity.</summary>
public static class Membership
{
    /// <summary>Raw HMAC-SHA256 over the canonical registration identity. Callers hex-encode for the wire.
    /// This legacy form (no network) stays valid only for registrations that omit Register.Network — i.e. old clients
    /// and explicit default-network joins; it must never admit a node into another hosted network.</summary>
    public static byte[] ComputeMac(byte[] psk, string nodeIdHex, string pubKeyHex) =>
        Crypto.HmacSha256(psk, System.Text.Encoding.UTF8.GetBytes($"{nodeIdHex}|{pubKeyHex}"));

    /// <summary>Network-bound variant: the network id is mixed into the MAC input so a PSK stolen/reused for one
    /// network cannot forge a join into another even if both networks were ever to share a secret.</summary>
    public static byte[] ComputeMacForNetwork(byte[] psk, string networkId, string nodeIdHex, string pubKeyHex) =>
        Crypto.HmacSha256(psk, System.Text.Encoding.UTF8.GetBytes($"{networkId}|{nodeIdHex}|{pubKeyHex}"));

    /// <summary>Constant-time verification of a registration MAC (provided as raw bytes).</summary>
    public static bool VerifyMac(byte[] psk, string nodeIdHex, string pubKeyHex, byte[] provided) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ComputeMac(psk, nodeIdHex, pubKeyHex), provided);

    /// <summary>Constant-time verification of a network-bound registration MAC.</summary>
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
        if (!await ReadFull(s, header, 0, 4, ct).ConfigureAwait(false)) return null; // clean EOF
        int len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len is <= 0 or > 1 << 20) throw new InvalidDataException($"bad control frame length {len}");

        var buf = new byte[len];
        if (!await ReadFull(s, buf, 0, len, ct).ConfigureAwait(false)) return null;
        // Protocol evolution: a newer peer may send a message type this build predates. Unknown discriminators are
        // skipped (ControlUnknown) instead of throwing — an unknown type must not kill the control link, or a
        // mixed-version mesh would loop into reconnects every time the newer side broadcasts something new.
        if (!TryGetKnownType(buf, out var type)) return new ControlUnknown(type);
        return JsonSerializer.Deserialize<ControlMessage>(buf, Json);
    }

    private static readonly HashSet<string> KnownTypes = new()
    {
        "register", "registered", "peer-joined", "peer-left", "punch-req", "punch-hint",
        "ping", "pong", "rejected", "upd-req", "upd-data", "upd-end", "upd-err", "routing",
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
            if (n == 0) return false; // EOF before a full frame -> peer disconnected mid-message
            off += n; count -= n;
        }
        return true;
    }
}
