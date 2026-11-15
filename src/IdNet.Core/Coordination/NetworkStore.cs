using System.Text.Json;
using IdNet.Core.Install;

namespace IdNet.Core.Coordination;

/// <summary>The one hosted network as the server holds it in memory: identity and overlay subnet.
/// Pairs with the persisted row in <see cref="NetworkStore"/>.</summary>
public sealed record HostedNetwork(string Id, string Name, string Subnet);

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

    /// <summary>Host address at 1-based offset (offset 1 = first usable).</summary>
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

/// <summary>Persisted configuration of the one hosted network (the networks.json file): the <see cref="NetworkInfo.DefaultNetworkId"/>
/// row with id / name / subnet only. Name and subnet are fixed, so nothing is read back; a legacy per-network secret field in
/// an existing file is ignored and dropped by the next write. Thread-safe (one lock); the row is persisted atomically when a
/// path was given (null path = in-memory only, for tests).</summary>
public sealed class NetworkStore
{
    public const string DefaultSubnet = "100.64.0.0/16"; // the default network's overlay range

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Subnet { get; set; } = "";
    }

    private readonly object _gate = new();
    private readonly string? _path;
    private HostedNetwork _network;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="path">Where to persist (networks.json); null keeps everything in memory (tests).</param>
    public NetworkStore(string? path)
    {
        _path = path;
        lock (_gate)
        {
            _network = new HostedNetwork(NetworkInfo.DefaultNetworkId, "Default", DefaultSubnet);
            if (path is not null && File.Exists(path))
            {
                var text = File.ReadAllText(path);
                _ = JsonSerializer.Deserialize<StoredFile>(text, Json) ?? throw new InvalidDataException("networks file is empty"); // a corrupt file fails loud, never silently overwritten
                if (text == SerializeLocked())
                {
                    return; // already in the current shape: no rewrite
                }
            }
            // First boot, or a file in an older shape (e.g. a row from before per-client keys, plan #17, that still carries the
            // retired network-secret field — ignored on read): write the current id / name / subnet row, so nothing else stays on disk.
            PersistLocked();
        }
    }

    /// <summary>Immutable snapshot for the server to boot its in-memory registry from.</summary>
    public HostedNetwork Snapshot()
    {
        lock (_gate)
        {
            return _network;
        }
    }

    // ---- internals (callers hold _gate) ------------------------------------------------------

    private sealed class StoredFile { public List<Row> Networks { get; set; } = []; }

    private string SerializeLocked() =>
        JsonSerializer.Serialize(new StoredFile { Networks = [new Row { Id = _network.Id, Name = _network.Name, Subnet = _network.Subnet }] }, Json) + "\n";

    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        // #211: born 0600 via the secret writer (same pattern as ClientStore), published by the atomic move.
        ServiceFiles.WriteSecretFile(_path, SerializeLocked());
    }
}
