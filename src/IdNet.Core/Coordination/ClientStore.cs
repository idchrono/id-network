using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Crypto;
using System.Text.Json.Serialization;

namespace IdNet.Core.Coordination;

/// <summary>The FULL server-side client record — exactly what clients.json holds (plan SPLIT T1). There is NO
/// per-client secret here: the client's identity is its node key (the server-generated X25519 pair; <see cref="NodeIdHex"/>
/// is the fingerprint of its public half), and the shared NETWORK PSK proves authorization + drives stealth. This is
/// NOT a management DTO: web/API consumers only ever see <see cref="ClientRecord"/>.</summary>
public sealed record ClientEntry(
    string ClientId,
    string Name,
    string NetworkId,
    string NodeIdHex,
    string PubKeyHex,
    DateTime CreatedAtUtc,
    bool Revoked,
    string? AssignedIp);

/// <summary>Raised after a client was revoked and persisted: the server-side wiring uses it to evict the live session
/// (NodeIdHex names the live member). Fired outside the store's lock.</summary>
public sealed record ClientRevokedEvent(string NetworkId, string ClientId, string NodeIdHex);

/// <summary>Persisted registry of configured clients (the clients.json file) and the <see cref="IClientAdmin"/>
/// write path: "Add device" mints a node keypair (the per-client identity) and returns the one-time ClientConfig —
/// whose <c>pskHex</c> is the NETWORK's PSK (shared, for the registration MAC + stealth) and whose <c>nodeKeyHex</c>
/// is the client's private key. Revoke disables a record. Mirrors <see cref="NetworkStore"/>: one lock, atomic
/// tmp+move rewrites when a path was given (null path = in-memory only, for tests). The server reads records through
/// <see cref="FindByNodeId"/> (registration) — server-only, NOT part of IClientAdmin.</summary>
public sealed class ClientStore : IClientAdmin
{
    // Mutable internal row: Revoke flips Revoked in place, and the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Network { get; set; } = "";
        public string NodeIdHex { get; set; } = "";
        public string PubKeyHex { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public bool Revoked { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssignedIp { get; set; }
        // In-memory convenience view; never persisted as an object — the file stores the flat row.
        [JsonIgnore] public ClientEntry Entry => new(ClientId, Name, Network, NodeIdHex, PubKeyHex, CreatedAtUtc, Revoked, AssignedIp);
    }

    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private readonly string? _path;
    private readonly int _tcpPort, _udpPort;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public event Action<ClientRevokedEvent>? ClientRevoked;

    private readonly Func<string, byte[]> _networkPsk; // networkId -> that network's PSK (shared secret for MAC + stealth)

    /// <param name="path">Where to persist (clients.json); null keeps everything in memory (tests).</param>
    /// <param name="tcpPort">Address the generated configs tell clients to dial (the server's published ports).</param>
    /// <param name="udpPort">Same for the data port.</param>
    /// <param name="networkPsk">Resolves a network id to its (shared) PSK — stamped into every generated config as
    /// <c>pskHex</c>, since the client proves itself to and shares stealth with its network, not with a per-client key.
    /// Must throw <see cref="KeyNotFoundException"/> for an unknown network so CreateClient maps it to a 404.</param>
    public ClientStore(string? path, int tcpPort = 7443, int udpPort = 7443, Func<string, byte[]>? networkPsk = null)
    {
        _path = path; _tcpPort = tcpPort; _udpPort = udpPort;
        _networkPsk = networkPsk ?? throw new ArgumentException("a networkPsk resolver is required", nameof(networkPsk));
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

    public ClientConfig CreateClient(string networkId, string name, bool stealth, string serverHost)
    {
        if (string.IsNullOrWhiteSpace(serverHost))
        {
            throw new ArgumentException("serverHost is required: the address clients dial (the web layer passes its request Host)");
        }

        if (!NetworkInfo.IsSafeLabel(name))
        {
            throw new ArgumentException($"client name '{name}' is not a safe DNS label (want a-z, 0-9 and '-', 1..32 chars)");
        }

        byte[] networkPsk = _networkPsk(networkId); // throws KeyNotFoundException for an unknown network -> 404 upstream

        string nodeKeyHex;
        ClientEntry entry;
        lock (_gate)
        {
            if (_rows.Any(r => !r.Revoked && r.Network == networkId && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"a client named '{name}' already exists in network '{networkId}' (revoke it first)");
            }

            var kp = KeyPair.Generate();
            nodeKeyHex = kp.Private.ToHex(); // the private key leaves the server exactly once, inside this config (the per-client secret)
            var row = new Row
            {
                ClientId = NewClientIdLocked(),
                Name = name,
                Network = networkId,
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
            PskHex = networkPsk.ToHex(),
            Stealth = stealth,
            Name = name, // the NETWORK's PSK: the MAC + stealth key (shared per network)
            Network = networkId,
            ClientId = entry.ClientId,
            NodeKeyHex = nodeKeyHex,
        };
    }

    public IReadOnlyList<ClientRecord> GetClients(string networkId)
    {
        lock (_gate)
        {
            return _rows.Where(r => r.Network == networkId)
                .Select(r => new ClientRecord(r.ClientId, r.Name, r.Network, r.NodeIdHex, r.CreatedAtUtc, r.Revoked))
                .ToArray();
        }
    }

    public bool RevokeClient(string networkId, string clientId)
    {
        string? nodeId = null;
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.Network == networkId && r.ClientId == clientId);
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
            ClientRevoked?.Invoke(new ClientRevokedEvent(networkId, clientId, nodeId)); // outside the lock: the server evicts the live session
        }

        return true;
    }

    /// <summary>Registers an EXISTING keypair as a client record — one not minted through CreateClient (e.g. a device
    /// whose identity was generated elsewhere) — idempotently across restarts, like any per-client device. Matched by
    /// node id within the network: an existing row is returned as-is (a revoked one stays revoked — its registration
    /// is then refused as usual), otherwise a new row is created under <paramref name="name"/>. Throws on an unknown
    /// network (KeyNotFoundException), a bad node id, an unsafe name, or a name already taken by another active
    /// client of the network.</summary>
    public ClientEntry EnsureClient(string networkId, string name, string nodeIdHex, string pubKeyHex)
    {
        _networkPsk(networkId); // throws KeyNotFoundException for an unknown network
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
            var existing = _rows.FirstOrDefault(r => r.Network == networkId && r.NodeIdHex == nodeIdHex);
            if (existing is not null)
            {
                return existing.Entry;
            }

            if (_rows.Any(r => !r.Revoked && r.Network == networkId && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"a client named '{name}' already exists in network '{networkId}'");
            }

            var row = new Row
            {
                ClientId = NewClientIdLocked(),
                Name = name,
                Network = networkId,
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

    /// <summary>The record that claims a given node id within a network, or null (unknown client) — the registration
    /// path checks the record is not revoked, the pubkey matches, and the MAC verifies against the NETWORK's PSK.</summary>
    public ClientEntry? FindByNodeId(string networkId, string nodeIdHex)
    {
        lock (_gate)
        {
            return _rows.FirstOrDefault(r => r.Network == networkId && r.NodeIdHex == nodeIdHex)?.Entry;
        }
    }

    /// <summary>Persists an assigned overlay IP for a client so it survives server restarts. The coordination server
    /// calls this after allocating (or reusing) an IP at registration time.</summary>
    public void SetAssignedIp(string networkId, string nodeIdHex, string ip)
    {
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.Network == networkId && r.NodeIdHex == nodeIdHex);
            if (row is null || row.Revoked)
            {
                return;
            }

            row.AssignedIp = ip;
            PersistLocked();
        }
    }

    /// <summary>Returns all non-revoked clients in a network that have a persisted IP assignment. Used at startup to
    /// initialize the sequential allocator past any existing assignments so new clients never collide.</summary>
    public IReadOnlyList<(string NodeIdHex, string Ip)> GetAssignedIps(string networkId)
    {
        lock (_gate)
        {
            return _rows.Where(r => r.Network == networkId && !r.Revoked && r.AssignedIp is not null)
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

            if (!NetworkInfo.IsSafeLabel(r.Network))
            {
                throw new InvalidDataException($"clients file: network '{r.Network}' is not a safe label");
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

    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new StoredFile { Clients = [.. _rows] }, Json) + "\n");
        File.Move(tmp, _path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
    }
}
