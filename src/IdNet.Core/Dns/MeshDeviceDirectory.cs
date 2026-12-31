using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Protocol;
namespace IdNet.Core.Dns;

/// <summary>A client-side <see cref="IDeviceDirectory"/> over the live mesh peer list: answers
/// <c><device>.<network>.idnet</c> from what the mesh told us (the peers we can actually reach — a
/// client has no server-side registry to read). Names are matched through <see cref="DnsServer.NormalizeName"/>
/// on both sides, so the raw registration hostnames resolve the same way the server's directory does (the server's
/// collision suffix, if one was needed, is not visible to a client). Shared by the desktop and the Android client
/// (plan dns-over-https). Spec #639: <see cref="TryResolveIpv6"/> answers the zone's AAAA lookups from the same
/// peer list — the member's /128 overlay IPv6, null for a v4-only member.</summary>
public sealed class MeshDeviceDirectory : IDeviceDirectory
{
    private readonly Func<IReadOnlyList<MeshPeer>> _peers;

    /// <summary>The device's own registration identity, read live on every query — the peer list NEVER contains this
    /// node (the server excludes self from both its registration snapshot and PeerJoined broadcasts), so without it a
    /// client cannot resolve its OWN name. Null = peers only: existing callers stay byte-identical.
    /// <see cref="SelfOverlayIpv6"/> (spec #639) is the node's own /128 overlay IPv6 — null until registered or
    /// against an old (v4-only) server.</summary>
    private readonly Func<(string Name, IPAddress? OverlayIp, IPAddress? SelfOverlayIpv6)?>? _self;

    public MeshDeviceDirectory(Func<IReadOnlyList<MeshPeer>> peers,
        Func<(string Name, IPAddress? OverlayIp, IPAddress? SelfOverlayIpv6)?>? self = null)
    {
        _peers = peers;
        _self = self; // plan resolver-self-name-nxdomain: optional live provider of (own registration name, own overlay IP — null until registered, own overlay IPv6 — spec #639)
    }

    public bool TryResolve(string deviceName, out string? overlayIp)
    {
        overlayIp = null;
        if (string.IsNullOrEmpty(deviceName))
        {
            return false;
        }

        var name = DnsServer.NormalizeName(deviceName);
        if (name.Length == 0)
        {
            return false;
        }

        foreach (var p in _peers())
        {
            if (p.OverlayIp is not null && DnsServer.NormalizeName(p.Name) == name)
            {
                overlayIp = p.OverlayIp;
                return true;
            }
        }

        // Self, consulted ONLY after the peer loop misses: a fake MeshPeer in _peers() would leak "self" into every
        // peer-facing surface (UI lists, stats), so it gets its own seam instead. Matched through the same normalization
        // as peers; absent while unregistered (no overlay IP) or with an empty normalized name — nothing to lie about.
        if (_self is not null && _self() is { OverlayIp: not null } s)
        {
            var selfName = DnsServer.NormalizeName(s.Name);
            if (selfName.Length > 0 && selfName == name)
            {
                overlayIp = s.OverlayIp.ToString();
                return true;
            }
        }

        return false;
    }

    /// <summary>Spec #639: the zone's AAAA lookup — the same name and the same peer walk as
    /// <see cref="TryResolve"/>, against each member's /128 overlay IPv6. True with a null address when the name
    /// resolves but the member carries no v6 half (a v4-only member): the resolver then answers NODATA, never
    /// NXDOMAIN for a name that does resolve over v4.</summary>
    public bool TryResolveIpv6(string deviceName, out string? overlayIpv6)
    {
        overlayIpv6 = null;
        if (string.IsNullOrEmpty(deviceName))
        {
            return false;
        }

        var name = DnsServer.NormalizeName(deviceName);
        if (name.Length == 0)
        {
            return false;
        }

        foreach (var p in _peers())
        {
            if (DnsServer.NormalizeName(p.Name) == name)
            {
                overlayIpv6 = p.OverlayIpv6; // null for a v4-only member — the walk stops at the FIRST name match, as the v4 half does
                return true;
            }
        }

        if (_self is not null && _self() is { } s)
        {
            var selfName = DnsServer.NormalizeName(s.Name);
            if (selfName.Length > 0 && selfName == name)
            {
                overlayIpv6 = s.SelfOverlayIpv6?.ToString();
                return true;
            }
        }

        return false;
    }
}
