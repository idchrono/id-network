using System.Net;
using System.Text.Json;
using IdNet.Core.Install;

namespace IdNet.Core.Coordination;

/// <summary>The one hosted network as the server holds it in memory: identity and overlay subnets.
/// Pairs with the persisted row in <see cref="NetworkStore"/>.</summary>
/// <param name="Ipv6Subnet">The network's IPv6 overlay range (spec #639): a random UULA /48 minted at first boot and
/// persisted beside the v4 subnet — never re-minted, the <c>server-key.json</c> pattern. Per-device /128s are allocated
/// sequentially inside it (the server's low-order-bit counter).</param>
public sealed record HostedNetwork(string Id, string Name, string Subnet, string Ipv6Subnet);

/// <summary>IPv6 overlay subnet bookkeeping (spec #639): the network's random UULA /48 and the sequential host
/// allocation inside it — the v6 twin of <see cref="OverlaySubnet"/>. Allocation is simple and stable: the first
/// address is base+1 in the subnet's low-order 32 bits, the counter never wraps (exhaustion throws); freed addresses
/// are reclaimed only through the server's lease window, not here. The /48 is minted once (<see cref="Mint"/>) and
/// persisted — addresses are therefore NOT portable across servers (the same as v4 today, documented).</summary>
public readonly record struct Ipv6Subnet
{
    /// <summary>The prefix length every hosted network's v6 range uses: a /48 inside <c>fc00::/7</c>.</summary>
    public const int Prefix = 48;

    /// <summary>The subnet's base as a 48-bit big-endian integer (the first six address bytes).</summary>
    public ulong Base48 { get; init; }

    /// <summary>The CIDR text as persisted ("fd6a:f42c:9107::/48").</summary>
    public string Cidr { get; init; } = "";

    /// <summary>Required by C# 14 for a struct with field initializers; also guarantees the default value is usable.</summary>
    public Ipv6Subnet() { }

    /// <summary>Mints a random UULA /48: the fixed <c>fd</c> top byte plus five random bytes (40 bits) — collision-safe
    /// across installs with no registry (the operator decision 5-a). The result is validated exactly like a parsed one.</summary>
    public static Ipv6Subnet Mint()
    {
        Span<byte> b = stackalloc byte[5];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        ulong base48 = 0xFDUL << 40 | ((ulong)b[0] << 32) | ((ulong)b[1] << 24) | ((ulong)b[2] << 16) | ((ulong)b[3] << 8) | b[4];
        var subnet = new Ipv6Subnet { Base48 = base48 };
        return subnet with { Cidr = $"{subnet.BaseAddress()}/{Prefix}" };
    }

    /// <summary>Parses "fdxx:xxxx:xxxx::/48" (a UULA /48 only — anything else is an operator error). Throws
    /// ArgumentException on anything else: a bad networks.json entry must fail fast at startup, not mid-allocation.</summary>
    public static Ipv6Subnet Parse(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var prefix) || prefix != Prefix)
        {
            throw new ArgumentException($"bad overlay IPv6 subnet '{cidr}' (want a UULA /{Prefix} CIDR)");
        }

        var addr = System.Net.IPAddress.Parse(parts[0]); // throws on garbage
        var b = addr.GetAddressBytes();
        if (b.Length != 16 || !IdNet.Core.Protocol.IpV6.IsOverlaySpace(b))
        {
            throw new ArgumentException($"bad overlay IPv6 subnet '{cidr}' (want an address inside fc00::/7)");
        }

        var subnet = new Ipv6Subnet { Base48 = ReadBase48(b) };
        return subnet with { Cidr = $"{subnet.BaseAddress()}/{Prefix}" }; // re-rendered canonically, so "FD6A:..." and "fd6a:..." converge
    }

    /// <summary>The 1-based host address at <paramref name="offset"/> (offset 1 = first usable): the base /48 with the
    /// offset in the low-order 32 bits, big-endian — the v6 shape of <see cref="OverlaySubnet.IpAt"/>.</summary>
    public string IpAt(uint offset)
    {
        var b = new byte[16];
        WriteBase48(b, Base48);
        b[12] = (byte)(offset >> 24); b[13] = (byte)(offset >> 16); b[14] = (byte)(offset >> 8); b[15] = (byte)offset;
        return new IPAddress(b).ToString();
    }

    /// <summary>The base /48 rendered as a full address ("fd6a:f42c:9107::").</summary>
    public string BaseAddress()
    {
        var b = new byte[16];
        WriteBase48(b, Base48);
        return new IPAddress(b).ToString();
    }

    private static ulong ReadBase48(byte[] b) =>
        ((ulong)b[0] << 40) | ((ulong)b[1] << 32) | ((ulong)b[2] << 24) | ((ulong)b[3] << 16) | ((ulong)b[4] << 8) | b[5];

    private static void WriteBase48(byte[] b, ulong v)
    {
        b[0] = (byte)(v >> 40); b[1] = (byte)(v >> 32); b[2] = (byte)(v >> 24);
        b[3] = (byte)(v >> 16); b[4] = (byte)(v >> 8); b[5] = (byte)v;
    }
}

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
/// row with id / name / subnet / ipv6Subnet. Name and subnet are fixed, so nothing is read back — EXCEPT the IPv6 /48
/// (spec #639), which is minted once and never re-minted (the <c>server-key.json</c> pattern): a file without the field
/// (pre-#639) gets a fresh random UULA /48 written at boot, and every later boot reads it back unchanged. A legacy
/// per-network secret field in an existing file is ignored and dropped by the next write. Thread-safe (one lock); the
/// row is persisted atomically when a path was given (null path = in-memory only, for tests).</summary>
public sealed class NetworkStore
{
    public const string DefaultSubnet = "100.64.0.0/16"; // the default network's overlay range

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Subnet { get; set; } = "";
        public string Ipv6Subnet { get; set; } = ""; // spec #639: the random UULA /48 — additive; an old file reads as "" and is minted at boot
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
            _network = new HostedNetwork(NetworkInfo.DefaultNetworkId, "Default", DefaultSubnet, Ipv6Subnet.Mint().Cidr);
            if (path is not null && File.Exists(path))
            {
                var text = File.ReadAllText(path);
                var stored = JsonSerializer.Deserialize<StoredFile>(text, Json) ?? throw new InvalidDataException("networks file is empty"); // a corrupt file fails loud, never silently overwritten
                // The /48 is the ONE read-back field (spec #639): a persisted value wins forever — re-minting would move
                // every device's v6 address across a restart. A bad entry fails fast here, like the v4 CIDR's mid-allocation parse.
                var persistedV6 = stored.Networks.FirstOrDefault(n => n.Id == NetworkInfo.DefaultNetworkId)?.Ipv6Subnet;
                if (!string.IsNullOrEmpty(persistedV6))
                {
                    _network = _network with { Ipv6Subnet = Ipv6Subnet.Parse(persistedV6).Cidr };
                }

                if (text == SerializeLocked())
                {
                    return; // already in the current shape: no rewrite
                }
            }
            // First boot, or a file in an older shape (e.g. a row from before per-client keys, plan #17, that still carries the
            // retired network-secret field — ignored on read): write the current id / name / subnet / ipv6Subnet row, so nothing else stays on disk.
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
        JsonSerializer.Serialize(new StoredFile { Networks = [new Row { Id = _network.Id, Name = _network.Name, Subnet = _network.Subnet, Ipv6Subnet = _network.Ipv6Subnet }] }, Json) + "\n";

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
