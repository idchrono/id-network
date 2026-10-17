namespace IdNet.Client.Tunnel;

/// <summary>Where a full-tunnel client's foreign-name lookups go (plan dns-two-mode-unification). The session's loopback resolver
/// always answers <c>*.idnet</c> from the directory; the mode only decides whether foreign names go over DoH and whether system
/// DNS is redirected through that resolver at all.</summary>
public enum ClientDnsMode
{
    /// <summary>The local resolver forwards foreign names over DoH straight out this machine's own internet
    /// connection (Linux: SO_MARK escape; macOS/Windows: a host route per pinned provider IP), and system DNS is
    /// redirected through it.</summary>
    DirectDoh,

    /// <summary>Don't touch system DNS (plan client-dns-system-mode): no redirect, no DoH pin — the OS resolvers answer
    /// everything and their :53 packets are ordinary traffic. The session still runs a zone-only loopback resolver, but
    /// nothing points at it; per-domain exit rules are inert (nothing is observed). Also the effective mode of exit-node and
    /// mesh-only sessions, and the degrade target whenever DoH fails.</summary>
    System,
}

/// <summary>The wire/storage names of <see cref="ClientDnsMode"/> (<c>"direct-doh"</c> | <c>"system"</c>).</summary>
public static class ClientDnsModes
{
    public const string DirectDoh = "direct-doh";
    public const string System = "system";

    /// <summary>The mode a profile without an explicit choice gets (plan dns-two-mode-unification: don't touch system DNS
    /// by default; direct DoH is the opt-in).</summary>
    public const ClientDnsMode Default = ClientDnsMode.System;

    public static string ToWire(this ClientDnsMode mode) => mode switch
    {
        ClientDnsMode.System => System,
        _ => DirectDoh,
    };

    /// <summary>Strict parse (the API's validation): null when the value is not one of the two names — a stored
    /// <c>tunnel-doh</c>/<c>gateway</c> is a removed name, so it reads as <see cref="Default"/> through ParseOrDefault.</summary>
    public static ClientDnsMode? TryParse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        DirectDoh => ClientDnsMode.DirectDoh,
        System => ClientDnsMode.System,
        _ => null,
    };

    /// <summary>Tolerant parse (stored profiles): missing or unknown values read as <see cref="Default"/>.</summary>
    public static ClientDnsMode ParseOrDefault(string? value) => TryParse(value) ?? Default;

    /// <summary>True for the one mode that pins a DoH provider and runs the DoH resolver — the check every
    /// "a DoH mode" branch uses, so <see cref="ClientDnsMode.System"/> can never fall into one.</summary>
    public static bool IsDoh(this ClientDnsMode m) => m is ClientDnsMode.DirectDoh;
}
