

using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;

namespace IdNet.Client.App;

/// <summary>The desktop client's orchestrator: owns the profile store, the local routing settings and the tunnel
/// <see cref="Engine"/>, and is the single surface the web API (and tests) drive. Profile edits are persisted immediately (0600 file — the imported
/// one-time configs carry the device's private key); connect requests resolve a profile into engine params.</summary>
public sealed class DesktopApp
{
    private readonly object _gate = new();
    private readonly string _profilesPath;
    private List<Profile> _profiles;
    private string? _activeId; // the last-selected connection target (profile id)

    public Engine Engine { get; }

    /// <summary>Traffic/drop statistics: live 6-second speeds, session + lifetime totals, control-link drops,
    /// persisted to <c>~/.config/idnet/stats.json</c> (see <see cref="StatsStore"/>).</summary>
    public StatsStore Stats { get; }

    /// <summary>The per-peer access rules (plan mesh-inter-device-access): file-backed + hot-reloaded, and shared with
    /// every session the engine starts through its policy. Null path = <c>~/.config/idnet/access-rules.json</c>.</summary>
    public AccessRuleStore AccessRules { get; }

    /// <summary>The machine-local routing settings (LAN-bypass subnets + exit-node rules/default, plan
    /// exit-node-domain-rules) — not part of a profile, because they have no server-side meaning. File-backed and
    /// hot-reloaded; the engine shares its policy object so edits apply to the live session without reconnect.</summary>
    public RoutingSettings Routing { get; }

    /// <summary>The client self-update service (plan client-auto-update): fed by the engine's registration announcements, reset when a session ends. The web UI layer reads its state and runs downloads through it.</summary>
    public UpdateService Updates { get; }

    /// <summary>The persisted auto-update switch (~/.config/idnet/update-settings.json, plan client-auto-update) — written ONLY by the web-UI toggle (POST /api/update/settings); a CLI/env override still wins at runtime so a service install can pin it at deploy time without fighting the UI.</summary>
    public UpdateSettings UpdateSettings { get; }

    /// <summary>The persisted desired connection state (plan client-desired-state-reconnect): "the user WANTED to be connected
    /// with profile X". Written by every successful connect request, cleared by an explicit disconnect (and by deleting the
    /// desired profile); ClientHost restores the desire on every interactive start while it stands — across crashes, updates,
    /// reboots and redeploys alike. Not touched by service mode: its unit connects via --config.</summary>
    public ConnectionStateStore ConnectionState { get; }

    /// <param name="platform">The OS layer the tunnel engine drives. Defaults to <see cref="NoClientPlatform"/> —
    /// enough for the profile/web surface (and the tests), and it refuses by name on the first connect, so a
    /// platform binary that forgot to pass its own layer fails loudly instead of half-working.</param>
    public DesktopApp(string? profilesPath = null, string? statsPath = null, string? accessRulesPath = null,
        string? routingPath = null, IClientPlatform? platform = null, string? gatewayDnsPath = null, string? updateSettingsPath = null,
        string? connectionStatePath = null)
    {
        Engine = new Engine(platform ?? NoClientPlatform.Instance);
        _profilesPath = profilesPath ?? ProfileStore.DefaultPath;
        (_profiles, _activeId) = ProfileStore.Load(_profilesPath);
        var routingFile = routingPath ?? RoutingSettings.DefaultPath;
        RoutingSettings.SeedFromLegacyProfiles(_profilesPath, routingFile); // one-time: rescue the per-profile LocalSubnets / DnsMode+DohProvider a pre-move profiles.json still carries
        Routing = new RoutingSettings(routingFile);
        AccessRules = new AccessRuleStore(accessRulesPath);
        Engine.Access = AccessRules.Policy; // one shared policy object: mid-session edits apply on the next packet
        Engine.ExitRouting = Routing.Policy; // same pattern (plan exit-node-domain-rules): hot reloads reach the live session, incl. DNS-plumbing re-apply

        GatewayDns = new GatewayDnsSettings(gatewayDnsPath); // plan gateway-doh-dns: machine-local mesh-DNS settings for the exit role
        Engine.GatewayDnsConfig = GatewayDns;                // applied at connect time (no hot reload in v1)
        Engine.StateChanged += () => StateChanged?.Invoke();
        Engine.PresenceChanged += p => PresenceChanged?.Invoke(p);

        Stats = new StatsStore(statsPath);
        Stats.SetCounterSource(() => Engine.Traffic);
        Stats.SetDnsSource(() => Engine.DnsStatus); // DNS-observation verification indicators ride the 1 Hz stats frame (plan exit-node-domain-rules)
        Stats.SetGwDnsSource(() => Engine.GwDnsStatus); // mesh-DNS service + DoH health ride it too, when this session serves one (plan gateway-doh-dns)
        Stats.SetPingSource(() => Engine.ControlRtt); // the heartbeat RTT to the server rides it as well (plan client-web-ui-server-ping)
        Engine.SessionStarted += Stats.BeginSession;
        Engine.SessionEnded += e => Stats.EndSession(e.Reason, e.Traffic);
        Engine.LinkLost += d => Stats.RecordLinkLost(d.At, d.Reason, d.Detail, d.LinkUptime.TotalSeconds, d.ReconnectAttempt);
        Engine.LinkRestored += d => Stats.RecordLinkRestored(d.At, d.Downtime.TotalSeconds);

        Updates = new UpdateService(); // plan client-auto-update: the authenticated-channel announcement feeds its state machine…
        Engine.UpdateChanged += a => Updates.OnAnnouncement(a);   // …at every (re)registration of a live session (null when the server publishes no artifacts)…
        Engine.SessionEnded += e => Updates.Reset();              // …and a disconnect/session end clears any pending offer — nothing stale may survive an idle client

        UpdateSettings = new UpdateSettings(updateSettingsPath);  // plan client-auto-update: persisted autoUpdate switch, default OFF (file absent)
        Updates.AutoUpdateEnabled = () => IsAutoUpdateEnabled;    // the service's auto-enable decision reads the EFFECTIVE value — CLI/env override > file (task 12 consumes it for the unattended path)
        Updates.Installer = ApplyStagedUpdateAsync;               // task 12: the unattended pipeline installs through THIS step too — platform install, identical to the manual button's path (no reconnect bookkeeping: restart restoration is desired state's job, plan client-desired-state-reconnect)

        ConnectionState = new ConnectionStateStore(connectionStatePath); // plan client-desired-state-reconnect: the persisted "wanted connected with profile X" desire, restored by ClientHost on every interactive start
    }

    /// <summary>The single update install path (plan client-auto-update), shared by the web "Update" button and the
    /// unattended auto-apply: hand the verified artifact to the platform installer (service manager or re-exec —
    /// null = installed + restart triggered, non-null is actionable text surfaced verbatim). No reconnect bookkeeping
    /// here: whether the install succeeds and replaces this process or fails and keeps it running, restart restoration
    /// is desired state's job (plan client-desired-state-reconnect) — the desire is already on disk from the connect request.</summary>
    public async Task<string?> ApplyStagedUpdateAsync(string stagedFile)
    {
        return await Engine.Platform.InstallSelfUpdateAsync(stagedFile, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Run this device as an exit node for the mesh (advertise gateway + enable NAT/forwarding) —
    /// set from the CLI's <c>--exit-node</c> flag; applies to every connection started for its lifetime.</summary>
    public bool ExitNode { get; set; }

    /// <summary>The CLI's <c>--transport udp|tcp</c> override (plan tcp-data-transport); null = routing.json's machine-wide
    /// <see cref="RoutingSettings.Transport"/> decides at each connect. Set once at start-up by ClientHost.</summary>
    public DataTransport? TransportOverride { get; set; }

    // ---- plan client-auto-update: autoUpdate switch -------------------------------------------------

    /// <summary>The CLI/env override of the auto-update switch (plan client-auto-update): CliOptions resolves explicit
    /// <c>--auto-update on|off</c> over env <c>IDNET_AUTO_UPDATE</c>; null = neither set, so the persisted file decides.
    /// Set once at start-up by ClientHost — a service install pins it at deploy time without fighting the web-UI toggle.</summary>
    public bool? AutoUpdateOverride { get; set; }

    /// <summary>The EFFECTIVE auto-update value (precedence: CLI flag > env > update-settings.json, default OFF): what the
    /// UpdateService's auto-enable decision and GET /api/update report. The web toggle writes only the file — while an
    /// override stands it wins, so a card flip cannot outvote a service deploy.</summary>
    public bool IsAutoUpdateEnabled => AutoUpdateOverride ?? UpdateSettings.AutoUpdate;

    // ---- plan gateway-doh-dns: mesh DNS in the exit role -------------------------------------------

    /// <summary>The machine-local gateway DNS settings (dns.json): enabled + DoH provider. Read at connect time.</summary>
    public GatewayDnsSettings GatewayDns { get; }

    /// <summary>Serve mesh DNS on this device's overlay IP when running as an exit node — set from the CLI's
    /// <c>--no-dns</c> flag (default true); ANDed with <see cref="GatewayDns"/>.Enabled at connect time.</summary>
    public bool ServeMeshDns { get; set; } = true;

    /// <summary>The DoH provider override for the exit node's foreign-name egress — set from the CLI's <c>--doh-url</c>
    /// (preset name or https URL); null = whatever dns.json holds.</summary>
    public string? MeshDohUrl { get; set; }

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
            stealth = e.Stealth,
            exitNode = e.ExitNode,
            meshOnly = e.MeshOnly, // plan mesh-only-mode: the LIVE session's mode — a mid-session checkbox flip does not change what a connected session displays (the setting applies at next connect)
            transport = e.ActiveTransport,           // plan tcp-data-transport: the data plane IN USE ("udp" | "tcp", null while idle) — what the connection indicator shows
            requestedTransport = e.RequestedTransport, // …and what this session asked for; a mismatch means TCP fell back to UDP (the server offers no data-link)
            overlayIp = e.OverlayIp?.ToString(),
            subnet = e.Subnet,
            serverVersion = e.ServerVersion,
            nodeId = e.NodeIdHex.Length > 0 ? e.NodeIdHex : null,
            appVersion = AppVersion.Current,
            // What this OS can do: the SPA is shared by every client binary, so it asks rather than assumes.
            platform = new
            {
                name = e.Platform.Name,
                exitNode = e.Platform.ExitNodeUnsupported is null,
                exitNodeReason = e.Platform.ExitNodeUnsupported,
                localExit = e.Platform.LocalExitUnsupported is null, // plan local-exit-node: can this OS do per-destination routing? The UI hides/explains the "local" option accordingly.
                localExitReason = e.Platform.LocalExitUnsupported,
            },
            peers = e.Peers.Select(PeerView).ToList(),
            gateways = e.AvailableGateways.Select(g => new
            {
                nodeId = g.NodeIdHex,
                name = g.Name,
                overlayIp = g.OverlayIp,
                g.Version,
            }),
            activeGateway = e.ActiveGatewayNodeId,
            // Plan gateway-doh-dns: the exit node's mesh-DNS service — where it listens and whether its DoH path is healthy.
            gatewayDns = e.GwDnsStatus is { } g ? new
            {
                endpoint = g.Endpoint,
                providerUrl = g.ProviderUrl,
                queries = g.Queries,
                answeredLocal = g.AnsweredLocal,
                forwarded = g.Forwarded,
                failed = g.Failed,
                dohErrorCount = g.DoH?.ErrorCount ?? 0,
                dohLastErrorAtUtc = g.DoH?.LastErrorAtUtc,
                dohLastErrorMessage = g.DoH?.LastErrorMessage,
            } : null,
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
        lanSubnets = p.LanSubnets ?? [], // plan exit-node-lan-access: the LAN CIDRs this peer's exit node advertises reaching (empty for non-gateways)
    };

    /// <summary>One stored profile by id (null when unknown).</summary>
    public Profile? FindProfile(string id)
    {
        lock (_gate)
        {
            return _profiles.FirstOrDefault(p => p.Id == id);
        }
    }

    public object GetProfiles()
    {
        lock (_gate)
        {
            return new { profiles = _profiles.ToList(), activeId = _activeId };
        }
    }

    /// <summary>Persist the UI's selection: which profile to connect with next (null keeps the current one). Returns an error
    /// message or null when persisted.</summary>
    public string? SetSelection(string? profileId)
    {
        lock (_gate)
        {
            if (profileId is not null && profileId.Length > 0)
            {
                if (_profiles.All(p => p.Id != profileId))
                {
                    return $"unknown profile '{profileId}'";
                }

                _activeId = profileId;
            }
            ProfileStore.Save(_profiles, _activeId, _profilesPath);
            return null;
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
            if (_activeId is null || !_profiles.Any(x => x.Id == _activeId))
            {
                _activeId = result.Id;
            }

            ProfileStore.Save(_profiles, _activeId, _profilesPath);
            return result;
        }
    }

    public bool DeleteProfile(string id)
    {
        lock (_gate)
        {
            var i = _profiles.FindIndex(x => x.Id == id);
            if (i < 0)
            {
                return false;
            }

            if (Engine.State != TunnelState.Idle && _profiles[i].Id == _activeId && Engine.ProfileLabel == _profiles[i].Name)
            {
                throw new InvalidOperationException("this profile is in use by the live tunnel — disconnect first");
            }

            var name = _profiles[i].Name;
            _profiles.RemoveAt(i);
            if (_profiles.Count == 0)
            {
                _profiles.Add(new Profile());
            }

            if (_activeId == id)
            {
                _activeId = _profiles[0].Id;
            }

            ProfileStore.Save(_profiles, _activeId, _profilesPath);
            if (ConnectionState.ProfileId == id)
            {
                ConnectionState.Clear(); // plan client-desired-state-reconnect: the deleted profile can no longer be the restore target — the pending desire dies with it (deleting a DIFFERENT profile keeps a live desire, it is keyed to its own id)
            }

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
                    Host = imported.Host,
                    TcpPort = imported.TcpPort,
                    UdpPort = imported.UdpPort,
                    PskHex = imported.PskHex,
                    Stealth = imported.Stealth,
                    NodeKeyHex = imported.NodeKeyHex,
                    ClientId = imported.ClientId,
                    Network = imported.Network,
                    DeviceName = imported.DeviceName,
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
            ProfileStore.Save(_profiles, _activeId, _profilesPath);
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

    /// <summary>Connect using the active (or given) profile. Connections are full tunnel (all traffic routes
    /// through the mesh's advertised exit node) unless the machine-wide mesh-only mode is on — plan mesh-only-mode:
    /// then the session joins the mesh with zero host footprint and peers are reachable by overlay IP only.
    /// Returns an error message or null when connecting.</summary>
    public string? RequestConnect(string? profileId = null)
    {
        string? target;
        lock (_gate)
        {
            target = profileId is null || profileId.Length == 0 ? _activeId : profileId;
        }

        if (target is null || target.Length == 0)
        {
            return "no profile available";
        }

        Profile? p;
        lock (_gate)
        {
            p = _profiles.FirstOrDefault(x => x.Id == target);
        }

        if (p is null)
        {
            return $"unknown profile '{target}'";
        }

        return RequestConnect(p);
    }

    /// <summary>Connect using the given profile. A started connection persists the selection, so a reopened UI
    /// restores it. Returns an error message or null when connecting.</summary>
    public string? RequestConnect(Profile p)
    {
        if (string.IsNullOrWhiteSpace(p.Host))
        {
            return $"profile '{p.Name}' has no server host — edit it first";
        }

        if (string.IsNullOrWhiteSpace(p.PskHex))
        {
            return $"profile '{p.Name}': PSK is empty — import a web-UI config or edit the profile";
        }

        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex.Trim()); }
        catch (FormatException) { return $"profile '{p.Name}': PSK is not valid hex — edit the profile"; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
        {
            return $"profile '{p.Name}': missing node key or network — import a fresh config from the server's web ui";
        }

        var err = Engine.Connect(new ConnectParams(
            p.Name, p.Host.Trim(), p.TcpPort, p.UdpPort, psk,
            p.NodeKeyHex, p.Network,
            string.IsNullOrEmpty(p.DeviceName) ? null : p.DeviceName,
            Stealth: p.Stealth, ExitNode: ExitNode, LocalSubnets: Routing.LocalSubnets, AdvertisedLanSubnets: Routing.AdvertisedSubnets, // plan exit-node-lan-access: advertised only while the exit role is active (the node gates it)
                                                                                                                                         // Plan gateway-doh-dns: the CLI flag ANDs with the machine-local file; both default on.
            ServeMeshDns: ServeMeshDns && GatewayDns.Enabled, MeshDohUrl: MeshDohUrl,
            // Plan client-dns-modes: this machine's DNS egress (Routing → DNS) — one choice for every profile; never set → direct DoH.
            DnsMode: Routing.DnsMode, DohProvider: Routing.DohProvider,
            // Plan mesh-only-mode: the machine-wide "Full tunnel" checkbox, read at connect time — mesh-only sessions
            // skip every platform routing/DNS call (zero host footprint) and conflict with the exit-node role.
            MeshOnly: Routing.MeshOnly,
            // Plan tcp-data-transport: the data-plane transport — CLI --transport wins, else routing.json (never set → udp).
            Transport: TransportOverride ?? Routing.Transport));
        if (err is null)
        {
            PersistSelection(p.Id);
            ConnectionState.MarkConnected(p.Id); // plan client-desired-state-reconnect: record "wanted connected with THIS profile" — a synchronous write at REQUEST time, deliberately independent of Engine.SessionStarted, so a connect that passed validation but fails later during the handshake still leaves the desire standing (retry on the next restart)
        }

        return err;
    }

    /// <summary>Persist the last-used selection so a reopened UI restores it. A no-op when nothing changed.</summary>
    private void PersistSelection(string targetId)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeId, targetId))
            {
                return;
            }

            _activeId = targetId;
            ProfileStore.Save(_profiles, _activeId, _profilesPath);
        }
    }

    public void RequestDisconnect()
    {
        ConnectionState.Clear(); // plan client-desired-state-reconnect: an explicit disconnect IS the user saying "no longer wanted" — the intent is recorded before/regardless of the teardown's outcome (task 02's restore must honor exactly this)
        Task.Run(async () =>
        {
            try { await Engine.DisconnectAsync(); }
            catch (Exception e) { AppLog.Add($"disconnect: {e.Message}"); }
        });
    }

    /// <summary>The start-up restore (plan client-desired-state-reconnect): ClientHost calls this once per process start,
    /// BEFORE the web server — so the first UI state poll already shows connecting/connected. A standing desire reconnects
    /// with its profile (across crashes, updates, reboots and redeploys alike); no desire is the normal idle start. Service
    /// mode (<c>--config</c>) never restores: its unit connects via its own config. A failed connect request KEEPS the desire
    /// (retry on the next restart) and this process stays up. Returns the connect error or null.</summary>
    public string? TryRestoreConnection(bool serviceMode)
    {
        if (serviceMode)
        {
            return null; // log nothing, change nothing — the --config unit connects via its own config
        }

        if (!ConnectionState.ConnectOnStart)
        {
            return null; // idle start is the normal case
        }

        Profile? desired;
        lock (_gate)
        {
            var id = ConnectionState.ProfileId;
            desired = _profiles.FirstOrDefault(p => p.Id == id); // resolve under _gate, like FindProfile
            if (desired is null)
            {
                ConnectionState.Clear(); // the desired profile is gone — the desire dies with it
                AppLog.Add("restart: desired profile is gone — desired connect cleared");
                return null;
            }
        }

        var err = RequestConnect(desired);
        AppLog.Add(err is null
            ? "restart: restoring the previously active profile (desired connection state)"
            : $"restart: desired connect failed: {err} (staying up — fix it in the web ui)"); // the desire STANDS on failure — retry on the next restart
        return err;
    }

    public string? GetActiveProfileId()
    {
        lock (_gate)
        {
            return _activeId;
        }
    }

    // ---- Per-peer access control (plan mesh-inter-device-access) ---------------------------

    /// <summary>The current per-peer access rules.</summary>
    public IReadOnlyList<PeerAccessRule> GetAccessRules() => AccessRules.Rules;

    /// <summary>Adds a rule. Returns the stored rule, or null when an identical one already exists (the API maps that to 409).</summary>
    public PeerAccessRule? AddAccessRule(string nodeId, PeerAccessAction action, List<PortRange>? ports = null) => AccessRules.Add(nodeId, action, ports);

    /// <summary>Removes a rule by its id — or every rule for that node when given a node id. True when anything was removed.</summary>
    public bool RemoveAccessRule(string idOrNodeId) => AccessRules.Remove(idOrNodeId);

    /// <summary>Sets the action of one rule (the peer panel's allow/block switch). Returns the updated rule or null when unknown.</summary>
    public PeerAccessRule? SetAccessRuleAction(string id, PeerAccessAction to) => AccessRules.SetAction(id, to);

    /// <summary>Stops both settings-file watchers (access rules + routing) — everything else here is process-lifetime state.</summary>
    public void Dispose() { AccessRules.Dispose(); Routing.Dispose(); }
}
