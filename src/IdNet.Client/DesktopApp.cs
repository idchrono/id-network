using IdNet.Core;

namespace IdNet.Client;

/// <summary>The desktop client's orchestrator: owns the profile store and the tunnel <see cref="Engine"/>, and is the
/// single surface the web API (and tests) drive. Profile edits are persisted immediately (0600 file — the imported
/// one-time configs carry the device's private key); connect requests resolve a profile into engine params.</summary>
public sealed class DesktopApp
{
    private readonly object _gate = new();
    private readonly string _profilesPath;
    private List<Profile> _profiles;
    private List<ChainProfile> _chains;
    private string? _activeId; // a profile id or a "chain:<id>" chain id — the last-selected connection target
    private ConnMode _mode = ConnMode.Split; // the last-selected mode (chosen separately from the profile)
    private List<AppRule> _appRules;
    private List<DomainRule> _domainRules;

    public Engine Engine { get; }

    /// <summary>Traffic/drop statistics: live 6-second speeds, session + lifetime totals, control-link drops,
    /// persisted to <c>~/.config/idnet/stats.json</c> (see <see cref="StatsStore"/>).</summary>
    public StatsStore Stats { get; }

    /// <summary>The per-peer access rules (plan mesh-inter-device-access): file-backed + hot-reloaded, and shared with
    /// every session the engine starts through its policy. Null path = <c>~/.config/idnet/access-rules.json</c>.</summary>
    public AccessRuleStore AccessRules { get; }

    public DesktopApp(string? profilesPath = null, string? statsPath = null, string? accessRulesPath = null)
    {
        Engine = new Engine();
        _profilesPath = profilesPath ?? ProfileStore.DefaultPath;
        (_profiles, _activeId, _mode, _chains) = ProfileStore.Load(_profilesPath);
        _appRules = AppRuleStore.Load();
        _domainRules = DomainRuleStore.Load();
        AccessRules = new AccessRuleStore(accessRulesPath);
        Engine.Access = AccessRules.Policy; // one shared policy object: mid-session edits apply on the next packet
        Engine.StateChanged += () => StateChanged?.Invoke();
        Engine.PresenceChanged += p => PresenceChanged?.Invoke(p);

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
            peers = e.Peers.Select(PeerView).ToList(),
        };
    }

    /// <summary>The /api/peers payload (plan mesh-inter-device-access): every connected mesh member with its DNS name
    /// and liveness — the same projection embedded in /api/state.</summary>
    public object GetPeers() => new { peers = Engine.Peers.Select(PeerView).ToList() };

    private static object PeerView(MeshPeer p) => new
    {
        nodeId = p.NodeIdHex,
        name = p.Name,
        overlayIp = p.OverlayIp,
        dnsName = p.DnsName,
        online = p.Online,
        lastSeenUtc = p.LastSeenUtc,
        gateway = p.Gateway,
        version = p.Version,
    };

    public object GetProfiles()
    {
        lock (_gate) return new { profiles = _profiles.ToList(), activeId = _activeId, mode = ProfileStore.ModeName(_mode), chains = _chains.ToList() };
    }

    /// <summary>Persist the UI's selection: which target to connect with next (a profile id or a
    /// <c>chain:&lt;id&gt;</c> chain id; null keeps the current one) and the connection mode. The mode cannot be
    /// changed while the tunnel is active — disconnect first. Returns an error message or null when persisted.</summary>
    public string? SetSelection(string? profileId, ConnMode mode)
    {
        lock (_gate)
        {
            if (profileId is not null && profileId.Length > 0)
            {
                if (profileId.StartsWith("chain:", StringComparison.Ordinal))
                {
                    if (_chains.All(c => "chain:" + c.Id != profileId))
                        return $"unknown chain '{profileId["chain:".Length..]}'";
                }
                else if (_profiles.All(p => p.Id != profileId))
                    return $"unknown profile '{profileId}'";
            }
            if (mode != _mode && Engine.State != TunnelState.Idle)
                return "the mode cannot be changed while the tunnel is active — disconnect first";
            if (profileId is not null && profileId.Length > 0) _activeId = profileId;
            _mode = mode;
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
            return null;
        }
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
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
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
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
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
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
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
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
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
                    Stealth = imported.Stealth, NodeKeyHex = imported.NodeKeyHex,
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
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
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

    /// <summary>Connect using the active (or given) target — a profile id, or a <c>chain:&lt;id&gt;</c> chain id.
    /// <paramref name="fullTunnelOverride"/> is a mode chosen explicitly for this connection; absent = the
    /// persisted mode. Returns an error message or null when connecting.</summary>
    public string? RequestConnect(string? profileId, bool? fullTunnelOverride = null)
    {
        string? target;
        ConnMode mode;
        lock (_gate)
        {
            target = profileId is null || profileId.Length == 0 ? _activeId : profileId;
            mode = _mode;
        }
        if (target is null || target.Length == 0)
            return "no profile available";
        if (target.StartsWith("chain:", StringComparison.Ordinal))
            return RequestChainConnect(target["chain:".Length..], fullTunnelOverride);

        Profile? p;
        lock (_gate)
            p = _profiles.FirstOrDefault(x => x.Id == target);
        if (p is null)
            return $"unknown profile '{target}'";
        var extended = mode == ConnMode.Extended;
        var full = fullTunnelOverride ?? (!extended && mode == ConnMode.Full);
        return RequestConnect(p, full, extended);
    }

    /// <summary>Connect using a chain profile: resolves each hop's profile into ConnectParams and starts
    /// a sequential chain connection through the Engine. Returns an error message or null when connecting.</summary>
    public string? RequestChainConnect(string chainId, bool? fullTunnelOverride = null)
    {
        ChainProfile? chain;
        List<Profile> profilesCopy;
        ConnMode mode;
        lock (_gate)
        {
            chain = _chains.FirstOrDefault(c => c.Id == chainId);
            profilesCopy = _profiles.ToList();
            mode = _mode;
        }
        if (chain is null) return $"unknown chain '{chainId}'";
        if (chain.ProfileIds.Count != 2) return $"chain '{chain.Name}' must have exactly 2 hops";

        var fullTunnel = fullTunnelOverride ?? mode == ConnMode.Full;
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

            hops.Add(new ConnectParams(
                p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, psk,
                p.NodeKeyHex, p.Network,
                string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
                fullTunnel, p.Stealth, ExitNode, p.LocalSubnets));
        }

        var err = Engine.ConnectChain(hops);
        if (err is not null) return err;

        PersistSelection("chain:" + chain.Id, fullTunnel ? ConnMode.Full : ConnMode.Split);
        AppLog.Add($"chain connect: '{chain.Name}' ({chain.ProfileIds.Count} hops)");
        return null;
    }

    /// <summary>Connect using the given profile in the given mode. A started connection persists the
    /// selection (target + mode), so a reopened UI — or the tray's connect — restores it. Returns an error
    /// message or null when connecting.</summary>
    public string? RequestConnect(Profile p, bool fullTunnel, bool extendedMode = false)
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

        var err = Engine.Connect(new ConnectParams(
            p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, psk,
            p.NodeKeyHex, p.Network,
            string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
            fullTunnel, p.Stealth, ExitNode, p.LocalSubnets, extendedMode));
        if (err is null)
            PersistSelection(p.Id, extendedMode ? ConnMode.Extended : fullTunnel ? ConnMode.Full : ConnMode.Split);
        return err;
    }

    /// <summary>Persist the last-used selection (target + mode) so a reopened UI — or the tray's connect —
    /// restores it. A no-op when nothing changed.</summary>
    private void PersistSelection(string targetId, ConnMode mode)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeId, targetId) && _mode == mode) return;
            _activeId = targetId;
            _mode = mode;
            ProfileStore.Save(_profiles, _activeId, _mode, _chains, _profilesPath);
        }
    }

    public void RequestDisconnect() =>
        Task.Run(async () =>
        {
            try { await Engine.DisconnectAsync(); }
            catch (Exception e) { AppLog.Add($"disconnect: {e.Message}"); }
        });

    public string? GetActiveProfileId() { lock (_gate) return _activeId; }

    // ---- Extended mode: app rules ----------------------------------------------------------

    public IReadOnlyList<AppRule> GetAppRules() { lock (_gate) return _appRules.ToList(); }

    public AppRule AddAppRule(string name, string? exePath)
    {
        lock (_gate)
        {
            var rule = new AppRule(Guid.NewGuid().ToString("N"), name, exePath, true);
            _appRules.Add(rule);
            AppRuleStore.Save(_appRules);
            return rule;
        }
    }

    public bool ToggleAppRule(string id)
    {
        lock (_gate)
        {
            var idx = _appRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            var old = _appRules[idx];
            _appRules[idx] = old with { Enabled = !old.Enabled };
            AppRuleStore.Save(_appRules);
            return true;
        }
    }

    public bool DeleteAppRule(string id)
    {
        lock (_gate)
        {
            var idx = _appRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            _appRules.RemoveAt(idx);
            AppRuleStore.Save(_appRules);
            return true;
        }
    }

    // ---- Extended mode: domain rules -------------------------------------------------------

    public IReadOnlyList<DomainRule> GetDomainRules() { lock (_gate) return _domainRules.ToList(); }

    public DomainRule AddDomainRule(string pattern, DomainRuleType type)
    {
        lock (_gate)
        {
            var rule = new DomainRule(Guid.NewGuid().ToString("N"), pattern, type, true);
            _domainRules.Add(rule);
            DomainRuleStore.Save(_domainRules);
            return rule;
        }
    }

    public bool ToggleDomainRule(string id)
    {
        lock (_gate)
        {
            var idx = _domainRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            var old = _domainRules[idx];
            _domainRules[idx] = old with { Enabled = !old.Enabled };
            DomainRuleStore.Save(_domainRules);
            return true;
        }
    }

    public bool DeleteDomainRule(string id)
    {
        lock (_gate)
        {
            var idx = _domainRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            _domainRules.RemoveAt(idx);
            DomainRuleStore.Save(_domainRules);
            return true;
        }
    }

    /// <summary>The live extended-mode DNS cache — resolved include-domain IPs with their TTLs. Empty when no
    /// session is up or the interceptor never started (no policy / no enabled rules).</summary>
    public IReadOnlyList<DnsCacheEntry> GetDnsCache() => Engine.ExtendedDnsCache?.Values.ToList() ?? [];

    // ---- Per-peer access control (plan mesh-inter-device-access) ---------------------------

    /// <summary>The current per-peer access rules.</summary>
    public IReadOnlyList<PeerAccessRule> GetAccessRules() => AccessRules.Rules;

    /// <summary>Adds a rule. Returns the stored rule, or null when an identical one already exists (the API maps that to 409).</summary>
    public PeerAccessRule? AddAccessRule(string nodeId, PeerAccessAction action, List<PortRange>? ports = null) => AccessRules.Add(nodeId, action, ports);

    /// <summary>Removes a rule by its id — or every rule for that node when given a node id. True when anything was removed.</summary>
    public bool RemoveAccessRule(string idOrNodeId) => AccessRules.Remove(idOrNodeId);

    /// <summary>Sets the action of one rule (the peer panel's allow/block switch). Returns the updated rule or null when unknown.</summary>
    public PeerAccessRule? SetAccessRuleAction(string id, PeerAccessAction to) => AccessRules.SetAction(id, to);

    /// <summary>Stops the access-rules file watcher — everything else here is process-lifetime state.</summary>
    public void Dispose() => AccessRules.Dispose();
}
