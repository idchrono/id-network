using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IdNet.Core.Coordination;

/// <summary>One hosted network as the server holds it in memory: identity, PSK and overlay subnet.
/// Pairs with the persisted row in <see cref="NetworkStore"/> (which additionally stores the PSK as hex).</summary>
public sealed record HostedNetwork(string Id, string Name, byte[] Psk, string Subnet);

/// <summary>Overlay subnet bookkeeping: a CIDR block and the sequential host allocation inside it.
/// Allocation is simple and stable — first address is base+1, counter never wraps (exhaustion throws); freed
/// addresses are reclaimed only through the server's lease window, not here.</summary>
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
        {
            throw new ArgumentException($"bad overlay subnet '{cidr}' (want IPv4 CIDR, /8../30)");
        }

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

    /// <summary>The 1-based host offset for an IP within this subnet, or null when the address falls outside it.
    /// Used to initialize the sequential allocator past any already-persisted assignments so new clients never
    /// collide with existing ones.</summary>
    public uint? OffsetOf(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var addr))
        {
            return null;
        }

        var b = addr.GetAddressBytes();
        if (b.Length != 4)
        {
            return null;
        }

        uint v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        if (v <= Base || v >= Base + Hosts + 1)
        {
            return null; // outside [base+1 .. base+hosts]
        }

        return v - Base;
    }
}

/// <summary>Persisted configuration of hosted networks (the networks.json file) and the <see cref="INetworkAdmin"/>
/// write path: create/rename/delete networks. The implicit <see cref="NetworkInfo.DefaultNetworkId"/> network always
/// exists: single-network deployments map onto it, and the built-in exit node registers into it. Thread-safe (one
/// lock); every mutation rewrites the file atomically when a path was given (null path = in-memory only, for tests).</summary>
public sealed class NetworkStore : INetworkAdmin
{
    public const string DefaultSubnet = "100.64.0.0/16"; // the default network's overlay range
    private const string NewNetSecondOctet = "100.65";   // fresh networks get /24s outside the default /16, so two networks can never hand out the same address

    // Mutable internal row: Rename updates Name in place, and the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string Subnet { get; set; } = "";
        public NetworkInfo Info => new(Id, Name, Subnet);
    }

    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private readonly string? _path;
    private readonly int _tcpPort, _udpPort;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="path">Where to persist (networks.json); null keeps everything in memory (tests).</param>
    /// <param name="defaultPsk">PSK of the implicit default network (its authorization + stealth key).</param>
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
            if (_rows.All(r => r.Id != NetworkInfo.DefaultNetworkId)) // the default network is never optional (the exit node lives there)
            {
                _rows.Insert(0, new Row { Id = NetworkInfo.DefaultNetworkId, Name = "Default", PskHex = Convert.ToHexString(defaultPsk).ToLowerInvariant(), Subnet = DefaultSubnet });
                PersistLocked(); // the minted default PSK must reach disk at first boot — a backup taken before the
                                 // first web-UI mutation must already carry it (plan container-deploy, backups)
            }
            ValidateAllLocked();
        }
    }

    /// <summary>Immutable snapshot for the server to boot its in-memory registries from.</summary>
    public IReadOnlyList<HostedNetwork> Snapshot()
    {
        lock (_gate)
        {
            return _rows.Select(r => new HostedNetwork(r.Id, r.Name, Convert.FromHexString(r.PskHex), r.Subnet)).ToArray();
        }
    }

    // ---- INetworkAdmin --------------------------------------------------------------------

    public NetworkInfo Create(string name)
    {
        var norm = NormalizeName(name);
        lock (_gate)
        {
            if (_rows.Any(r => string.Equals(r.Name, norm, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"network named '{norm}' already exists");
            }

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
            if (networkId == NetworkInfo.DefaultNetworkId)
            {
                return false; // the default network is undeletable: the built-in exit node registers into it
            }

            var row = FindLocked(networkId);
            if (row is null)
            {
                return false;
            }

            _rows.Remove(row);
            PersistLocked();
            return true;
        }
    }

    // ---- internals (callers hold _gate unless noted) ----------------------------------------

    private sealed class StoredFile { public List<Row> Networks { get; set; } = []; }

    private Row? FindLocked(string networkId) => _rows.FirstOrDefault(r => r.Id == networkId);

    private static string NormalizeName(string name)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 64)
        {
            throw new ArgumentException("network name must be 1..64 characters");
        }

        return n;
    }

    /// <summary>Display name → DNS-safe id: lowercase, runs of non-alphanumerics become single '-', trimmed, ≤ 32.
    /// Falls back to "net" when the name has no usable characters at all.</summary>
    public static string Slugify(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-'); // collapse separator runs into one hyphen
            }
        }
        var id = sb.ToString().Trim('-')[..Math.Min(sb.ToString().Trim('-').Length, 32)].Trim('-');
        return id.Length > 0 ? id : "net";
    }

    private string UniqueIdLocked(string baseId)
    {
        if (!NetworkInfo.IsSafeLabel(baseId))
        {
            baseId = "net"; // slug edge cases (all-symbols input etc.) — never produce an unsafe label
        }

        if (_rows.All(r => r.Id != baseId))
        {
            return baseId;
        }

        for (int k = 2; k < 10_000; k++)
        {
            var candidate = $"{baseId[..Math.Min(baseId.Length, 30)]}-{k}";
            if (candidate.Length <= 32 && _rows.All(r => r.Id != candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("too many networks: could not allocate a unique id");
    }

    private string NextFreeSubnetLocked()
    {
        for (int n = 1; n <= 254; n++)
        {
            var cidr = $"{NewNetSecondOctet}.{n}.0/24";
            if (_rows.All(r => r.Subnet != cidr))
            {
                return cidr;
            }
        }
        throw new InvalidOperationException("no free overlay subnet left (100.65.0.0/16 exhausted)");
    }

    private void ValidateAllLocked()
    {
        var seen = new HashSet<string>();
        foreach (var r in _rows)
        {
            if (!NetworkInfo.IsSafeLabel(r.Id))
            {
                throw new InvalidDataException($"networks file: id '{r.Id}' is not a safe label");
            }

            if (!seen.Add(r.Id))
            {
                throw new InvalidDataException($"networks file: duplicate network id '{r.Id}'");
            }

            OverlaySubnet.Parse(r.Subnet); // throws on garbage
            Convert.FromHexString(r.PskHex); // throws on garbage
        }
    }

    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new StoredFile { Networks = [.. _rows] }, Json) + "\n");
        File.Move(tmp, _path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
    }
}
