using IdNet.Core;

namespace IdNet.Desktop;

/// <summary>The desktop client's orchestrator: owns the profile store and the tunnel <see cref="Engine"/>, and is the
/// single surface the web API (and tests) drive. Profile edits are persisted immediately (0600 file — the imported
/// one-time configs carry the device's private key); connect requests resolve a profile into engine params.</summary>
public sealed class DesktopApp
{
    private readonly object _gate = new();
    private readonly string _profilesPath;
    private List<Profile> _profiles;
    private List<ChainProfile> _chains;
    private string? _activeId;

    public Engine Engine { get; }

    /// <summary>Traffic/drop statistics: live 6-second speeds, session + lifetime totals, control-link drops,
    /// persisted to <c>~/.config/idnet/stats.json</c> (see <see cref="StatsStore"/>).</summary>
    public StatsStore Stats { get; }

    /// <summary>Process-wide DoH overrides from the CLI/env (plan dns-over-https): <c>--dns-doh-url</c> /
    /// <c>IDNET_DNS_DOH_URL</c> and <c>--dns-doh-route</c> / <c>IDNET_DNS_DOH_ROUTE</c>. They win over the active
    /// profile's doh.* fields for every connection started this run (the <see cref="ExitNode"/> pattern).</summary>
    public string? DohUrlOverride { get; set; }
    public string? DohRouteOverride { get; set; }

    public DesktopApp(string? profilesPath = null, string? statsPath = null)
    {
        Engine = new Engine();
        _profilesPath = profilesPath ?? ProfileStore.DefaultPath;
        (_profiles, _activeId, _chains) = ProfileStore.Load(_profilesPath);
        Engine.StateChanged += () => StateChanged?.Invoke();
        Engine.PresenceChanged += p => PresenceChanged?.Invoke(p);
        Engine.DohError += s => DohError?.Invoke(s);

        Stats = new StatsStore(statsPath);
        Stats.SetCounterSource(() => Engine.Traffic);
        Engine.SessionStarted += Stats.BeginSession;
        Engine.SessionEnded += e => Stats.EndSession(e.Reason, e.Traffic);
        Engine.LinkLost += d => Stats.RecordLinkLost(d.At, d.Reason, d.Detail, d.LinkUptime.TotalSeconds, d.ReconnectAttempt);
        Engine.LinkRestored += d => Stats.RecordLinkRestored(d.At, d.Downtime.TotalSeconds);
    }

    /// <summary>Run this device as an exit node for the mesh (advertise gateway + enable NAT/forwarding) —
    /// set from the CLI's <c>--exit-node</c> flag; applies to every connection started for its lifetime.</summary>
    public bool ExitNode { get; set; }

    /// <summary>Raised on every tunnel state/status transition (marshalled from the engine's threads).</summary>
    public event Action? StateChanged;

    /// <summary>Peers joining/leaving the mesh.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>Every DoH failure of the live session (plan dns-over-https), forwarded from the engine — the web
    /// server pushes it over SSE as a <c>doh-error</c> event.</summary>
    public event Action<DohStats>? DohError;

    /// <summary>The /api/dns/stats payload (plan dns-over-https): the ACTIVE profile's resolved DoH config (CLI/env
    /// overrides applied) plus the live session's error-only stats (null while idle / DoH off) and the local
    /// resolver's port (null when it is not running).</summary>
    public object GetDnsStats()
    {
        bool enabled;
        string url, route;
        lock (_gate)
        {
            var p = _profiles.FirstOrDefault(x => x.Id == _activeId);
            enabled = p?.DohEnabled ?? false;
            url = (DohUrlOverride ?? p?.DohUrl) ?? "";
            route = DohRouteOverride ?? p?.DohRoute ?? "direct";
        }
        var live = Engine.DohStats;
        return new
        {
            enabled,
            url = url.Length > 0 ? url : null,
            route,
            resolverPort = Engine.LocalResolverPort,
            lastErrorAtUtc = live?.LastErrorAtUtc,
            errorCount = live?.ErrorCount ?? 0,
            lastErrorMessage = live?.LastErrorMessage,
        };
    }

    /// <summary>The /api/state payload: everything the UI shows on the main card.</summary>
    public object GetState()
    {
        var e = Engine;
        return new
        {
            state = e.State.ToString().ToLowerInvariant(),
            status = e.Status,
            profile = e.ProfileLabel,
            fullTunnel = e.FullTunnel,
            stealth = e.Stealth,
            exitNode = e.ExitNode,
            overlayIp = e.OverlayIp?.ToString(),
            subnet = e.Subnet,
            serverVersion = e.ServerVersion,
            nodeId = e.NodeIdHex.Length > 0 ? e.NodeIdHex : null,
            appVersion = AppVersion.Current,
            update = new
            {
                offered = e.UpdateOffer is { } o ? new { o.UpdateId, o.Version, o.Size, o.Sha256, o.UploadedAtUtc } : null,
                fileReady = e.UpdateFile is { } f && System.IO.File.Exists(f),
                version = e.UpdateVersion,
                status = e.UpdateStatus,
            },
            peers = e.Peers.Select(p => new
            {
                nodeId = p.NodeIdHex,
                name = p.Name,
                overlayIp = p.OverlayIp,
                p.Gateway,
                p.Version,
            }),
        };
    }

    public object GetProfiles()
    {
        lock (_gate) return new { profiles = _profiles.ToList(), activeId = _activeId, chains = _chains.ToList() };
    }

    public ChainProfile UpsertChain(ChainProfile chain)
    {
        lock (_gate)
        {
            if (chain.ProfileIds.Count != 2)
                throw new ArgumentException("a chain must have exactly 2 profile IDs");
            foreach (var pid in chain.ProfileIds)
                if (!_profiles.Any(p => p.Id == pid))
                    throw new ArgumentException($"unknown profile '{pid}' in chain");
            var existing = _chains.FirstOrDefault(c => c.Id == chain.Id);
            ChainProfile result;
            if (existing is null)
            {
                _chains.Add(chain);
                result = chain;
            }
            else
            {
                _chains[_chains.IndexOf(existing)] = chain;
                result = chain;
            }
            ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
            return result;
        }
    }

    public bool DeleteChain(string id)
    {
        lock (_gate)
        {
            var i = _chains.FindIndex(c => c.Id == id);
            if (i < 0) return false;
            _chains.RemoveAt(i);
            ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
            AppLog.Add($"chain '{id}' deleted");
            return true;
        }
    }

    /// <summary>Create or update a profile (by <see cref="Profile.Id"/>). Identity fields (node key, client id,
    /// network, device name) are import-only — a hand edit keeps the stored identity. Returns the stored profile.</summary>
    public Profile UpsertProfile(Profile p)
    {
        lock (_gate)
        {
            var existing = _profiles.FirstOrDefault(x => x.Id == p.Id);
            Profile result;
            if (existing is null)
            {
                p = p with { Name = ProfileStore.UniqueName(_profiles, p.Name) };
                _profiles.Add(p);
                result = p;
            }
            else
            {
                p = p with
                {
                    Name = ProfileStore.UniqueName(_profiles.Where(x => x.Id != p.Id), p.Name),
                    NodeKeyHex = existing.NodeKeyHex,
                    ClientId = existing.ClientId,
                    Network = existing.Network,
                    DeviceName = existing.DeviceName,
                };
                _profiles[_profiles.IndexOf(existing)] = p;
                result = p;
            }
            if (_activeId is null || !_profiles.Any(x => x.Id == _activeId)) _activeId = result.Id;
            ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
            return result;
        }
    }

    public bool DeleteProfile(string id)
    {
        lock (_gate)
        {
            var i = _profiles.FindIndex(x => x.Id == id);
            if (i < 0) return false;
            if (Engine.State != TunnelState.Idle && _profiles[i].Id == _activeId && Engine.ProfileLabel == _profiles[i].Name)
                throw new InvalidOperationException("this profile is in use by the live tunnel — disconnect first");
            var name = _profiles[i].Name;
            _profiles.RemoveAt(i);
            if (_profiles.Count == 0) _profiles.Add(new Profile());
            if (_activeId == id) _activeId = _profiles[0].Id;
            ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
            AppLog.Add($"profile '{name}' deleted");
            return true;
        }
    }

    /// <summary>Import a server-generated one-time config (the web UI's "Add device" JSON). Re-importing the same
    /// device (same client id or same node key) updates the existing profile in place. The imported profile becomes
    /// the active one — that is the profile the user just got.</summary>
    public Profile ImportConfig(string configJson)
    {
        var cfg = ClientConfig.Parse(configJson); // validates keys/ports/network — human-readable errors
        var imported = ProfileStore.FromClientConfig(cfg);
        Profile result;
        lock (_gate)
        {
            var existing = _profiles.FirstOrDefault(x => x.ClientId == cfg.ClientId)
                ?? _profiles.FirstOrDefault(x => x.NodeKeyHex == cfg.NodeKeyHex);
            if (existing is not null)
            {
                var idx = _profiles.IndexOf(existing); // capture BEFORE the 'with' — records compare by value, the copy no longer matches
                existing = existing with
                {
                    Name = ProfileStore.UniqueName(_profiles.Where(x => x.Id != existing.Id), imported.Name),
                    Host = imported.Host, TcpPort = imported.TcpPort, UdpPort = imported.UdpPort, PskHex = imported.PskHex,
                    Stealth = imported.Stealth, Dns = imported.Dns, NodeKeyHex = imported.NodeKeyHex,
                    ClientId = imported.ClientId, Network = imported.Network, DeviceName = imported.DeviceName,
                };
                _profiles[idx] = existing;
                result = existing;
            }
            else
            {
                imported = imported with { Name = ProfileStore.UniqueName(_profiles, imported.Name) };
                _profiles.Add(imported);
                result = imported;
            }
            _activeId = result.Id;
            ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
        }
        AppLog.Add($"imported config '{result.Name}' (server {cfg.Server}, network '{cfg.Network}')");
        return result;
    }

    /// <summary>Imports a one-time join link (plan join-links): fetches the config over HTTP from the server
    /// (the link IS the credential — the server burns it on this fetch) and imports it with the same
    /// re-import-updates-in-place semantics as <see cref="ImportConfig"/>. Throws with a human-readable reason on
    /// fetch failure (expired/used/unknown link, unreachable server) — the web API maps it to a 400.</summary>
    public async Task<Profile> ImportFromUrlAsync(string url)
    {
        var cfg = await ClientConfig.FetchAsync(url);
        return ImportConfig(cfg.ToJson());
    }

    /// <summary>Connect using the active (or given) profile. <paramref name="fullTunnelOverride"/> is the UI's
    /// quick-toggle; absent = the profile's stored value.
    /// Returns an error message or null when connecting.</summary>
    public string? RequestConnect(string? profileId, bool? fullTunnelOverride = null)
    {
        Profile? p;
        lock (_gate)
        {
            p = profileId is null || profileId.Length == 0
                ? _profiles.FirstOrDefault(x => x.Id == _activeId)
                : _profiles.FirstOrDefault(x => x.Id == profileId);
        }
        if (p is null)
            return profileId is null || profileId.Length == 0 ? "no profile available" : $"unknown profile '{profileId}'";
        return RequestConnect(p, fullTunnelOverride);
    }

    /// <summary>Connect using a chain profile: resolves each hop's profile into ConnectParams and starts
    /// a sequential chain connection through the Engine. Returns an error message or null when connecting.</summary>
    public string? RequestChainConnect(string chainId, bool? fullTunnelOverride = null)
    {
        ChainProfile? chain;
        List<Profile> profilesCopy;
        lock (_gate)
        {
            chain = _chains.FirstOrDefault(c => c.Id == chainId);
            profilesCopy = _profiles.ToList();
        }
        if (chain is null) return $"unknown chain '{chainId}'";
        if (chain.ProfileIds.Count != 2) return $"chain '{chain.Name}' must have exactly 2 hops";

        var hops = new List<ConnectParams>();
        foreach (var pid in chain.ProfileIds)
        {
            var p = profilesCopy.FirstOrDefault(x => x.Id == pid);
            if (p is null) return $"chain '{chain.Name}': unknown profile '{pid}'";
            if (string.IsNullOrWhiteSpace(p.Host))
                return $"chain '{chain.Name}': profile '{p.Name}' has no server host";
            if (string.IsNullOrWhiteSpace(p.PskHex))
                return $"chain '{chain.Name}': profile '{p.Name}': PSK is empty";
            byte[] psk;
            try { psk = Convert.FromHexString(p.PskHex.Trim()); }
            catch (FormatException) { return $"chain '{chain.Name}': profile '{p.Name}': PSK is not valid hex"; }
            if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
                return $"chain '{chain.Name}': profile '{p.Name}': missing node key or network";

            var dohErr = ResolveDoh(p, out var doh);
            if (dohErr is not null) return $"chain '{chain.Name}': {dohErr}";

            hops.Add(new ConnectParams(
                p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, psk,
                p.NodeKeyHex, p.Network,
                string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
                fullTunnelOverride ?? p.FullTunnel, p.Stealth, p.Dns, ExitNode, p.LocalSubnets,
                Doh: doh));
        }

        var err = Engine.ConnectChain(hops);
        if (err is not null) return err;

        AppLog.Add($"chain connect: '{chain.Name}' ({chain.ProfileIds.Count} hops)");
        return null;
    }

    public string? RequestConnect(Profile p, bool? fullTunnelOverride = null)
    {
        if (string.IsNullOrWhiteSpace(p.Host))
            return $"profile '{p.Name}' has no server host — edit it first";
        if (string.IsNullOrWhiteSpace(p.PskHex))
            return $"profile '{p.Name}': PSK is empty — import a web-UI config or edit the profile";
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex.Trim()); }
        catch (FormatException) { return $"profile '{p.Name}': PSK is not valid hex — edit the profile"; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
            return $"profile '{p.Name}': missing node key or network — import a fresh config from the server's web ui";

        var dohErr = ResolveDoh(p, out var doh);
        if (dohErr is not null) return dohErr;

        var err = Engine.Connect(new ConnectParams(
            p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, psk,
            p.NodeKeyHex, p.Network,
            string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
            fullTunnelOverride ?? p.FullTunnel, p.Stealth, p.Dns, ExitNode, p.LocalSubnets,
            Doh: doh));
        if (err is null)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_activeId, p.Id))
                {
                    _activeId = p.Id;
                    ProfileStore.Save(_profiles, _activeId, _chains, _profilesPath);
                }
            }
        }
        return err;
    }

    /// <summary>Resolves the profile's DoH settings with the process-wide CLI/env overrides applied (plan
    /// dns-over-https). Returns a human-readable error (the connect is refused) when DoH is enabled but misconfigured
    /// — an enabled DoH with no usable provider is a foot-gun, so it is loud rather than a silent UDP fallback.</summary>
    private string? ResolveDoh(Profile p, out DohOptions? doh)
    {
        doh = null;
        if (!p.DohEnabled) return null;
        var url = (DohUrlOverride ?? p.DohUrl).Trim();
        if (url.Length == 0)
            return $"profile '{p.Name}': DoH is enabled but no provider URL is set (doh.url)";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)
            || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            return $"profile '{p.Name}': DoH URL '{url}' is not an http(s) endpoint";
        var routeRaw = (DohRouteOverride ?? p.DohRoute).Trim().ToLowerInvariant();
        DohRoute route;
        switch (routeRaw)
        {
            case "direct": route = DohRoute.Direct; break;
            case "tunnel": route = DohRoute.Tunnel; break;
            default: return $"profile '{p.Name}': DoH route must be 'direct' or 'tunnel' (got '{routeRaw}')";
        }
        doh = new DohOptions(true, url, route);
        return null;
    }

    public void RequestDisconnect() =>
        Task.Run(async () =>
        {
            try { await Engine.DisconnectAsync(); }
            catch (Exception e) { AppLog.Add($"disconnect: {e.Message}"); }
        });

    /// <summary>Download the server-offered build in-band (see <see cref="Engine.RequestUpdateDownload"/>).</summary>
    public string? RequestUpdateDownload() => Engine.RequestUpdateDownload();

    /// <summary>Replace the running binary with the verified download and restart the process.</summary>
    public string? RequestUpdateApply() => Engine.ApplyUpdate();

    public string? GetActiveProfileId() { lock (_gate) return _activeId; }
}
