namespace IdNet.Client.Tunnel;

/// <summary>Where a full-tunnel client's foreign-name lookups go (plan client-dns-modes). The session's loopback resolver
/// always answers <c>*.idnet</c> from the directory; the mode only decides foreign-name egress and whether system DNS is
/// redirected through that resolver at all.</summary>
public enum ClientDnsMode
{
    /// <summary>The default: the local resolver forwards foreign names over DoH straight out this machine's own internet
    /// connection (Linux: SO_MARK escape; macOS/Windows: a host route per pinned provider IP).</summary>
    DirectDoh,

    /// <summary>Same resolver, but the DoH connections ride inside the mesh and leave from the exit gateway.</summary>
    TunnelDoh,

    /// <summary>The pre-feature path (plan gateway-doh-dns): system DNS is not redirected, :53 enters the TUN and the core
    /// steering rule sends it to a Dns-capable exit node.</summary>
    Gateway,

    /// <summary>Don't touch system DNS (plan client-dns-system-mode): no redirect, no :53 steering to the exit node, no DoH
    /// pin — the OS resolvers answer everything and their :53 packets are ordinary traffic. The session still runs a
    /// zone-only loopback resolver, but nothing points at it; per-domain exit rules are inert (nothing is observed).</summary>
    System,
}

/// <summary>The wire/storage names of <see cref="ClientDnsMode"/> (<c>"direct-doh"</c> | <c>"tunnel-doh"</c> | <c>"gateway"</c> | <c>"system"</c>).</summary>
public static class ClientDnsModes
{
    public const string DirectDoh = "direct-doh";
    public const string TunnelDoh = "tunnel-doh";
    public const string Gateway = "gateway";
    public const string System = "system";

    /// <summary>The mode a profile without an explicit choice gets (plan decision 3: direct DoH, a deliberate upgrade change).</summary>
    public const ClientDnsMode Default = ClientDnsMode.DirectDoh;

    public static string ToWire(this ClientDnsMode mode) => mode switch
    {
        ClientDnsMode.TunnelDoh => TunnelDoh,
        ClientDnsMode.Gateway => Gateway,
        ClientDnsMode.System => System,
        _ => DirectDoh,
    };

    /// <summary>Strict parse (the API's validation): null when the value is not one of the four names.</summary>
    public static ClientDnsMode? TryParse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        DirectDoh => ClientDnsMode.DirectDoh,
        TunnelDoh => ClientDnsMode.TunnelDoh,
        Gateway => ClientDnsMode.Gateway,
        System => ClientDnsMode.System,
        _ => null,
    };

    /// <summary>Tolerant parse (stored profiles): missing or unknown values read as <see cref="Default"/>.</summary>
    public static ClientDnsMode ParseOrDefault(string? value) => TryParse(value) ?? Default;

    /// <summary>True for the two modes that pin a DoH provider and run the DoH resolver (direct-doh, tunnel-doh) — the
    /// check every "a DoH mode" branch uses, so <see cref="ClientDnsMode.System"/> can never fall into one.</summary>
    public static bool IsDoh(this ClientDnsMode m) => m is ClientDnsMode.DirectDoh or ClientDnsMode.TunnelDoh;
}
