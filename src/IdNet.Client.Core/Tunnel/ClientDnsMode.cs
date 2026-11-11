namespace IdNet.Client.Tunnel;

/// <summary>Where a full-tunnel client's foreign-name lookups go (plan dns-two-mode-unification, renamed by dns-forwarding #135).
/// The session's loopback resolver always answers <c>*.idnet</c> from the directory; the mode only decides whether foreign names
/// are forwarded out (over the per-entry transports of the forwarder list) and whether system DNS is redirected through that
/// resolver at all.</summary>
public enum ClientDnsMode
{
    /// <summary>The local resolver forwards foreign names through this machine's own internet connection — one entry per line of
    /// the ordered forwarder list, DoH over HTTPS (Linux: SO_MARK escape; macOS/Windows: a host route per pinned address) or
    /// plain DNS over UDP/TCP to an <c>IPv4[:port]</c> server — and system DNS is redirected through it.</summary>
    DnsForwarding,

    /// <summary>Don't touch system DNS (plan client-dns-system-mode): no redirect, no forwarder pins — the OS resolvers answer
    /// everything and their :53 packets are ordinary traffic. The session still runs a zone-only loopback resolver, but nothing
    /// points at it; per-domain exit rules are inert (nothing is observed). Also the effective mode of exit-node and
    /// mesh-only sessions, and the degrade target whenever forwarding fails.</summary>
    System,
}

/// <summary>The wire/storage names of <see cref="ClientDnsMode"/> (<c>"dns-forwarding"</c> | <c>"system"</c>).</summary>
public static class ClientDnsModes
{
    public const string DnsForwarding = "dns-forwarding";
    public const string System = "system";

    /// <summary>The mode a profile without an explicit choice gets (plan dns-two-mode-unification: don't touch system DNS
    /// by default; forwarding is the opt-in).</summary>
    public const ClientDnsMode Default = ClientDnsMode.System;

    public static string ToWire(this ClientDnsMode mode) => mode switch
    {
        ClientDnsMode.System => System,
        _ => DnsForwarding,
    };

    /// <summary>Strict parse (the API's validation): null when the value is not one of the two names — a stored
    /// <c>tunnel-doh</c>/<c>gateway</c> is a removed name, so it reads as <see cref="Default"/> through ParseOrDefault; so does
    /// the retired <c>direct-doh</c> name (plan dns-forwarding #135): only the migration alias below resolves it.</summary>
    public static ClientDnsMode? TryParse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        DnsForwarding => ClientDnsMode.DnsForwarding,
        System => ClientDnsMode.System,
        _ => null,
    };

    /// <summary>Tolerant parse (stored profiles): missing or unknown values read as <see cref="Default"/>.</summary>
    public static ClientDnsMode ParseOrDefault(string? value) => TryParse(value) ?? Default;

    /// <summary>One-time migration alias (plan dns-forwarding #135): the retired <c>direct-doh</c> name, read ONLY by the
    /// settings migration (it rewrites the file under the new names immediately). With
    /// <c>RoutingSettings.MigrateLegacyLocked</c> this is the unit #134 deletes — nothing else may ever call it.</summary>
    internal static ClientDnsMode? TryParseMigrationAlias(string? value) =>
        value?.Trim().ToLowerInvariant() == "direct-doh" ? ClientDnsMode.DnsForwarding : null;

    /// <summary>True for the one mode that runs the forwarder and redirects system DNS through it — the check every
    /// "a forwarding mode" branch uses, so <see cref="ClientDnsMode.System"/> can never fall into one.</summary>
    public static bool IsForwarding(this ClientDnsMode m) => m is ClientDnsMode.DnsForwarding;
}
