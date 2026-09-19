using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IdNet.Core;

/// <summary>One hosted network as the server holds it in memory: identity, PSK and overlay subnet, plus the
/// exit-routing policy (null = unset). Pairs with the persisted row in <see cref="NetworkStore"/> (which
/// additionally stores the PSK as hex).</summary>
public sealed record HostedNetwork(string Id, string Name, byte[] Psk, string Subnet, RoutingPolicy? Routing = null);

/// <summary>Overlay subnet bookkeeping: a CIDR block and the sequential host allocation inside it.
/// Allocation is deliberately the legacy behavior generalized — first address is base+1, counter never wraps
/// (exhaustion throws), freed addresses are reclaimed only through the server's lease window, not here.</summary>
public readonly record struct OverlaySubnet(uint Base, int Prefix, string Cidr)
{
    /// <summary>How many usable host addresses: everything except network and broadcast.</summary>
    public int Hosts => 32 - Prefix < 2 ? 0 : (int)(1u << (32 - Prefix)) - 2;

    /// <summary>Parses "a.b.c.d/len" (IPv4 only in this MVP). Throws ArgumentException on anything else — a bad
    /// networks.json entry is an operator error that must fail fast at startup, not mid-allocation.</summary>
    public static OverlaySubnet Parse(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !uint.TryParse(parts[1], out var prefix) || prefix is < 8 or > 30)
            throw new ArgumentException($"bad overlay subnet '{cidr}' (want IPv4 CIDR, /8../30)");
        var addr = System.Net.IPAddress.Parse(parts[0]); // throws on non-IPv4 / bad octets
        var b = addr.GetAddressBytes();
        uint baseIp = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        return new OverlaySubnet(baseIp, (int)prefix, $"{addr}/{prefix}");
    }

    /// <summary>Host address at 1-based offset (offset 1 = first usable, matching the pre-multi-network
    /// allocation where the very first joiner got 100.64.0.1).</summary>
    public string IpAt(uint offset)
    {
        var v = Base + offset;
        return $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
    }
}

/// <summary>Persisted configuration of hosted networks (the networks.json file) and the <see cref="INetworkAdmin"/>
/// write path: create/rename/delete networks and mint per-network client configs (invites). The implicit
/// <see cref="NetworkInfo.DefaultNetworkId"/> network always exists and carries the legacy single-PSK deployment.
/// Thread-safe (one lock); every mutation rewrites the file atomically when a path was given (null path =
/// in-memory only, for tests).</summary>
public sealed class NetworkStore : INetworkAdmin
{
    public const string DefaultSubnet = "100.64.0.0/16"; // legacy range: pre-multi-network clients and servers stay mutually compatible
    private const string NewNetSecondOctet = "100.65";   // fresh networks get /24s outside the legacy /16, so two networks can never hand out the same address

    // Mutable internal row: Rename updates Name in place, and the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string Subnet { get; set; } = "";
        public RoutingPolicy? Routing { get; set; } // exit routing (null = unset); validated on load and on SetRouting
        public NetworkInfo Info => new(Id, Name, Subnet);
    }

    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private readonly string? _path;
    private readonly int _tcpPort, _udpPort;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="path">Where to persist (networks.json); null keeps everything in memory (tests).</param>
    /// <param name="defaultPsk">PSK of the implicit default network (the legacy --psk value).</param>
    public NetworkStore(string? path, byte[] defaultPsk, int tcpPort = 7443, int udpPort = 7443)
    {
        _path = path; _tcpPort = tcpPort; _udpPort = udpPort;
        lock (_gate)
        {
            if (path is not null && File.Exists(path))
            {
                var file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("networks file is empty");
                _rows.AddRange(file.Networks);
            }
            if (_rows.All(r => r.Id != NetworkInfo.DefaultNetworkId)) // the legacy network is never optional
                _rows.Insert(0, new Row { Id = NetworkInfo.DefaultNetworkId, Name = "Default", PskHex = Convert.ToHexString(defaultPsk).ToLowerInvariant(), Subnet = DefaultSubnet });
            ValidateAllLocked();
        }
    }

    /// <summary>Immutable snapshot for the server to boot its in-memory registries from.</summary>
    public IReadOnlyList<HostedNetwork> Snapshot()
    {
        lock (_gate) return _rows.Select(r => new HostedNetwork(r.Id, r.Name, Convert.FromHexString(r.PskHex), r.Subnet, r.Routing)).ToArray();
    }

    // ---- INetworkAdmin: exit routing ------------------------------------------------------

    /// <summary>Raised AFTER SetRouting has persisted (persist first, then the event) with the network id and the
    /// new policy (null = cleared). The server-side wiring forwards it to the live registry's broadcast.</summary>
    public event Action<string, RoutingPolicy?>? RoutingChanged;

    public RoutingPolicy? GetRouting(string networkId)
    {
        lock (_gate) return FindLocked(networkId)?.Routing; // unknown network -> null (the web layer 404s via FindNetwork first)
    }

    public RoutingPolicy? SetRouting(string networkId, RoutingPolicy? policy)
    {
        RoutingPolicy? stored;
        lock (_gate)
        {
            var row = FindLocked(networkId) ?? throw new ArgumentException($"unknown network '{networkId}'");
            if (policy is not null) RoutingPolicy.Validate(policy); // bad input fails loud at save time, not at packet time
            row.Routing = policy;
            stored = policy;
            PersistLocked();
        }
        RoutingChanged?.Invoke(networkId, stored); // outside the gate: subscribers may call back into us
        return stored;
    }

    // ---- INetworkAdmin --------------------------------------------------------------------

    public NetworkInfo Create(string name)
    {
        var norm = NormalizeName(name);
        lock (_gate)
        {
            if (_rows.Any(r => string.Equals(r.Name, norm, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"network named '{norm}' already exists");
            var id = UniqueIdLocked(Slugify(norm));
            var row = new Row { Id = id, Name = norm, Subnet = NextFreeSubnetLocked(), PskHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant() };
            _rows.Add(row);
            PersistLocked();
            return row.Info;
        }
    }

    public NetworkInfo Rename(string networkId, string newName)
    {
        lock (_gate)
        {
            var row = FindLocked(networkId) ?? throw new ArgumentException($"unknown network '{networkId}'");
            row.Name = NormalizeName(newName);
            PersistLocked();
            return row.Info;
        }
    }

    public bool Delete(string networkId)
    {
        lock (_gate)
        {
            if (networkId == NetworkInfo.DefaultNetworkId) return false; // deleting the legacy network would strand every old client
            var row = FindLocked(networkId);
            if (row is null) return false;
            _rows.Remove(row);
            PersistLocked();
            return true;
        }
    }

    public ClientConfig CreateDeviceConfig(string networkId, string deviceName, bool stealth = false, string? serverHost = null)
    {
        if (string.IsNullOrWhiteSpace(serverHost)) throw new ArgumentException("serverHost is required: the address clients dial (the web layer passes its request Host)");
        lock (_gate)
        {
            var row = FindLocked(networkId) ?? throw new ArgumentException($"unknown network '{networkId}'");
            if (!NetworkInfo.IsSafeLabel(deviceName)) throw new ArgumentException($"device name '{deviceName}' is not a safe DNS label");
            return new ClientConfig
            {
                Server = serverHost, TcpPort = _tcpPort, UdpPort = _udpPort, PskHex = row.PskHex, Stealth = stealth, Name = deviceName, Network = row.Id,
            };
        }
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------

    private sealed class StoredFile { public List<Row> Networks { get; set; } = []; }

    private Row? FindLocked(string networkId) => _rows.FirstOrDefault(r => r.Id == networkId);

    private static string NormalizeName(string name)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 64) throw new ArgumentException("network name must be 1..64 characters");
        return n;
    }

    /// <summary>Display name → DNS-safe id: lowercase, runs of non-alphanumerics become single '-', trimmed, ≤ 32.
    /// Falls back to "net" when the name has no usable characters at all.</summary>
    public static string Slugify(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-'); // collapse separator runs into one hyphen
        }
        var id = sb.ToString().Trim('-')[..Math.Min(sb.ToString().Trim('-').Length, 32)].Trim('-');
        return id.Length > 0 ? id : "net";
    }

    private string UniqueIdLocked(string baseId)
    {
        if (!NetworkInfo.IsSafeLabel(baseId)) baseId = "net"; // slug edge cases (all-symbols input etc.) — never produce an unsafe label
        if (_rows.All(r => r.Id != baseId)) return baseId;
        for (int k = 2; k < 10_000; k++)
        {
            var candidate = $"{baseId[..Math.Min(baseId.Length, 30)]}-{k}";
            if (candidate.Length <= 32 && _rows.All(r => r.Id != candidate)) return candidate;
        }
        throw new InvalidOperationException("too many networks: could not allocate a unique id");
    }

    private string NextFreeSubnetLocked()
    {
        for (int n = 1; n <= 254; n++)
        {
            var cidr = $"{NewNetSecondOctet}.{n}.0/24";
            if (_rows.All(r => r.Subnet != cidr)) return cidr;
        }
        throw new InvalidOperationException("no free overlay subnet left (100.65.0.0/16 exhausted)");
    }

    private void ValidateAllLocked()
    {
        var seen = new HashSet<string>();
        foreach (var r in _rows)
        {
            if (!NetworkInfo.IsSafeLabel(r.Id)) throw new InvalidDataException($"networks file: id '{r.Id}' is not a safe label");
            if (!seen.Add(r.Id)) throw new InvalidDataException($"networks file: duplicate network id '{r.Id}'");
            OverlaySubnet.Parse(r.Subnet); // throws on garbage
            Convert.FromHexString(r.PskHex); // throws on garbage
            try { RoutingPolicy.Validate(r.Routing); }
            catch (ArgumentException e) { throw new InvalidDataException($"networks file: network '{r.Id}' has a bad routing policy: {e.Message}"); }
        }
    }

    private void PersistLocked()
    {
        if (_path is null) return;
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new StoredFile { Networks = [.. _rows] }, Json) + "\n");
        File.Move(tmp, _path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
    }
}
