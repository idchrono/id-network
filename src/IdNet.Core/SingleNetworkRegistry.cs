namespace IdNet.Core;

/// <summary>Transitional single-network implementation of the T0 management contracts, wrapping a legacy
/// <see cref="CoordinationServer"/> (one PSK = the implicit "default" network on 100.64.0.0/16). It lets the web UI
/// (track B) and DNS-by-name (track C) run against LIVE server state before T1 grows CoordinationServer into a native
/// multi-network INetworkRegistry — after T1 this adapter is deleted and the server itself implements the contracts.
/// Write side: only invites work pre-T2 (network CRUD needs the T2 networks.json storage); Create/Rename/Delete throw
/// <see cref="NotSupportedException"/>, which the web layer maps to HTTP 501.</summary>
public sealed class SingleNetworkRegistry : INetworkRegistry, IDeviceDirectory, INetworkAdmin, IDisposable
{
    private const string DefaultSubnet = "100.64.0.0/16";

    private readonly CoordinationServer _server;
    private readonly NetworkInfo _default;

    public SingleNetworkRegistry(CoordinationServer server)
    {
        _server = server;
        _default = new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", DefaultSubnet);
        _server.PresenceChanged += OnPresence;
    }

    public event Action<DeviceEvent>? PresenceChanged;

    private void OnPresence(MeshPresence p) =>
        PresenceChanged?.Invoke(new DeviceEvent(p.Joined, _default.NetworkId, p.NodeIdHex, p.Name, p.OverlayIp));

    // ---- INetworkRegistry -------------------------------------------------------------

    public IReadOnlyList<NetworkInfo> GetNetworks() => [_default];

    public NetworkInfo? FindNetwork(string networkId) =>
        string.Equals(networkId, _default.NetworkId, StringComparison.Ordinal) ? _default : null;

    public IReadOnlyList<DeviceStatus> GetDevices(string networkId)
    {
        if (FindNetwork(networkId) is null) return [];
        // Everything the server still holds is live (its reaper evicts stale members), so Online is true by construction.
        return _server.SnapshotMembers()
            .Select(m => new DeviceStatus(m.NodeIdHex, m.Name, m.OverlayIp, Online: true, m.LastSeenUtc, m.ObservedUdp, m.Gateway, m.ClientVersion))
            .ToList();
    }

    // ---- IDeviceDirectory ---------------------------------------------------------------
    // Only admitted members resolve (an evicted member is already gone from the snapshot) — the "offline = NXDOMAIN"
    // rule of the contract holds without any extra state.

    public bool TryResolve(string networkId, string deviceName, out string? overlayIp)
    {
        foreach (var d in GetDevices(networkId))
            if (string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                overlayIp = d.OverlayIp;
                return true;
            }
        overlayIp = null;
        return false;
    }

    // ---- INetworkAdmin ------------------------------------------------------------------

    public ClientConfig CreateDeviceConfig(string networkId, string deviceName, bool stealth = false, string? serverHost = null)
    {
        if (FindNetwork(networkId) is null) throw new KeyNotFoundException($"unknown network '{networkId}'");
        if (!NetworkInfo.IsSafeLabel(deviceName)) throw new ArgumentException($"device name '{deviceName}' is not a DNS-safe label");
        return new ClientConfig
        {
            Server = string.IsNullOrWhiteSpace(serverHost) ? "127.0.0.1" : serverHost.Trim(),
            TcpPort = _server.TcpPort,
            UdpPort = _server.UdpPort,
            PskHex = _server.PskHex,
            Stealth = stealth,
            Name = deviceName,
        };
    }

    public NetworkInfo Create(string name) =>
        throw new NotSupportedException("creating networks needs multi-network core + networks.json storage (plan T1/T2)");

    public NetworkInfo Rename(string networkId, string newName) =>
        throw new NotSupportedException("renaming networks needs multi-network core + networks.json storage (plan T1/T2)");

    public bool Delete(string networkId) =>
        throw new NotSupportedException("deleting networks needs multi-network core + networks.json storage (plan T1/T2)");

    public void Dispose() => _server.PresenceChanged -= OnPresence;
}
