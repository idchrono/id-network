
using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Protocol;
namespace IdNet.Core.Dns;

/// <summary>A client-side <see cref="IDeviceDirectory"/> over the live mesh peer list: answers
/// <c>&lt;device&gt;.&lt;network&gt;.idnet</c> from what the mesh told us (the peers we can actually reach — a
/// client has no server-side registry to read). Names are matched through <see cref="DnsServer.NormalizeName"/>
/// on both sides, so the raw registration hostnames resolve the same way the server's directory does (the server's
/// collision suffix, if one was needed, is not visible to a client). Shared by the desktop and the Android client
/// (plan dns-over-https).</summary>
public sealed class MeshDeviceDirectory : IDeviceDirectory
{
    private readonly Func<IReadOnlyList<MeshPeer>> _peers;
    private readonly string _networkId;

    /// <summary>The device's own registration identity, read live on every query — the peer list NEVER contains this
    /// node (the server excludes self from both its registration snapshot and PeerJoined broadcasts), so without it a
    /// client cannot resolve its OWN name. Null = peers only: existing callers stay byte-identical.</summary>
    private readonly Func<(string Name, IPAddress? OverlayIp)?>? _self;

    public MeshDeviceDirectory(Func<IReadOnlyList<MeshPeer>> peers, string networkId,
        Func<(string Name, IPAddress? OverlayIp)?>? self = null)
    {
        _peers = peers;
        _networkId = networkId;
        _self = self; // plan resolver-self-name-nxdomain: optional live provider of (own registration name, own overlay IP — null until registered)
    }

    public bool TryResolve(string networkId, string deviceName, out string? overlayIp)
    {
        overlayIp = null;
        if (string.IsNullOrEmpty(deviceName) || !string.Equals(networkId, _networkId, StringComparison.OrdinalIgnoreCase))
        {
            return false; // the network-id guard covers self too: no own-name answer for a different network id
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
}
