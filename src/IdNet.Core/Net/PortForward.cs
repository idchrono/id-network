using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>One port forward rule: exactly one listen port on this host relayed to one <c>targetIp:targetPort</c> in the
/// host's local network. Lives in Core (not the store) so the desktop engine and Android's VpnService flow both
/// consume the same record; see <see cref="PortForwarder"/> for the enforcement half.</summary>
public sealed record PortForwardRule(string Id, int ListenPort, string TargetIp, int TargetPort);

/// <summary>The shared validation for forward rules — ONE truth for every surface that stores or loads them (the
/// desktop store's API path and Android's rules persistence both delegate here, so the exact messages the CLI/API
/// assert verbatim can never drift between clients). Also exposes non-throwing checks for filtering loaders that
/// drop bad entries instead of failing.</summary>
public static class PortForward
{
    /// <summary>Non-throwing port-range check: a listen/target port must be in 1..65535.</summary>
    public static bool IsPortValid(int port) => port is >= 1 and <= 65535;

    /// <summary>Non-throwing target check for filtering loaders: the canonical dotted IPv4 target, or null when the
    /// value is not a valid forward target (any reason — parse failure, unspecified, multicast, broadcast).
    /// The same acceptance rules and canonicalization as <see cref="ValidateTargetIp"/>.</summary>
    public static string? TryCanonicalTargetIp(string targetIp)
    {
        try { return ValidateTargetIp(targetIp); } catch (ArgumentException) { return null; }
    }

    /// <summary>1..65535 or throw — the bare message the CLI/API surface verbatim.</summary>
    public static int ValidatePort(int port, string which)
    {
        if (!IsPortValid(port))
        {
            throw new ArgumentException($"{which} must be in 1-65535");
        }

        return port;
    }

    /// <summary>Parses the target as IPv4 and rejects addresses a forward must never target, returning the canonical
    /// dotted string (so zero-padded spellings collapse onto the same value before storing/dedup). Loopback is a valid
    /// target — it exposes a service that listens only on this host (e.g. the client web UI on 127.0.0.1:8788) to mesh
    /// peers; unspecified, multicast and broadcast are still refused.</summary>
    public static string ValidateTargetIp(string targetIp)
    {
        if (string.IsNullOrWhiteSpace(targetIp) || !IPAddress.TryParse(targetIp.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("target IP must be IPv4");
        }

        var first = ip.GetAddressBytes()[0];
        if (ip.Equals(IPAddress.Any) || (first & 0xF0) == 0xE0 || ip.Equals(IPAddress.Broadcast))
        {
            throw new ArgumentException("target IP must not be unspecified, multicast or broadcast");
        }

        return ip.ToString();
    }
}
