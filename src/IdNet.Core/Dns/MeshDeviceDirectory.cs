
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

    public MeshDeviceDirectory(Func<IReadOnlyList<MeshPeer>> peers, string networkId)
    {
        _peers = peers;
        _networkId = networkId;
    }

    public bool TryResolve(string networkId, string deviceName, out string? overlayIp)
    {
        overlayIp = null;
        if (string.IsNullOrEmpty(deviceName) || !string.Equals(networkId, _networkId, StringComparison.OrdinalIgnoreCase))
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

        return false;
    }
}
