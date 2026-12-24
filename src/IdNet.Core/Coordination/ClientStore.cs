using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Crypto;
using IdNet.Core.Install;
using System.Text.Json.Serialization;

namespace IdNet.Core.Coordination;

/// <summary>The FULL server-side client record — exactly what clients.json holds (plan SPLIT T1). There is NO
/// per-client secret here: the client's identity is its node key (the server-generated X25519 pair; <see cref="NodeIdHex"/>
/// is the fingerprint of its public half), proven to the server by the Noise IK session handshake. This is
/// NOT a management DTO: web/API consumers only ever see <see cref="ClientRecord"/>.</summary>
public sealed record ClientEntry(
    string ClientId,
    string Name,
    string NodeIdHex,
    string PubKeyHex,
    DateTime CreatedAtUtc,
    bool Revoked,
    string? AssignedIp,
    bool ApprovedGateway = false); // plan server-admission-hardening #213: the gateway role is a server-APPROVED device property — additive row field, default false (migration (a): nothing is approved by default)

/// <summary>Raised after a client was revoked and persisted: the server-side wiring uses it to evict the live session
/// (NodeIdHex names the live member). Fired outside the store's lock.</summary>
public sealed record ClientRevokedEvent(string ClientId, string NodeIdHex);

/// <summary>Raised after a client's server-approved gateway flag transitioned and persisted (plan #213): the directory
/// wiring recomputes the member's effective role (the live session's "gateway" flag is the AND of this approval and its
/// own claim). Fired outside the store's lock, only on a real change.</summary>
public sealed record ClientGatewayApprovalChanged(string ClientId, string NodeIdHex, bool Approved);

/// <summary>Raised after a client's node keypair was rotated in place (join-link re-issue) and persisted:
/// <see cref="OldNodeIdHex"/> names the live session to evict and the node-id-keyed state to move
/// onto <see cref="NewNodeIdHex"/>. Fired outside the store's lock, exactly once per rotation.</summary>
public sealed record ClientIdentityRotatedEvent(string ClientId, string OldNodeIdHex, string NewNodeIdHex);

/// <summary>Persisted registry of configured clients (the clients.json file) and the <see cref="IClientAdmin"/>
/// write path: "Add device" mints a node keypair (the per-client identity) and returns the one-time ClientConfig —
/// whose <c>serverPubHex</c> is the server's static public key (the session handshake's target) and whose <c>nodeKeyHex</c>
/// is the client's private key. Revoke disables a record. Mirrors <see cref="NetworkStore"/>: one lock, atomic
/// tmp+move rewrites when a path was given (null path = in-memory only, for tests). Rows are keyed by clientId alone.
/// The server reads records through <see cref="FindByNodeId"/> (registration) — server-only, NOT
/// part of IClientAdmin.</summary>
public sealed class ClientStore : IClientAdmin
{
    // Mutable internal row: Revoke flips Revoked in place, and the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = "";
        public string NodeIdHex { get; set; } = "";
        public string PubKeyHex { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public bool Revoked { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssignedIp { get; set; }

        public bool ApprovedGateway { get; set; } // #213: an old clients.json row without the field reads as false — migration (a)

        // In-memory convenience view; never persisted as an object — the file stores the flat row.
        [JsonIgnore] public ClientEntry Entry => new(ClientId, Name, NodeIdHex, PubKeyHex, CreatedAtUtc, Revoked, AssignedIp, ApprovedGateway);
    }

    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private int _persistCount; // #432 test seam: completed clients.json writes (see PersistCount)
    private readonly string? _path;
    private readonly int _tcpPort, _udpPort;
    private readonly string _serverPubHex; // the server's static X25519 public key (session handshake), stamped into every generated config

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public event Action<ClientRevokedEvent>? ClientRevoked;

    /// <summary>Raised once per identity rotation (see <see cref="RotateClientIdentity"/>), after the new keypair is
    /// persisted: the server-side wiring evicts the old identity's live session and follows it with node-id-keyed state.</summary>
    public event Action<ClientIdentityRotatedEvent>? ClientIdentityRotated;

    /// <summary>Fired on every APPROVED-GATEWAY transition (plan #213) after persisting — see <see cref="ClientGatewayApprovalChanged"/>.</summary>
    public event Action<ClientGatewayApprovalChanged>? ClientGatewayApprovalChanged;

    /// <param name="path">Where to persist (clients.json); null keeps everything in memory (tests).</param>
    /// <param name="serverPub">The server's static X25519 public key (32 bytes, <c>server-key.json</c>) — stamped into every
    /// generated config as <c>serverPubHex</c>, the remote static of the client's session handshake.</param>
    /// <param name="tcpPort">Address the generated configs tell clients to dial (the server's published ports).</param>
    /// <param name="udpPort">Same for the data port.</param>
    public ClientStore(string? path, byte[] serverPub, int tcpPort = 7443, int udpPort = 7443)
    {
        if (serverPub is null || serverPub.Length != 32)
        {
            throw new ArgumentException("serverPub must be the server's 32-byte X25519 public key", nameof(serverPub));
        }

        _path = path; _tcpPort = tcpPort; _udpPort = udpPort; _serverPubHex = serverPub.ToHex();
        lock (_gate)
        {
            if (path is not null && File.Exists(path))
            {
                var file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("clients file is empty");
                _rows.AddRange(file.Clients);
            }
            ValidateAllLocked();
        }
    }

    // ---- IClientAdmin --------------------------------------------------------------------

    public ClientConfig CreateClient(string name, string serverHost)
    {
        if (string.IsNullOrWhiteSpace(serverHost))
        {
            throw new ArgumentException("serverHost is required: the address clients dial (the web layer passes its request Host)");
        }

        if (!NetworkInfo.IsSafeLabel(name))
        {
            throw new ArgumentException($"client name '{name}' is not a safe DNS label (want a-z, 0-9 and '-', 1..32 chars)");
        }

        string nodeKeyHex;
        ClientEntry entry;
        lock (_gate)
        {
            if (_rows.Any(r => !r.Revoked && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"a client named '{name}' already exists (revoke it first)");
            }

            var kp = KeyPair.Generate();
            nodeKeyHex = kp.Private.ToHex(); // the private key leaves the server exactly once, inside this config (the per-client secret)
            var row = new Row
            {
                ClientId = NewClientIdLocked(),
                Name = name,
                NodeIdHex = Identity.Display(kp.Id),
                PubKeyHex = kp.Public.ToHex(),
                CreatedAtUtc = DateTime.UtcNow,
            };
            entry = row.Entry;
            _rows.Add(row);
            PersistLocked();
        }

        return new ClientConfig
        {
            Server = serverHost.Trim(),
            TcpPort = _tcpPort,
            UdpPort = _udpPort,
            ServerPubHex = _serverPubHex, // the server's static public key: the client's handshake target
            Name = name,
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = entry.ClientId,
            NodeKeyHex = nodeKeyHex,
        };
    }

    public IReadOnlyList<ClientRecord> GetClients()
    {
        lock (_gate)
        {
            return _rows.Select(r => new ClientRecord(r.ClientId, r.Name, r.NodeIdHex, r.CreatedAtUtc, r.Revoked,
                EverConnected: r.AssignedIp is not null, ApprovedGateway: r.ApprovedGateway)).ToArray();
        }
    }

    public bool RevokeClient(string clientId)
    {
        string? nodeId = null;
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.ClientId == clientId);
            if (row is null)
            {
                return false;
            }

            if (!row.Revoked)
            {
                row.Revoked = true;
                row.AssignedIp = null;
                PersistLocked();
                nodeId = row.NodeIdHex; // non-null = a real transition: fire the eviction exactly once
            }
        }
        if (nodeId is not null)
        {
            ClientRevoked?.Invoke(new ClientRevokedEvent(clientId, nodeId)); // outside the lock: the server evicts the live session
        }

        return true;
    }

    /// <summary>Rename (plan #83, see <see cref="IClientAdmin.RenameClient"/>): rewrites the persisted record's Name and
    /// nothing else — the node keypair, assigned IP and revocation flag are untouched, so the client keeps registering
    /// with its proven identity and the live session (and the DNS name assigned at its first appearance) keeps running;
    /// clients.json feeds the next registration and the management projections, never the running registry. Same name
    /// validation and active-uniqueness rules as <see cref="CreateClient"/>; renaming to the name the record already
    /// holds is a no-op success (a row never collides with itself).</summary>
    /// <summary>Approve or revoke the server-approved gateway role of a device record (plan server-admission-hardening
    /// #213, see <see cref="IClientAdmin.SetApprovedGateway"/>): control-plane metadata only — like
    /// <see cref="RenameClient"/> the identity, name and revocation flag are untouched. Setting the value the record
    /// already holds is a silent no-op (no persist, no event); unknown clientId throws
    /// <see cref="KeyNotFoundException"/>, a revoked record <see cref="InvalidOperationException"/>.</summary>
    public void SetApprovedGateway(string clientId, bool approved)
    {
        string? nodeId = null;
        var changed = false;
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.ClientId == clientId)
                ?? throw new KeyNotFoundException($"unknown client '{clientId}'");
            if (row.Revoked)
            {
                throw new InvalidOperationException($"client '{clientId}' was revoked — its record stays as-is for the audit trail and cannot change its gateway approval");
            }

            if (row.ApprovedGateway != approved)
            {
                row.ApprovedGateway = approved; // metadata-only: the effective live role is recomputed by the directory wiring on the event
                PersistLocked();
                nodeId = row.NodeIdHex;
                changed = true;
            }
        }

        if (changed)
        {
            ClientGatewayApprovalChanged?.Invoke(new ClientGatewayApprovalChanged(clientId, nodeId!, approved)); // outside the lock, only on a real transition
        }
    }

    public void RenameClient(string clientId, string name)
    {
        if (!NetworkInfo.IsSafeLabel(name))
        {
            throw new ArgumentException($"client name '{name}' is not a safe DNS label (want a-z, 0-9 and '-', 1..32 chars)");
        }

        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.ClientId == clientId)
                ?? throw new KeyNotFoundException($"unknown client '{clientId}'");
            if (row.Revoked)
            {
                throw new InvalidOperationException($"client '{clientId}' was revoked — its record stays as-is for the audit trail and cannot be renamed");
            }

            if (_rows.Any(r => !r.Revoked && r.ClientId != clientId && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"a client named '{name}' already exists (revoke it first)");
            }

            row.Name = name; // metadata-only: the identity columns (nodeIdHex, pubKeyHex) are never touched
            PersistLocked();
        }
    }

    /// <summary>Re-issue support (plan #81, extended by #197 for a device that has already connected): replaces a
    /// client's node keypair in place — same clientId, name, created date and persisted overlay IP, fresh identity — and
    /// returns the new one-time config. Rotating a joined identity is deliberate (the old config stops working and its
    /// live session is evicted by the host on <see cref="ClientIdentityRotated"/>), so the caller must have confirmed the
    /// replacement; the store itself cannot tell a never-connected record from a joined one. Refused
    /// (<see cref="InvalidOperationException"/>) when the record is revoked. Throws
    /// <see cref="KeyNotFoundException"/> for an unknown clientId.</summary>
    public ClientConfig RotateClientIdentity(string clientId, string serverHost)
    {
        if (string.IsNullOrWhiteSpace(serverHost))
        {
            throw new ArgumentException("serverHost is required: the address clients dial (the web layer passes its request Host)");
        }

        string nodeKeyHex, oldNodeIdHex;
        ClientEntry entry;
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.ClientId == clientId)
                ?? throw new KeyNotFoundException($"unknown client '{clientId}'");
            if (row.Revoked)
            {
                throw new InvalidOperationException($"client '{clientId}' was revoked — its identity is in use and cannot be rotated");
            }

            oldNodeIdHex = row.NodeIdHex; // captured BEFORE the swap — the id the host evicts and migrates
            var kp = KeyPair.Generate();
            nodeKeyHex = kp.Private.ToHex(); // the fresh private key leaves the server exactly once, inside this config
            row.NodeIdHex = Identity.Display(kp.Id);
            row.PubKeyHex = kp.Public.ToHex();
            entry = row.Entry; // keeps AssignedIp: the new identity re-registers on the same overlay IP
            PersistLocked(); // the rotated record must survive a restart — a stale key must never come back
        }

        var cfg = new ClientConfig
        {
            Server = serverHost.Trim(),
            TcpPort = _tcpPort,
            UdpPort = _udpPort,
            ServerPubHex = _serverPubHex,
            Name = entry.Name,
            Network = NetworkInfo.DefaultNetworkId,
            ClientId = entry.ClientId,
            NodeKeyHex = nodeKeyHex,
        };
        ClientIdentityRotated?.Invoke(new ClientIdentityRotatedEvent(clientId, oldNodeIdHex, entry.NodeIdHex)); // outside the lock: the host evicts + migrates
        return cfg;
    }

    /// <summary>Registers an EXISTING keypair as a client record — one not minted through CreateClient (e.g. a device
    /// whose identity was generated elsewhere) — idempotently across restarts, like any per-client device. Matched by
    /// node id: an existing row is returned as-is (a revoked one stays revoked — its registration is then refused as
    /// usual), otherwise a new row is created under <paramref name="name"/>. Throws on a bad node id, an unsafe name,
    /// or a name already taken by another active client.</summary>
    public ClientEntry EnsureClient(string name, string nodeIdHex, string pubKeyHex)
    {
        if (Identity.FromDisplay(nodeIdHex).Length != 16)
        {
            throw new ArgumentException("bad node id: want a 16-byte hex fingerprint");
        }

        if (!NetworkInfo.IsSafeLabel(name))
        {
            throw new ArgumentException($"client name '{name}' is not a safe DNS label (want a-z, 0-9 and '-', 1..32 chars)");
        }

        lock (_gate)
        {
            var existing = _rows.FirstOrDefault(r => r.NodeIdHex == nodeIdHex);
            if (existing is not null)
            {
                return existing.Entry;
            }

            if (_rows.Any(r => !r.Revoked && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"a client named '{name}' already exists");
            }

            var row = new Row
            {
                ClientId = NewClientIdLocked(),
                Name = name,
                NodeIdHex = nodeIdHex,
                PubKeyHex = pubKeyHex,
                CreatedAtUtc = DateTime.UtcNow,
            };
            _rows.Add(row);
            PersistLocked();
            return row.Entry;
        }
    }

    // ---- server-only read (not part of IClientAdmin) ----------------------------------------

    /// <summary>The record that claims a given node id, or null (unknown client) — the registration path checks the
    /// record is not revoked and the pubkey matches the static key the session handshake proved.</summary>
    public ClientEntry? FindByNodeId(string nodeIdHex)
    {
        lock (_gate)
        {
            return _rows.FirstOrDefault(r => r.NodeIdHex == nodeIdHex)?.Entry;
        }
    }

    /// <summary>The record whose node public key is <paramref name="pubKey"/> (32 bytes), or null (unknown client) —
    /// the session-handshake admission path looks the client up by the static key the handshake authenticated.
    /// A revoked record is returned as-is: the caller refuses it.</summary>
    public ClientEntry? FindByPubKey(byte[] pubKey)
    {
        var hex = pubKey.ToHex();
        lock (_gate)
        {
            return _rows.FirstOrDefault(r => string.Equals(r.PubKeyHex, hex, StringComparison.OrdinalIgnoreCase))?.Entry;
        }
    }

    /// <summary>Persists an assigned overlay IP for a client so it survives server restarts. The coordination server
    /// calls this after allocating (or reusing) an IP at registration time. Setting the address the record already
    /// holds is a no-op — no write (#432: a reconnect reuses its persisted address, and rewriting the whole file for
    /// it would put disk latency on the registration path).</summary>
    public void SetAssignedIp(string nodeIdHex, string ip)
    {
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.NodeIdHex == nodeIdHex);
            if (row is null || row.Revoked)
            {
                return;
            }

            if (string.Equals(row.AssignedIp, ip, StringComparison.Ordinal))
            {
                return; // #432: already persisted — a reconnect writes nothing
            }

            row.AssignedIp = ip;
            PersistLocked();
        }
    }

    /// <summary>Returns all non-revoked clients that have a persisted IP assignment. Used at startup to initialize the
    /// sequential allocator past any existing assignments so new clients never collide.</summary>
    public IReadOnlyList<(string NodeIdHex, string Ip)> GetAssignedIps()
    {
        lock (_gate)
        {
            return _rows.Where(r => !r.Revoked && r.AssignedIp is not null)
                .Select(r => (r.NodeIdHex, r.AssignedIp!))
                .ToArray();
        }
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------

    private sealed class StoredFile { public List<Row> Clients { get; set; } = []; }

    private string NewClientIdLocked()
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var id = "c-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant(); // "c-" + 6 hex
            if (_rows.All(r => r.ClientId != id))
            {
                return id;
            }
        }
        throw new InvalidOperationException("could not allocate a unique client id");
    }

    private void ValidateAllLocked()
    {
        var seenIds = new HashSet<string>();
        foreach (var r in _rows)
        {
            if (!seenIds.Add(r.ClientId))
            {
                throw new InvalidDataException($"clients file: duplicate client id '{r.ClientId}'");
            }

            if (!NetworkInfo.IsSafeLabel(r.Name))
            {
                throw new InvalidDataException($"clients file: client name '{r.Name}' is not a safe label");
            }

            Convert.FromHexString(r.PubKeyHex); // throws on garbage
            if (Identity.FromDisplay(r.NodeIdHex).Length != 16)
            {
                throw new InvalidDataException($"clients file: client '{r.ClientId}' has a bad node id");
            }
        }
    }

    /// <summary>Test seam (#432): the number of clients.json writes this store has performed — one per completed
    /// <see cref="PersistLocked"/> with a path. Proves a no-op SetAssignedIp (address unchanged) writes nothing.
    /// Production never reads it.</summary>
    internal int PersistCount => _persistCount;

    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        // #211: via the secret writer — the file is born 0600 (the device inventory, fingerprints and revocation flags
        // were world-readable under the umask write) and published atomically, no crash window.
        ServiceFiles.WriteSecretFile(_path, JsonSerializer.Serialize(new StoredFile { Clients = [.. _rows] }, Json) + "\n");
        _persistCount++; // #432: the write-count seam counts completed writes only (callers hold _gate)
    }
}
