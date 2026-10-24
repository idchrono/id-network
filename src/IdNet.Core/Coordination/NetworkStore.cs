using System.Text.Json;
using IdNet.Core.Logging;

namespace IdNet.Core.Coordination;

/// <summary>The one hosted network as the server holds it in memory: identity, PSK and overlay subnet.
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
/// row's PSK and the fixed overlay subnet. Networks are no longer created/renamed/deleted at runtime — but an old file (or a restored
/// old backup) carrying created-network rows still loads: those rows are IGNORED with a logged count, never a crash. Thread-safe (one
/// lock); the row is persisted atomically when a path was given (null path = in-memory only, for tests).</summary>
public sealed class NetworkStore
{
    public const string DefaultSubnet = "100.64.0.0/16"; // the default network's overlay range

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string Subnet { get; set; } = "";
    }

    private readonly object _gate = new();
    private readonly string? _path;
    private HostedNetwork _network;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="path">Where to persist (networks.json); null keeps everything in memory (tests).</param>
    /// <param name="defaultPsk">PSK of the implicit default network (its authorization + stealth key). An existing
    /// file's default row wins over this argument for that network only.</param>
    /// <param name="log">Leveled startup sink — the config-drift notice (created-network rows being dropped) is Warn; null = silent (tests).</param>
    public NetworkStore(string? path, byte[] defaultPsk, Action<LogLevel, string>? log = null)
    {
        _path = path;
        lock (_gate)
        {
            var row = new Row { Id = NetworkInfo.DefaultNetworkId, Name = "Default", PskHex = Convert.ToHexString(defaultPsk).ToLowerInvariant(), Subnet = DefaultSubnet };
            bool minted = true, dropped = false;
            if (path is not null && File.Exists(path))
            {
                var file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("networks file is empty");
                var stored = file.Networks.FirstOrDefault(r => r.Id == NetworkInfo.DefaultNetworkId);
                if (stored is not null)
                {
                    Convert.FromHexString(stored.PskHex); // throws on garbage — a corrupt default PSK must fail loud, not silently regenerate
                    row = stored;
                    minted = false;
                }

                dropped = file.Networks.Any(r => r.Id != NetworkInfo.DefaultNetworkId); // created networks are gone as a concept: their rows (and the configs that point at them) are dead weight — dropped, warned about, never fatal
                if (dropped)
                {
                    log?.Invoke(LogLevel.Warn, $"networks file: ignored {file.Networks.Count(r => r.Id != NetworkInfo.DefaultNetworkId)} created network row(s) — this server hosts only '{NetworkInfo.DefaultNetworkId}'; affected clients need a config re-imported from the server web ui");
                }
            }
            row.Subnet = DefaultSubnet; // the overlay range is fixed now, whatever an old file claimed
            row.Name = "Default";
            _network = new HostedNetwork(row.Id, row.Name, Convert.FromHexString(row.PskHex), row.Subnet);
            if (minted || dropped)
            {
                PersistLocked(); // the minted default PSK must reach disk at first boot (plan container-deploy, backups); a cleaned file must not warn again on the next boot
            }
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

    private void PersistLocked()
    {
        if (_path is null)
        {
            return;
        }

        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new StoredFile { Networks = [new Row { Id = _network.Id, Name = _network.Name, PskHex = Convert.ToHexString(_network.Psk).ToLowerInvariant(), Subnet = _network.Subnet }] }, Json) + "\n");
        File.Move(tmp, _path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
    }
}
