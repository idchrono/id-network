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
}

/// <summary>The wire/storage names of <see cref="ClientDnsMode"/> (<c>"direct-doh"</c> | <c>"tunnel-doh"</c> | <c>"gateway"</c>).</summary>
public static class ClientDnsModes
{
    public const string DirectDoh = "direct-doh";
    public const string TunnelDoh = "tunnel-doh";
    public const string Gateway = "gateway";

    /// <summary>The mode a profile without an explicit choice gets (plan decision 3: direct DoH, a deliberate upgrade change).</summary>
    public const ClientDnsMode Default = ClientDnsMode.DirectDoh;

    public static string ToWire(this ClientDnsMode mode) => mode switch
    {
        ClientDnsMode.TunnelDoh => TunnelDoh,
        ClientDnsMode.Gateway => Gateway,
        _ => DirectDoh,
    };

    /// <summary>Strict parse (the API's validation): null when the value is not one of the three names.</summary>
    public static ClientDnsMode? TryParse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        DirectDoh => ClientDnsMode.DirectDoh,
        TunnelDoh => ClientDnsMode.TunnelDoh,
        Gateway => ClientDnsMode.Gateway,
        _ => null,
    };

    /// <summary>Tolerant parse (stored profiles): missing or unknown values read as <see cref="Default"/>.</summary>
    public static ClientDnsMode ParseOrDefault(string? value) => TryParse(value) ?? Default;
}
