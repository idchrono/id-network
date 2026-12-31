using System.Net;
using IdNet.Core.Dns;
using IdNet.Core.Tun;

namespace IdNet.Client.Platform;

/// <summary>Everything a tunnel session needs to know about the routing it must install: the TUN interface, the
/// resolved server address (carved back out of a full tunnel so idnet's own traffic never loops) and the overlay
/// address the mesh handed out, plus the LAN CIDRs that must stay on the physical interface.
/// <see cref="OverlayIpv6"/> / <see cref="SubnetIpv6"/> (spec #639) are the dual-stack halves: the node's /128
/// overlay IPv6 and the network's UULA /48 CIDR — null against an old (v4-only) server, and every platform skips
/// its v6 route/address half on null.</summary>
/// <remarks><paramref name="ServerIp"/> and <paramref name="OverlayIp"/> are null only on the teardown path taken
/// before a session ever registered — a platform that needs them must degrade to a best-effort flush.</remarks>
public sealed record TunnelRouting(
    string Interface, IPAddress? ServerIp, IPAddress? OverlayIp, IReadOnlyList<string>? LocalSubnets,
    IPAddress? OverlayIpv6 = null, string? SubnetIpv6 = null);

/// <summary>One DNS server the host operating system currently uses (plan system-dns #167): <paramref name="Address"/>
/// is a bare dotted-IPv4 text (the text form of a plain forwarder entry), <paramref name="Source"/> a human label for
/// where it came from (Linux link name, macOS service, Windows interface name, Android transport), and
/// <paramref name="Port"/> the port it is dialed at (spec #619 item 6: <see cref="DnsForwarderGrammar.DefaultPlainPort"/>
/// for every detection that reads the OS's own resolver lists; the OpenWrt <c>system</c> expansion reads the operator's
/// dnsmasq upstreams, whose <c>address#port</c> entries — https-dns-proxy's <c>127.0.0.1#5053</c> included — carry
/// their own). Implementations pre-filter what <see cref="IdNet.Core.Dns.DnsForwarderGrammar"/> would refuse (loopback
/// at the default port, <c>0.0.0.0</c>, IPv6) — a detected address must always be dialable; the grammar's loopback
/// rejection stays exactly where hand-written entries are validated.</summary>
public sealed record SystemDnsServer(string Address, string Source, int Port = DnsForwarderGrammar.DefaultPlainPort);

/// <summary>The OS layer of the client: creating the TUN device, addressing it, full-tunnel routing (every desktop
/// connection routes all traffic through the mesh's exit node) and exit-node NAT. <see cref="Engine"/> is written
/// entirely against this interface, so a platform port is one implementation plus a <c>Program.cs</c> — see
/// <c>LinuxPlatform</c> (idnet-client-linux) and <c>MacPlatform</c> (idnet-client-mac). Features a platform does not
/// have are refused by NAME (an <c>…Unsupported</c> reason string) rather than silently no-oped, so the shared web UI
/// can explain itself.</summary>
public interface IClientPlatform
{
    /// <summary>Human-readable platform name for log lines and error messages ("Linux", "macOS").</summary>
    string Name { get; }

    /// <summary>Announced once per connect attempt (and again for every auto-reconnect) BEFORE anything is installed:
    /// the full session shape the engine is about to build. Default no-op — platforms whose kernel steps are independent
    /// syscalls never care. Single-shot platforms (Android's VpnService.Builder bakes address + routes + DNS servers at
    /// <c>Establish()</c>) read this to decide everything they must bake when the TUN finally materializes in
    /// <see cref="ConfigureInterface"/>.<br/>Plan android-web-ui-parity task 05: added because Engine derived
    /// full-tunnel-ness (<c>!ExitNode</c>) and the effective DNS mode internally while a one-shot
    /// platform had no way to learn them before its single establish.<br/>Plan degrade-system-dns-at-establish #137:
    /// <paramref name="p"/> carries the EFFECTIVE (post-degrade) DNS mode and <paramref name="dohProviders"/> is the
    /// engine's survivor list WITH its connect-time pins — DoH entries resolved, dead hosts already dropped, plain
    /// entries carrying their endpoint; null whenever the effective mode is not forwarding. This is the ONE source of
    /// survivors/pins: a one-shot platform bakes exactly this and never pre-resolves providers itself, so a session
    /// the engine degraded to system (every DoH host dead at pre-resolution) bakes no DNS server and no responder.<br/>
    /// Plan android-dns-observation #160: <paramref name="onObservedAnswer"/> is the session's DNS observation sink —
    /// question name, the A-record IPs, the longest A TTL. A platform whose resolver answers OUTSIDE the engine's
    /// loopback server (Android answers the phone on the tunnel fd) calls it with every forwarded answer so those
    /// answers reach the session's IP→domain map, exactly like the desktop <c>DnsServer</c> hook; the engine gates
    /// recording on the live observation wish, so the platform just forwards answers whenever its resolver produces
    /// them. Desktops ignore the parameter (their resolver is the engine's own).</summary>
    void AnnounceConnect(IdNet.Client.Tunnel.ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)
    { }

    /// <summary>The hook Engine hands to <c>MeshNode.Options.ProtectSocket</c>: exempt one of THIS session's own sockets
    /// from the tunnel it just created, called before each control/data connect (Android: <c>VpnService.protect(fd)</c>
    /// keeps idnet's traffic out of its own tunnel route). Null (default) = nothing to do — desktops escape their tunnel
    /// by other means (SO_MARK / table carve-outs), so Engine passes exactly what it passed before this member existed.</summary>
    Func<System.Net.Sockets.Socket, bool>? SocketProtector => null;

    /// <summary>Create the OS TUN device. Throws with an actionable message (missing privileges, no driver).</summary>
    ITun CreateTun();

    /// <summary>Address the TUN and route the overlay subnet through it. <paramref name="ipv6"/> /
    /// <paramref name="subnetIpv6"/> (spec #639) carry the node's /128 overlay IPv6 and the network's UULA /48 —
    /// null against an old (v4-only) server: the platform then installs its v4 half exactly as before and skips
    /// the v6 address/route.</summary>
    void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null);

    /// <summary>Route ALL non-idnet traffic through the mesh's exit gateway. Throws on failure — the engine then
    /// tears the routing down again and keeps the tunnel up (only mesh traffic routed) rather than failing the connect.</summary>
    void SetupFullTunnel(TunnelRouting routing);

    /// <summary>Undo <see cref="SetupFullTunnel"/> (best effort, never throws).</summary>
    void TeardownFullTunnel(TunnelRouting routing);

    /// <summary>Re-establish the route that lets idnet's OWN control traffic leave (issue #177): the server escape the
    /// desktop full tunnels carve out of their own split defaults. The engine awaits this immediately before every
    /// control-plane re-dial, so a network handover that stranded the escape on a dead gateway stops being a permanent
    /// FM2 self-DoS. Best-effort by contract: never throw, do nothing when no full-tunnel escape is installed (the
    /// platform's own session context decides). Linux needs none — its escape is a fwmark rule that no handover
    /// invalidates; Android reruns its whole VPN config per network change. Default no-op.</summary>
    void RefreshControlEscape() { }

    /// <summary>Deliver OS network-change notifications (issue #177): call <paramref name="onChange"/> whenever the
    /// machine's networking changed underneath the session (interface flap, gateway swap, Wi-Fi↔Ethernet). The HOST
    /// debounces (events burst) and reacts with an immediate control re-dial — <see cref="RefreshControlEscape"/> runs
    /// at that dial, so the pair heals the handover self-loop. Best-effort by contract: never throw, may simply never
    /// call (no OS mechanism, or the watch failed to start — the dead-link deadline stays the fallback). Default: never
    /// fires — Linux needs nothing (fwmark escape survives handovers) and Android gets the same from its VpnService
    /// callbacks, so only the desktop monitors implement this.</summary>
    void WatchNetworkChanges(Action onChange) { }

    /// <summary>Why this platform cannot run as a mesh exit node, or null when it can.</summary>
    string? ExitNodeUnsupported { get; }

    /// <summary>Enable forwarding + NAT for the overlay space (only called when <see cref="ExitNodeUnsupported"/> is null).</summary>
    void SetupExitNodeNat();

    /// <summary>Undo <see cref="SetupExitNodeNat"/> (#247): the exit role's NAT host state must not outlive the role —
    /// an exit-role session's teardown runs it (every end path), and the Linux uninstaller reuses it. Best effort by
    /// contract: never throws; absent chains read as success (idempotent). Default no-op — Windows/Droid refuse the
    /// exit role by name, so they never own this state; Linux deletes the IDNET/IDFWD chains, macOS removes the pf nat.</summary>
    void TeardownExitNodeNat() { }

    /// <summary>Redirect this host's own DNS traffic (udp/tcp 53) to the local DoH resolver port, so per-domain exit routing can
    /// observe what the machine resolves (plan exit-node-domain-rules). Called only while dns-forwarding is active and a live
    /// resolver exists. Throws on failure — the engine degrades the session to system DNS.</summary>
    /// <param name="serverAddress">The loopback address the local resolver ACTUALLY holds (plan
    /// windows-exit-rules-dns-observation): Windows' adapter-DNS override writes server addresses — no ports — so when
    /// the :53 bind-fallback chain moved the resolver onto a marker alias (127.0.0.54-58), the override must point the
    /// adapters at THAT address instead of assuming 127.0.0.1. Null = the platform's default (loopback). Linux/macOS
    /// ignore it: their kernel redirections match udp/tcp 53 whatever address the resolver bound.</param>
    void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null);

    /// <summary><see cref="SetupDnsRedirect"/> with the plain-forwarder loop guard (plan dns-forwarding #135): the redirect
    /// must NOT touch queries leaving the fixed source-port range a plain client binds — macOS pf says so as a <c>no rdr</c>
    /// rule ahead of the bare <c>rdr</c> (pf has no <c>!</c> port negation) — so a plain entry aimed at a loopback resolver
    /// escapes instead of looping back into the redirection. The default is
    /// the plain install — Linux (SO_MARK escape) and Windows (per-adapter override) never see this distinction, and
    /// Android answers on the tunnel fd; only macOS carries an escape-capable redirect.</summary>
    void SetupDnsRedirectWithPlainEscape(int localPort, IPAddress? serverAddress = null) => SetupDnsRedirect(localPort, serverAddress);

    /// <summary>Undo <see cref="SetupDnsRedirect"/> (best effort, never throws) — session teardown; crash recovery goes through
    /// <see cref="CleanupRouting"/>.</summary>
    void TeardownDnsRedirect();

    /// <summary>Whether <see cref="SetupDnsRedirect"/> points THIS MACHINE'S OWN resolver at the loopback resolver — the
    /// active network service's DNS list on macOS (spec #322) — instead of translating packets in the kernel. A service's
    /// DNS list carries no port, so such a platform needs the resolver on loopback <c>:53</c>, and the only honest proof
    /// is a query through the OS's own resolver (<see cref="IdNet.Client.Tunnel.Engine"/>'s system-path probe), not #312's
    /// loopback-stub dial. Default false: Windows' adapter override, Linux's nft redirect and Android's responder answer
    /// on the tunnel fd keep their own proofs (the install itself).</summary>
    bool DnsRedirectUsesSystemResolver => false;

    /// <summary>The DNS servers this machine's operating system currently uses (plan system-dns #167) — the
    /// <c>system</c> forwarder entry expands into these at connect, and the DNS page shows them. Default empty = the
    /// platform cannot know (refuse-by-name convention, said by absence). NEVER throws: "could not detect" is the empty
    /// list. Implementations should cache briefly — the web UI re-reads this on every routing fetch, and detection can
    /// cost a helper process (<c>resolvectl</c>, <c>scutil</c>).</summary>
    IReadOnlyList<SystemDnsServer> DetectSystemDns() => [];

    // ---- local exit node: per-destination routing (plan local-exit-node) ------------------------------------
    // The kernel decides PER DESTINATION IP whether traffic leaves via this machine's own internet or enters the tunnel,
    // driven by what DNS observation has seen. A platform without dynamic route management refuses by name — the engine
    // then degrades to plain mesh routing instead of dead-ending the host's internet.

    /// <summary>Why this platform cannot do per-destination local-exit routing (dynamic bypass/into-tunnel routes), or null when it can.</summary>
    string? LocalExitUnsupported { get; }

    /// <summary>Why this host cannot see the names the routing table's domain rows steer by (plan internet-filter #161 read through plan one-routing-table #283): the platform's tunnel
    /// has no DNS visibility to map IPs back to names, so only the IP/CIDR part can be enforced there. Default null — the desktop
    /// hosts observe names through the session resolver. While it is set the reason mirrors to <c>/api/state.platform.filterDomainsReason</c>
    /// only: the retired filter request is gone, and <c>PUT /api/routing</c> answers no 400 from this flag — its platform-side refusals
    /// are the app-row ones (block/local/path).</summary>
    string? FilterDomainsUnsupported => null;

    /// <summary>The LOCAL-default session base: a full tunnel MINUS the global default-via-tunnel — everything exits directly,
    /// only per-destination into-tunnel routes enter the mesh. Throws on failure like <see cref="SetupFullTunnel"/>.</summary>
    void SetupLocalExitBase(TunnelRouting routing);

    /// <summary>Add ONLY the global default-via-tunnel piece of a full tunnel (plus whatever loop-avoidance it needs), so a live
    /// session can switch local-default → full-tunnel without reconnecting. Uses this instance's current session context — call only
    /// while connected, after <see cref="SetupFullTunnel"/> or <see cref="SetupLocalExitBase"/> ran. Throws on failure.</summary>
    void InstallGlobalTunnelDefault();

    /// <summary>Remove ONLY the global default-via-tunnel piece — the reverse live switch (full-tunnel → local-default). Best effort, never throws.</summary>
    void RemoveGlobalTunnelDefault();

    /// <summary>Add a per-destination route so traffic to this IP leaves via the physical interface instead of the mesh — TUN-default mode, for domains whose rule says local. Idempotent; throws on failure (the caller retries on its next change).</summary>
    void AddDirectRoute(IPAddress destination);

    /// <summary>Add a per-destination route so traffic to this IP enters the tunnel — LOCAL-default mode, for domains whose rule names a real node. Idempotent; throws on failure.</summary>
    void AddTunnelRoute(IPAddress destination);

    /// <summary>Remove one of each (best effort, never throws) — session teardown and crash recovery go through these too.</summary>
    void RemoveDirectRoute(IPAddress destination);
    void RemoveTunnelRoute(IPAddress destination);

    /// <summary>Add a PREFIX route sending a whole CIDR into the tunnel — LOCAL-default mode, for ip rows
    /// that name a real node (issue #622). <paramref name="cidr"/> is the canonical "a.b.c.d/prefix". Idempotent
    /// (delete-then-add); throws on failure (the router retries on its next change).</summary>
    void AddTunnelPrefixRoute(string cidr);

    /// <summary>Remove one (best effort, never throws) — session teardown and crash recovery go through it too.</summary>
    void RemoveTunnelPrefixRoute(string cidr);

    /// <summary>Allow this IP through the platform's leak guard (spec #373): the per-destination guard allow-list half of a
    /// DIRECT carve-out — without it the guard's catch-all DROP kills the very traffic the per-destination route above sends
    /// out this device. Idempotent (the platform's rule add is check-then-add); throws on failure (the caller retries on its
    /// next change). Default no-op: a platform without a desktop leak guard keeps the seam inert — Android's VpnService
    /// guard has no per-destination router at all (<see cref="LocalExitUnsupported"/> refuses the whole owner there).</summary>
    void AddCarveAllow(IPAddress destination) { }

    /// <summary>Remove the carve-out allow again (best effort, never throws) — session teardown and crash recovery go through these too.</summary>
    void RemoveCarveAllow(IPAddress destination) { }

    /// <summary>Make the platform's dynamic carve-out allow surface EXACTLY <paramref name="destinations"/> (spec
    /// #373): the leak guard's arm/refresh re-syncs it from the router's applied direct set, so the allows equal the
    /// routes at every stable point. macOS needs it — pf's runtime-table membership across the guard anchor's reload
    /// is not guaranteed; a platform whose carve surface outlives its own guard refresh (Linux' IDNETCARVE chains)
    /// keeps the default no-op. Throws on a failed add — the caller logs it and the next refresh retries.</summary>
    void ResyncCarveAllows(IReadOnlyList<IPAddress> destinations) { }

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: remove whatever routing/DNS state a killed
    /// process may have left behind (incl. per-destination local-exit routes).
    /// <b>On the desktop platforms it never lifts the leak guard</b> (spec #319 — Android sits outside that spec's
    /// scope, and its implementation closes the guard-stub interface along with the rest): the block belongs to a
    /// standing connect desire, and every
    /// automatic drain — the service start's, this command's own routing half — must keep it; only the manual
    /// <c>cleanup-routing</c> removes it, through <see cref="CleanupLeakGuardDebris"/> (or an explicit Disconnect).</summary>
    void CleanupRouting();

    /// <summary>The leak-guard half of the manual <c>cleanup-routing</c> remedy (spec #319): remove the OS egress block
    /// a guarded run left behind — the guard's own debris removal, deliberately NOT part of <see cref="CleanupRouting"/>
    /// so the service stop hook and the start-time drain never lift a block a standing desire still owns.
    /// Best-effort by the <see cref="ILeakGuard.Remove"/> contract, never throws. Default: the platform's own
    /// <see cref="ILeakGuard"/> seam when it has one, nothing when it does not.</summary>
    void CleanupLeakGuardDebris() => (this as ILeakGuard)?.Remove();

    /// <summary>The verification the <c>cleanup-routing</c> command runs right after <see cref="CleanupRouting"/>: true when the
    /// markers this product owns (idnet's <c>ip rule</c> priority slots, its named iptables chains) are still present — a
    /// best-effort teardown that was NOT permitted (typical unprivileged run) must surface as an error naming sudo, not as
    /// "removed.". Must not throw; a probe that cannot run reads as clean. Default false — only Linux re-reads the kernel
    /// (<see cref="IdNet.Core.Net.NetConfig.RoutingLeftoversPresent"/>); Mac/Windows/Droid keep today's unconditional success.</summary>
    bool RoutingLeftoversPresent() => false;

    /// <summary>The same verification with the leak-guard chains made optional (spec #319): a <c>cleanup-routing
    /// --keep-leak-guard</c> run leaves the guard chains ON PURPOSE, so its probe must not count
    /// <see cref="IdNet.Core.Net.LeakGuard.Chain"/>/<see cref="IdNet.Core.Net.LeakGuard.ChainV6"/> (or the rotation
    /// slots' substring twins) as leftovers. Default forwards to the <see cref="RoutingLeftoversPresent()"/> probe so
    /// every platform keeps one verdict until it learns the flag.</summary>
    bool RoutingLeftoversPresent(bool includeLeakGuard = true) => RoutingLeftoversPresent();

    /// <summary>Why the network settings reset cannot run here (non-desktop host or missing elevation), or null when it
    /// can (spec #337). The reset itself is the one shared sequence in <c>IdNet.Client.App.NetworkReset</c> — the CLI's
    /// <c>cleanup-routing</c> and the web action both run it — so this answer is what keeps a phone or an unprivileged
    /// process from being offered a remedy that would silently remove nothing. Default null: a platform with no host
    /// routing state of its own has nothing to refuse.</summary>
    string? NetworkResetUnavailableReason => null;

    /// <summary>True when this process IS the installed OS service — systemd/launchd start (Linux/macOS: parent PID 1)
    /// or the Windows SCM dispatcher (spec #319). The start-time routing drain keys on this so a service start drains
    /// its state even after #277 scrubbed the <c>--config</c> argument; an interactive start never does (it must not
    /// tear down a live service's state). Default false — the plain desktop run, and every test fake.</summary>
    bool IsServiceProcess => false;

    // ---- per-app exit nodes (plan traffic-rules-app-groups) ---------------------------------------------------

    /// <summary>Why this host cannot send an app group's traffic through the group's own exit node, or null when it can (Linux on
    /// cgroup v2, Android 10+ — the app's gateway rides the data path there). Without it app groups still take "this device" or
    /// "not chosen" (follow the Connection page target), and a saved group need not name a gateway. Default: not available — Windows,
    /// macOS and test fakes select no apps at all. Mirrored to <c>/api/state.platform.appExitNodes</c> / <c>appExitNodesReason</c>.</summary>
    string? AppExitNodesUnsupported => "choosing an exit node per app is not available on this platform";

    /// <summary>How many SNAT port slots this host's data path gives one app session (spec #370): Linux on cgroup v2 answers
    /// <see cref="IdNet.Core.Net.Rt.AppSlots"/> − 1 (15 — slot 0 is the no-node range); every other platform answers null — its
    /// per-flow gateway does not consume port slots (Android's owner-uid lookup, the desktops' socket-owner resolvers). A host
    /// capability, not a session state: it answers while idle too, so the SPA's draft-time capacity advisory works before any
    /// connect. Mirrored to <c>/api/state.platform.appExitNodeSlots</c> while the app list works.</summary>
    int? AppExitNodeSlots => null;

    /// <summary>The node ids that got no port slot in the LIVE app session (spec #370) — only a hand-edited <c>routing.json</c>
    /// naming more nodes than <see cref="AppExitNodeSlots"/> gets there; null when there is no app session (idle or a non-app-mode
    /// host). Mirrored to <c>/api/state.appSlotOverflow</c>; the SPA shows the overflow banner and per-row markers from it.</summary>
    IReadOnlyList<string>? AppFlowSlotOverflow => null;

    /// <summary>Why this host cannot ENFORCE an <c>app → block</c> row, or null when it can (plan refuse-app-block-on-linux #285). A
    /// refusal needs the per-flow app identity to aim at: a host that names every flow (Android's owner-uid lookup, the desktop
    /// socket-owner resolvers) answers null; a host whose data path marks flows without ever naming them (Linux's cgroup-v2 kernel
    /// split — SNAT slots, no flow identity, no drop slot) names why. Default: the <see cref="AppExitNodesUnsupported"/> answer with
    /// the block-specific tail — a platform that cannot carry an app to its exit node cannot carry a refusal to it either. While it
    /// is set <c>PUT /api/routing</c> and <c>POST /api/routing/check</c> refuse the row and <c>GET /api/routing</c> mirrors it as
    /// <c>appBlockReason</c> (the SPA disables the action with the reason as hint).</summary>
    string? AppBlockUnsupported => AppExitNodesUnsupported is { } noFlowIdentity
        ? $"{noFlowIdentity} — and a “block” row for an app needs exactly that flow identity"
        : null;

    /// <summary>Why an app group cannot send its apps directly out "this device" (<c>local</c>) on this host, or null when it can
    /// (plan macos-app-groups). Default null — Linux (cgroup v2: the group's apps never enter the TUN) and Android (excluded from the
    /// tunnel) are unchanged; macOS phase 1 names what is missing. A host whose app list works mirrors it to
    /// <c>/api/state.platform.appLocal</c> / <c>appLocalReason</c>, and <c>PUT /api/routing</c> refuses an app group whose gateway is
    /// <c>local</c> while it is set. Lives here next to <see cref="AppExitNodesUnsupported"/> for the same reason: Android is not an
    /// <c>IAppSplitTunnel</c>.</summary>
    string? AppLocalUnsupported => null;

    /// <summary>Whether an app id may be an absolute executable path (plan macos-app-groups: macOS CLI tools have no bundle id). Default
    /// false — Linux and Android ids are desktop-file / package names; <c>PUT /api/routing</c> refuses an app id starting with
    /// <c>/</c> on such a host. Mirrored to <c>/api/state.platform.appPaths</c> while the app list works.</summary>
    bool AppPaths => false;

    /// <summary>This host's canonical form of an app id (plan macos-app-groups — macOS resolves an executable path with
    /// <c>realpath</c>, so a symlinked tool and its target are one app). Called for every (trimmed, non-empty) app id of an incoming
    /// <c>exitNodes.apps</c> PUT before anything is written: the returned <c>Id</c> is what is stored (and what duplicates are
    /// detected on); a non-null <c>Error</c> is the PUT's 400 message and nothing is saved. Default: the id unchanged.</summary>
    (string? Id, string? Error) NormalizeAppId(string id) => (id, null);

    // ---- self-update: install a verified artifact over this process's own executable (plan client-auto-update) ---

    /// <summary>The install + restart half of a self-update (plan client-auto-update): replace this process's own executable with the hash-verified artifact at <paramref name="stagedFile"/> and bring the new version back up. Linux/macOS write `<exe>.new` next to the install path, chmod it 0755 and rename over the original — atomic on one filesystem, so a crash never leaves a half-written binary; Windows renames the running exe aside to `<exe>.old` (deleted at the next start) and copies under the original name. The restart goes through the service manager when this machine runs as one — systemd `restart <basename>.service`, launchd `kickstart -k system/network.idnet.mac`, or a stop/start of the <c>idnet-client-win</c> service — otherwise the new binary is re-exec'd/relaunched with exactly the args that started this process. Returns null once installed and the restart triggered (the old instance exits itself, so nothing must follow a successful call); non-null = human-readable actionable error when the install path cannot be written by this user (names what's missing + points at the latest release at https://github.com/idchrono/id-network/releases/latest) — surfaced verbatim by the web layer.</summary>
    Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct);

    // ---- service install/uninstall (spec #215) ---------------------------------------------------------------

    /// <summary>Installs this binary as the OS service, or updates the existing install in place (spec #215): a fresh
    /// install copies the executable to the platform's canonical path, writes the unit/plist/service definition from the
    /// shared renderers, registers and starts it; an existing service is stopped, its binary atomically replaced and the
    /// service started again — its unit/service arguments are deliberately NOT rewritten, so a hand-pinned
    /// <c>--web</c>/<c>--exit-node</c>/<c>--config</c> survives an update. Never downgrades (older binaries refuse unless
    /// <see cref="ServiceInstallOptions.Force"/>); <see cref="ServiceInstallOptions.DryRun"/> prints the plan and touches
    /// nothing; a non-root/non-admin run refuses. Default: this platform cannot self-install.</summary>
    Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions options, CancellationToken ct) =>
        Task.FromResult(ServiceInstallResult.Fail($"{Name} cannot install a service — install it manually from the latest release at https://github.com/idchrono/id-network/releases/latest"));

    /// <summary>Removes the service and its executable, keeping the client's state unless
    /// <see cref="ServiceUninstallOptions.PurgeData"/> is set (spec #215).</summary>
    Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions options, CancellationToken ct) =>
        Task.FromResult(ServiceInstallResult.Fail($"{Name} cannot uninstall a service — remove it manually"));

    /// <summary>#277: removes the one-time <c>--config</c> bootstrap argument from this platform's persisted service
    /// artifact (systemd unit / launchd plist / <c>service-args.json</c>) once its join token has been consumed by the
    /// first successful import — the token is single-use with a 10-minute TTL, and a standing artifact must not carry a
    /// claimable or burnable one. Best-effort by contract: never throws; a missing/unreadable artifact, a missing
    /// <c>--config</c> or any IO/process failure is a silent no-op. Default: nothing persists here (desktop, tests).</summary>
    void ScrubBootstrapArgs() { }

    /// <summary>Spec #319: converge this platform's installed service artifacts onto the shape THIS binary expects —
    /// e.g. a systemd unit installed by an older build whose <c>ExecStopPost</c> line predates the current command
    /// contract. The service start calls it right before its routing drain, under the same
    /// <see cref="IsServiceProcess"/> gate; a running service migrating its own unit is the point. Best-effort by
    /// contract: never throws, foreign or hand-edited artifacts stay untouched. Default no-op — only Linux has
    /// artifacts to migrate today.</summary>
    void ConvergeServiceArtifacts() { }

    // ---- leak-guard opt-in (issue #490) ----------------------------------------------------------------------------

    /// <summary>True when this host's leak guard cannot be switched OFF — the OS block IS the tunnel mechanism itself
    /// (Android's blocking <c>VpnService</c> + black-hole stub), so "off by default" has no meaning there, Connect always
    /// arms regardless of <c>routing.json</c>'s <c>leakGuard</c> value, and the SPA hides the toggle. Desktops
    /// (Linux/macOS/Windows) and OpenWrt keep the default false: the guard is opt-in and the toggle renders.
    /// Mirrored to the UI as <c>/api/state.platform.leakGuard</c> (<c>leakGuardReason</c> explains the absent toggle).</summary>
    bool LeakGuardAlwaysOn => false;
}

/// <summary>The platform used when a <see cref="DesktopApp"/> is built without one — tests and any host that only
/// drives the profile/web surface. Every kernel-touching member refuses by name instead of no-oping, so a binary
/// that forgot to pass its real platform fails loudly on the first connect rather than pretending to work.</summary>
public sealed class NoClientPlatform : IClientPlatform
{
    public static readonly NoClientPlatform Instance = new();
    private NoClientPlatform() { }

    private const string Reason = "no platform layer is wired into this process";

    public string Name => "none";
    public ITun CreateTun() => throw new PlatformNotSupportedException(Reason);
    public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException(Reason);
    public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException(Reason);
    public void TeardownFullTunnel(TunnelRouting routing) { }
    public string? ExitNodeUnsupported => Reason;
    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(Reason);
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new PlatformNotSupportedException(Reason);
    public void TeardownDnsRedirect() { } // nothing was ever installed — best-effort by contract
    public string? LocalExitUnsupported => Reason;
    public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException(Reason);
    public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException(Reason);
    public void RemoveGlobalTunnelDefault() { } // nothing was ever installed — best-effort by contract
    public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException(Reason);
    public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException(Reason);
    public void RemoveDirectRoute(IPAddress destination) { }
    public void RemoveTunnelRoute(IPAddress destination) { }
    public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException(Reason);
    public void RemoveTunnelPrefixRoute(string cidr) { }
    public void CleanupRouting() { }
    public string? NetworkResetUnavailableReason => Reason;
    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException(Reason); // refuses by name like its other kernel-touching members — a host without a platform cannot replace itself
}
