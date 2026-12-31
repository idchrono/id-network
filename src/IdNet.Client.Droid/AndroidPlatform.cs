// The OS layer letting Core's Engine drive an Android session through the SAME lifecycle as Linux/macOS (task 05 spike,
// productionized in task 07): AppHost creates THE one instance at startup and hands it to DesktopApp/Engine; whichever
// IdNetVpnService instance currently hosts the tunnel Attach()es itself onto this object (the VpnService is needed only
// for Builder.Establish + Protect), so a service restart re-binds without rebuilding the app or its engine.
//
// Semantics are translated one-for-one from IdNetVpnService.ConnectAsync (the hardened reference implementation):
//   CreateTun            → DeferredTun (registration runs against it while writes buffer)
//   ConfigureInterface   → the ONE-SHOT VpnService.Builder.Establish(): address /prefix + overlay route baked here
//                          because Android cannot add them later; a second call with a different IP = overlay-IP
//                          reassignment → fresh Establish + DeferredTun.Swap (the service tore down and rebuilt whole;
//                          swapping keeps the mesh node alive — strictly better, same fd-replacement trick the DNS
//                          rebuild used pre-Engine).
//   SetupFullTunnel      → already baked at establish: default route minus local subnets as disallowed routes, decided
//                          up-front from AnnounceConnect (full tunnel = !ExitNode, Engine's own formula).
//   DNS shape            → also decided up-front: AnnounceConnect carries the EFFECTIVE dns mode + the engine's survivor
//                          list with its connect-time pins (plan degrade-system-dns-at-establish #137) — Establish bakes
//                          exactly that and pre-resolves nothing itself (one policy; a degraded session bakes no carrier).
//   Protect              → SocketProtector → MeshNode.Options.ProtectSocket (new OS-neutral hook on IClientPlatform).
//   Install/RemoveDns    → SetupDnsRedirect/TeardownDnsRedirect: dns-forwarding is answered ON THE TUNNEL FD by
//                          TunDnsResponder exactly like the service does (AddDnsServer("127.0.0.1") baked at
//                          establish); the platform-side "redirect" is therefore just bookkeeping once established.
//   self-test watchdog   → mirrors StartTunSelfTest (30 s cadence, 3 s probe, two strikes) INSIDE this class; two
//                          strikes kill the fd so Engine's generic pump-death auto-reconnect rebuilds the session —
//                          no per-platform reconnect fork in Engine (dead-on-arrival converges there too: a pump that
//                          dies right after attach exits, and WatchForTunnelDeath arms the bounded loop).
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Android.App;
using Android.Net;
using Android.OS;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using OperationCanceledException = System.OperationCanceledException;
using Uri = System.Uri;

namespace IdNet.Client.Droid;

/// <summary>The Android OS layer of <see cref="Engine"/>: everything kernel-shaped goes through one
/// <c>VpnService.Builder.Establish()</c> per interface generation, wrapped in <see cref="DeferredTun"/> +
/// <see cref="TunSelfTest"/>, with sockets exempted via <c>VpnService.Protect</c>. On Android 10+ also the per-flow app gateway
/// (<see cref="IAppFlowIdentities"/>, plan traffic-rules-app-groups under plan one-routing-table #283): which APP a new flow belongs to — the one table decides what it does.
/// Plan android-leak-guard (#126): also the platform half of the leak guard (<see cref="ILeakGuard"/>) — while the connect
/// desire stands a BLOCKING tunnel always owns the default route: the live session interface while it lasts, a minimal
/// black-hole stub in between sessions, so a handover, a dead tunnel or an exhausted budget never hands the phone a plain
/// physical route (the desktop block translated to VpnService mechanics — no firewall, no root).</summary>
public sealed class AndroidPlatform : IClientPlatform, IAppFlowIdentities, ILeakGuard
{
    private readonly object _gate = new();
    private readonly AppFlowGatewayResolver? _flowGateways; // plan traffic-rules-app-groups step 6.4: Android 10+ only (the owner lookup is API 29) — null = no flow has an app opinion
    private VpnService? _service;               // the LIVE foreground-service instance while the tunnel lives (late-attached: activities may init the app long before any service exists)

    private ConnectParams? _announced;      // the session shape announced before CreateTun — what Establish bakes
    private IReadOnlyList<DnsForwarder.Provider>? _announcedDns; // plan degrade-system-dns-at-establish #137: the engine's survivor list WITH pins (DoH resolved, dead hosts dropped, plain entries carrying their endpoint) — the only DNS shape Establish knows
    private Action<string, IReadOnlyList<IPAddress>, int>? _announcedAnswer; // plan android-dns-observation #160: the session's observation sink — wired into the on-fd responder's answer hook at Establish (the engine gates recording on the live wish)
    private DeferredTun? _deferred;         // this session's TUN stand-in (created by CreateTun)
    private ParcelFileDescriptor? _pfd;     // the live tunnel fd (null between sessions); closing it tears the interface down
    private AndroidTun? _tun;               // current inner device behind the probe wrapper (responder writes land here)
    private TunSelfTest? _probe;            // attached/swapped into _deferred while a session lives
    private IPAddress? _establishedIp;      // address baked into the CURRENT interface generation (reassignment baseline)
    private IPAddress? _establishedIpv6;    // spec #639: the /128 overlay IPv6 baked into the CURRENT generation — the v6 reassignment baseline
    private IPAddress? _dnsCarrier;         // address dns-forwarding pointed the resolver at (loopback, or a carrier IP on loopback-rejecting devices)
    private volatile TunDnsResponder? _dns; // dns-forwarding responder answering on the tunnel fd (only when mode=doh at establish)
    private bool _dnsRedirectInstalled;     // bookkeeping for Setup/TeardownDnsRedirect as Engine sees them
    private CancellationTokenSource? _selfTestCts;
    private bool _guardArmed;               // leak guard intent (plan android-leak-guard): Install → true, Remove → false; gates the stub and its resurrection
    private GuardPolicy? _guardPolicy;      // the policy the CURRENT arm was baked from — LAN re-exclusions for a stub re-bake
    private ParcelFileDescriptor? _guardPfd; // the black-hole stub's fd while it stands (null = no stub; a live session interface is then the block)

    /// <summary>Address for a stub baked before ANY session established (the Connect-press arm on a fresh app): link-local,
    /// never routable, never collides with the overlay or a LAN — the stub only needs an address to own the default route.</summary>
    private static readonly IPAddress GuardStubAddress = IPAddress.Parse("169.254.255.1");

    /// <summary>A platform built without a service is fully usable until a connect actually reaches Establish —
    /// AppHost constructs it at first activity start; IdNetVpnService.Attach()es before every RequestConnect. On Android 10+ it also
    /// builds the per-flow app resolver (<see cref="AppFor"/>, plan traffic-rules-app-groups step 6.4 under plan one-routing-table #283).</summary>
    public AndroidPlatform(VpnService? service = null)
    {
        _service = service;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            _flowGateways = new AppFlowGatewayResolver(FlowOwnerUid, PackagesForUid, () => AppRoutesProvider?.Invoke() ?? AppRoutes.Empty);
        }
    }

    /// <summary>Binds the currently running foreground service (its Protect + Builder back every OS touch).</summary>
    public void Attach(VpnService service)
    {
        lock (_gate)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }
    }

    /// <summary>Unbinds only the instance that still owns the binding — a replacement service that already attached must not be detached by the old one's OnDestroy.</summary>
    public void Detach(VpnService service)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_service, service))
            {
                _service = null;
            }
        }
    }


    /// <summary>The session's tunnel membership (plan traffic-rules-app-groups, <c>AppVpnMembership.For</c> over the routing.json app
    /// groups), read FRESH at every Establish so a mid-session edit lands on the next connect even when no service start interleaves
    /// it (auto-reconnect). EITHER <c>Allowed</c> — only these packages' traffic enters the tunnel (<c>AddAllowedApplication</c>, a
    /// per-app tunnel) — OR <c>Disallowed</c> — every app but these "this device" packages (<c>AddDisallowedApplication</c>); the builder
    /// refuses a mix. Both null (or no provider) = unrestricted.</summary>
    public Func<(IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Disallowed)>? VpnMembershipProvider { get; set; }

    private (IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Disallowed) VpnMembershipNow()
    {
        try { return VpnMembershipProvider?.Invoke() ?? default; }
        catch (Exception ex) { AppLog.Warn($"app groups unreadable ({ex.GetType().Name}: {ex.Message}) — treating the tunnel as unrestricted"); return default; }
    }

    /// <summary>Where the dns-forwarding resolver gets its mesh directory. The responder answers ON THIS platform's fd but
    /// the peer list belongs to Engine's node — AppHost wires the live closure over the engine's peers + own identity.
    /// Null falls back to a peers-only-empty directory (zone resolution dead, DoH still fine).</summary>
    public Func<MeshDeviceDirectory>? DeviceDirectoryFactory { get; set; }

    public string Name => "Android";

    public string? ExitNodeUnsupported => "a phone cannot NAT the mesh behind its mobile interface — run the exit role on Linux/macOS/Windows";

    public string? LocalExitUnsupported => "VpnService bakes routes at Establish time — Android has no per-destination route management without root";

    /// <summary>Spec #337: the network settings reset is a desktop remedy — the VpnService owns the tunnel's routes, so
    /// there is no host routing/firewall state for a web action to drain here.</summary>
    public string? NetworkResetUnavailableReason => NetworkResetWhy.DesktopOnly;

    /// <summary>Issue #490: the leak guard is always-on here — the block IS the blocking VpnService (a live session
    /// interface or the black-hole stub between sessions), there is no separate guard to switch off, so the SPA hides
    /// the toggle and Connect always arms regardless of <c>routing.json</c>'s <c>leakGuard</c> value.</summary>
    public bool LeakGuardAlwaysOn => true;

    // Plan internet-filter #161 shipped a v1 CIDR-only override here; #160's DNS observation removed it — dns-forwarding
    // sessions observe through the on-fd responder (see Establish's onForwardedAnswer) and the interface's default (null)
    // lets domain entries through the write gate like on every other platform.

    /// <summary>Plan traffic-rules-app-groups: a group's own exit node needs the flow-owner lookup
    /// (<c>ConnectivityManager.GetConnectionOwnerUid</c>, API 29) — Android 8–9 keep app groups without a node choice.</summary>
    public string? AppExitNodesUnsupported => Build.VERSION.SdkInt >= BuildVersionCodes.Q ? null : "choosing an exit node per app needs Android 10 or newer";

    // ---- session announcement + socket protection -------------------------------------------------------------

    /// <summary>Stores the session shape AND the engine's DoH survivors with their connect-time pins (plan
    /// degrade-system-dns-at-establish #137): the announced <c>DnsMode</c> is the EFFECTIVE one — a session whose DoH hosts
    /// all died at pre-resolution is announced as SYSTEM and its Establish bakes no carrier and no responder — and
    /// <paramref name="dohProviders"/> is the ONE source of the DNS shape this platform bakes: the platform pre-resolves
    /// nothing itself (the old own-resolve was a second, divergent policy — dead hosts parked with empty pins).
    /// Plan android-dns-observation #160: <paramref name="onObservedAnswer"/> is kept too — Establish hands it to the
    /// on-fd <see cref="TunDnsResponder"/> so the phone's forwarded answers reach the session's IP→domain map.</summary>
    public void AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)
    {
        lock (_gate)
        {
            _announced = p;
            _announcedDns = dohProviders;
            _announcedAnswer = onObservedAnswer;
        }
    }

    public Func<Socket, bool>? SocketProtector => ProtectSocket;

    private bool ProtectSocket(Socket s)
    {
        VpnService? svc; lock (_gate)
        {
            svc = _service;
        }

        if (svc is null)
        {
            return false; // no live service instance to ask — a session that reached this was established through one anyway
        }

        try { return svc.Protect((int)s.Handle); } catch { return false; } // same posture as the pre-Engine service's lambda
    }

    // ---- per-app exit nodes (plan traffic-rules-app-groups step 6.4) ------------------------------------------------

    /// <summary>The live session's app routes (<c>DesktopApp.SessionAppRoutes()</c>), set by AppHost and read by the owner lookup on
    /// every NEW flow — so a group's node change reaches new flows at once while open ones keep theirs. Null = no app routed.</summary>
    public Func<AppRoutes>? AppRoutesProvider { get; set; }

    /// <summary>The app a tunnelled flow belongs to. Android 10+ asks the system which app owns a NEW flow
    /// (<see cref="AppFlowGatewayResolver"/> holds all the logic and the per-flow cache); Android 8–9 have no owner lookup, so this
    /// answers null at once there (<see cref="AppExitNodesUnsupported"/> says why) and the usual exit pick decides. Plan
    /// one-routing-table #283: the ANSWER is the app — the table's own app rows decide whose node its traffic takes.</summary>
    public string? AppFor(FlowKey flow) => _flowGateways?.AppFor(flow);

    /// <summary>The uid owning the socket of <paramref name="flow"/>: <c>ConnectivityManager.getConnectionOwnerUid</c>, which answers the
    /// active tunnel app for connections on its own interface — local = the TUN packet's source (this session's tunnel address), remote = its
    /// destination. Null when the system knows no owner (<c>Process.INVALID_UID</c>); a refusal throws and the resolver logs it.
    /// JNI hygiene (the open SIGABRT bug, https://github.com/idchrono/id-network/issues/2): the four Java objects built here are
    /// ours and are disposed before returning; the ConnectivityManager is a system service the context caches, whose managed peer other
    /// code may share (IdNetVpnService keeps one) — disposing it would pull the reference from under them — so it is fetched per call
    /// and neither disposed nor stored. Nothing here keeps a Java reference past the call.</summary>
    [SupportedOSPlatform("android29.0")]
    private static int? FlowOwnerUid(FlowKey flow)
    {
        var cm = (ConnectivityManager?)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.ConnectivityService)
            ?? throw new InvalidOperationException("no ConnectivityManager");
        using var localIp = Java.Net.InetAddress.GetByAddress(Ipv4Cidr.FromUInt32(flow.SrcIp).GetAddressBytes()); // raw bytes: never a name lookup
        using var remoteIp = Java.Net.InetAddress.GetByAddress(Ipv4Cidr.FromUInt32(flow.DstIp).GetAddressBytes());
        using var local = new Java.Net.InetSocketAddress(localIp, flow.SrcPort);
        using var remote = new Java.Net.InetSocketAddress(remoteIp, flow.DstPort);
        var protocol = flow.Protocol == AppFlowGatewayResolver.IpProtoTcp
            ? global::Android.Systems.OsConstants.IpprotoTcp
            : global::Android.Systems.OsConstants.IpprotoUdp; // the resolver hands over TCP / UDP flows only
        var uid = cm.GetConnectionOwnerUid(protocol, local, remote);
        return uid == global::Android.OS.Process.InvalidUid ? null : uid;
    }

    /// <summary>The packages sharing <paramref name="uid"/>: <c>PackageManager.getPackagesForUid</c> (null → none; launcher apps — the
    /// ones the app picker offers — are visible through the manifest's launcher query). Same JNI posture: the app's PackageManager peer
    /// may be shared, so it is fetched per call and neither disposed nor stored; the binding copies the returned Java array into managed
    /// strings.</summary>
    private static IReadOnlyList<string> PackagesForUid(int uid) =>
        global::Android.App.Application.Context.PackageManager?.GetPackagesForUid(uid) ?? [];

    // ---- TUN lifecycle ------------------------------------------------------------------------------------------

    public ITun CreateTun()
    {
        lock (_gate)
        {
            // Defensive reset of any residue from a torn-down generation (engine disposes the tun it was handed, but
            // watchdogs and responders are OURS to stop). A live fd here would be a bug — closing it is also correct.
            StopSelfTest();
            DisposeDnsLocked("a new session starts");
            _tun = null; _probe = null; _pfd = null; _establishedIp = null; _establishedIpv6 = null; _dnsCarrier = null; _dnsRedirectInstalled = false; _dnsCarrier = null;
            var deferred = new DeferredTun("idnet");
            _deferred = deferred;
            return deferred;
        }
    }

    /// <summary>First call: bake address + routes (+ DNS) with one Establish and attach the real device under the
    /// probe wrapper. Later calls carrying a DIFFERENT ip are Engine's overlay-IP-reassignment watch: Android can only
    /// change an in-place tunnel address by establishing a fresh interface — Swap keeps the node (and its buffered plane) alive.
    /// <paramref name="ipv6"/> / <paramref name="subnetIpv6"/> (spec #639) carry the node's /128 overlay IPv6 and the
    /// network's UULA /48 — baked beside the v4 entries when the server assigned them (null = the v4-only bake).</summary>
    public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null)
    {
        lock (_gate)
        {
            if (_deferred is not { } deferred)
            {
                throw new InvalidOperationException("CreateTun was never called for this session");
            }

            if (_establishedIp is not null && _establishedIp.Equals(ip) && Equals(_establishedIpv6, ipv6))
            {
                return; // idempotent re-configure of the same addresses
            }

            bool reattach = _establishedIp is not null;
            if (reattach)
            {
                AppLog.Info($"overlay IP reassigned {_establishedIp} -> {ip} (v6 {_establishedIpv6?.ToString() ?? "none"} -> {ipv6?.ToString() ?? "none"}): re-establishing the tunnel interface (the only way Android changes it in place)");
            }

            Establish(deferred, ip, subnet, ipv6, subnetIpv6, reattach);
        }
    }

    private void Establish(DeferredTun deferred, IPAddress ip, string subnet, IPAddress? ipv6, string? subnetIpv6, bool reattach)
    {
        var p = _announced ?? throw new InvalidOperationException("AnnounceConnect never ran — refusing to guess the session shape");
        var service = _service ?? throw new InvalidOperationException("no live VpnService instance attached — connect must be requested while the foreground service runs");
        bool defaultRoute = !p.ExitNode; // Engine's own full-tunnel formula (ConnectCore: FullTunnel: !ExitNode)

        var builder = new VpnService.Builder(service)!;
        int prefix = NetConfig.Prefix(subnet);
        builder.SetSession("idnet")
            .AddAddress($"{ip}", prefix)
            .AddRoute(subnet.Split('/')[0], prefix);
        // Spec #639: the dual-stack halves bake beside the v4 entries — the /128 address, the /48 mesh route and
        // (full tunnel) the ::/0 catch-all. Empty against an old server: the v4-only bake stands, byte-identical.
        var v6 = VpnBake.OverlayV6Plan(ipv6, subnetIpv6, defaultRoute);
        foreach (var (address, addressPrefix) in v6.Addresses)
        {
            builder.AddAddress(address, addressPrefix);
        }

        foreach (var (route, routePrefix) in v6.Routes)
        {
            builder.AddRoute(route, routePrefix);
        }
        // The fd is non-blocking by default on Android and every connect died instantly before task-04 found this:
        // AndroidTun's reader assumes blocking reads (IdNetVpnService comment "netd wiring race was never a race").
        builder.SetBlocking(true);
        if (defaultRoute)
        {
            builder.AddRoute("0.0.0.0", 0); // capture everything else too
        }

        if (defaultRoute && p.LocalSubnets is { Count: > 0 })
        {
            foreach (var cidr in p.LocalSubnets)
            {
                try { builder.ExcludeRoute(new IpPrefix(Java.Net.InetAddress.GetByAddress(IPAddress.Parse(cidr.Split('/')[0]).GetAddressBytes()), (short)(cidr.Contains('/') ? int.Parse(cidr.Split('/')[1]) : 32))); }
                catch (Exception ex) { AppLog.Warn($"skipping local subnet {cidr}: {ex.Message}"); }
            }
        }

        // dns-forwarding (plan dns-two-mode-unification, mirrored from IdNetVpnService.ConnectAsync): the phone's resolver is
        // pointed at a resolver answered ON THE TUNNEL FD; foreign names go over DoH from protected sockets with the
        // providers pinned BEFORE the tunnel existed. System mode touches nothing. Engine forces exit-node
        // sessions to system DNS itself.
        // Plan degrade-system-dns-at-establish #137: what is baked here is exactly what the ENGINE settled on before it
        // announced — the effective mode (a session whose DoH hosts all failed pre-resolution is announced SYSTEM and
        // never enters this branch: no carrier, no responder — the old divergence left the phone's resolver pointing at a
        // zone-only responder and every foreign name SERVFAILed) and the survivor list WITH its connect-time pins. The
        // platform pre-resolves nothing: the old own-resolve was a second policy (dead hosts kept parked on empty pins)
        // and its reattach re-resolve ran while the old interface stood — the phone's resolver was our own responder, so
        // it read the responder's pin map back: the same pins, less truth. A reattach re-bakes the announced shape.
        TunDnsResponder? dns = null;
        IPAddress? carrier = null; // which address the resolver was actually pointed at (null = loopback or no doh)
        if (!p.ExitNode && p.DnsMode.IsForwarding())
        {
            List<DnsForwarder.Provider>? providers = _announcedDns is { Count: > 0 } announced ? [.. announced] : null;
            if (providers is null)
            {
                // Defensive: the engine never announces a forwarding mode with an empty list (that shape degrades to
                // system before the announce). Should it ever arrive — behave EXACTLY like system: no AddDnsServer,
                // no carrier, no responder. Nothing may point the phone at a dead chain.
                AppLog.Warn("dns: no usable provider in the announced list — the session keeps system DNS (no resolver redirection)");
            }
            else
            {
                // The responder answers provider hostnames from this pin map (recursion guard) — every entry arrived
                // pre-resolved by the engine; a plain entry carries its endpoint and no hostname, so it takes none.
                var hostPins = new Dictionary<string, IReadOnlyList<IPAddress>>();
                foreach (var pr in providers)
                {
                    if (pr.Endpoint is null && pr.Pins is { Count: > 0 } pins)
                    {
                        hostPins[new Uri(pr.Entry).Host] = pins;
                    }
                }

                // Device finding (task 05, Samsung SM-A307FN): this phone rejects loopback as a DNS server outright — BOTH
                // AddDnsServer overloads and addRoute("127.0.0.1",32) throw IllegalArgumentException("Bad address") from
                // android.net.VpnService.check, whatever order they are attempted in. Fallback ladder: try the canonical
                // loopback pointings, then carry the resolver on an unowned overlay address — TunDnsResponder was extended
                // with a carrierAddress so it claims queries aimed at it and replies FROM that exact address.
                bool Try(string what, Action act)
                {
                    try { act(); AppLog.Info($"dns carrier: {what} accepted"); return true; }
                    catch (Exception ex) { AppLog.Warn($"dns carrier: {what} rejected ({ex.GetType().Name}: {ex.Message})"); return false; }
                }
                Try("route 127.0.0.1/32", () => builder.AddRoute("127.0.0.1", 32)); // best effort either way
                if (!Try("resolver 127.0.0.1", () => builder.AddDnsServer("127.0.0.1")) &&                 // rung 1: canonical, the phone points at us on the tunnel fd
                    !Try("resolver 127.0.0.1 (InetAddress)", () => builder.AddDnsServer(Java.Net.InetAddress.GetByAddress(new byte[] { 127, 0, 0, 1 })!)))
                {
                    // Rung 2: carry the resolver on an UNOWNED address inside the overlay (/16 route already covers it):
                    // queries are then ordinary routed packets that land on the fd. Our OWN interface address does NOT work —
                    // the kernel's local table delivers those in-kernel and they never reach tun (verified on this device).
                    var carrierIp = CarrierAddress(ip, prefix);
                    if (Try($"resolver {carrierIp} (unowned overlay IP carries the resolver)", () => builder.AddDnsServer($"{carrierIp}")))
                    {
                        carrier = carrierIp;
                    }
                    else
                    {
                        AppLog.Error("dns carrier: no usable DNS pointing on this device — dns-forwarding session will have no system resolver");
                    }
                }

                // The shared forwarder (plan dns-doh-failover-cache): the whole ordered provider list, each provider's egress
                // through its OWN protected-socket client; the responder answers every provider host from the pin map.
                var forwarder = new DnsForwarder(
                    providers,
                    m => AppLog.Debug($"[dns] {m}"),
                    (p2, d) => p2.Endpoint is { } ep // BOTH transports leave through protected sockets — plain UDP/TCP included (plan dns-forwarding #135)
                        ? new PlainDnsClient(ep, TimeSpan.FromSeconds(5), retries: 2, useSocketMark: false, d, protectSocket: ProtectSocket)
                        : new DohClient(p2.Entry, TimeSpan.FromSeconds(5), retries: 2, useSocketMark: false,
                            d, protectSocket: ProtectSocket, pinnedAddresses: p2.Pins));
                dns = new TunDnsResponder(
                    DeviceDirectoryFactory?.Invoke() ?? new MeshDeviceDirectory(() => []),
                    forwarder,
                    pkt => { var t = _tun; if (t is not null) { try { t.Write(pkt); } catch { /* tunnel gone */ } } }, // reads THIS field live so a Swap keeps working
                    providerPins: hostPins, m => AppLog.Debug($"[dns] {m}"), carrierAddress: carrier,
                    onForwardedAnswer: _announcedAnswer); // plan android-dns-observation #160: forwarded answers reach the session's IP→domain map through the engine's sink (the sink itself gates on the live observation wish — a session with no wish records nothing)
            }
        }

        var (allowedApps, disallowedApps) = VpnMembershipNow(); // fresh per establish — routing.json edits land without needing a service restart
        if (allowedApps is { Count: > 0 })
        {
            foreach (var pkg in allowedApps)
            {
                try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Warn($"skipping app {pkg}: {ex.Message}"); }
            }

            AppLog.Info($"app allowlist baked: only these {allowedApps.Count} apps enter the tunnel ({string.Join(", ", allowedApps)}) — everything else keeps direct egress");
        }
        else if (disallowedApps is { Count: > 0 }) // never both: the builder throws on a mix of allowed and disallowed apps
        {
            // Plan traffic-rules-app-groups: "this device" apps leave outside the tunnel. idnet itself always stays inside — the
            // tunnel self-test and the on-fd resolver must keep seeing its own traffic.
            var ownPackage = service.PackageName;
            var excluded = new List<string>();
            foreach (var pkg in disallowedApps)
            {
                if (pkg == ownPackage)
                {
                    AppLog.Warn($"skipping app {pkg}: idnet itself always stays inside the tunnel");
                    continue;
                }

                try { builder.AddDisallowedApplication(pkg); excluded.Add(pkg); }
                catch (Exception ex) { AppLog.Warn($"skipping app {pkg}: {ex.Message}"); }
            }

            if (excluded.Count > 0)
            {
                AppLog.Info($"app groups baked: these {excluded.Count} \"this device\" apps keep direct egress ({string.Join(", ", excluded)}) — every other app enters the tunnel");
            }
        }

        var swTun = System.Diagnostics.Stopwatch.StartNew();
        var pfd = builder.Establish() ?? throw new InvalidOperationException("VpnService.Builder established nothing — another tunnel app holds the slot?");
        AppLog.Info($"tun interface up in {swTun.ElapsedMilliseconds} ms ({ip}/{prefix}{(ipv6 is not null ? $", v6 {ipv6}" : "")}{(defaultRoute ? " full-tunnel" : " exit-node")}{(dns is not null ? " dns-forwarding" : "")})");

        AndroidTun tun = null!; // declared first so the gone-hook closure below can name it
        tun = new AndroidTun(pfd, "idnet", consume: dns is null ? null : (pkt, len) => dns.Consume(pkt.AsSpan(0, len)),
            onGone: () => OnSessionTunGone(tun)); // plan android-leak-guard: when THIS interface dies while the guard stands armed, the gone-hook re-bakes the black-hole stub
        var probe = new TunSelfTest(tun);
        var oldDns = _dns;
        var replacedStub = _guardPfd; _guardPfd = null; // this session's blocking interface IS the guard now — the stub it replaced is retired below
        _pfd = pfd; _tun = tun; _probe = probe; _establishedIp = ip; _establishedIpv6 = ipv6; _dns = dns; _dnsCarrier = carrier ?? IPAddress.Loopback; // commit BEFORE attach so every closure sees the live device (spec #639: the v6 baseline commits with it)
        if (replacedStub is not null)
        {
            try { replacedStub.Close(); } catch { /* the framework replaced it with this Establish already */ }
        }

        if (reattach)
        {
            deferred.Swap(probe);
        }
        else
        {
            deferred.Attach(probe);
        }

        if (oldDns is not null && !ReferenceEquals(oldDns, dns))
        {
            DisposeDns(oldDns, "interface re-established");
        }

        RestartSelfTestLocked();
    }

    /// <summary>The resolver-carrier address for devices that reject loopback DNS servers (see the ladder above) — second-to-last
    /// host address of this session's overlay subnet: never ours (so routed into tun, not delivered in-kernel), covered by
    /// the /prefix route already baked, and far from the server's sequential allocation so collisions stay improbable.</summary>
    private static IPAddress CarrierAddress(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        uint v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        uint mask = prefix <= 0 ? 0u : uint.MaxValue << (32 - Math.Min(prefix, 31)); // never a /32 — leave at least two addresses
        uint c = (v & mask) | (~mask - 2);
        return new IPAddress(new[] { (byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c });
    }

    /// <summary>Self-test strike path (+ scenario hook): tear the fd away so the read loop exits and Engine's
    /// generic pump-death watch rebuilds the session — exactly what a system-side tunnel teardown looks like to us.</summary>
    public void SimulateTunDeath()
    {
        AppLog.Warn("killing the tunnel fd to force auto-reconnect");
        try { _tun?.Dispose(); } catch { /* already gone */ } // DeferredTun.RunAsync returns → MeshNode.TunPump completes → Engine arms reconnect
    }

    // ---- full-tunnel routing (baked at establish on Android) ------------------------------------------------------

    public void SetupFullTunnel(TunnelRouting routing) => AppLog.Info($"full tunnel for {routing.Interface} was baked at Establish (Android routes are single-shot)");

    public void TeardownFullTunnel(TunnelRouting routing)
    {
        // Every engine teardown path lands here once per session. The interface itself dies with the pfd when the engine
        // disposes the tun right after; stop OUR long-lived helpers now so nothing probes or answers onto a dead device.
        lock (_gate)
        {
            StopSelfTest();
        }
    }

    public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveGlobalTunnelDefault() { } // never installed — best effort by contract
    public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveDirectRoute(IPAddress destination) { }
    public void RemoveTunnelRoute(IPAddress destination) { }
    public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException(LocalExitUnsupported); // issue #622: the whole per-destination family stays refused here — ip rows are accepted-but-inert on Android
    public void RemoveTunnelPrefixRoute(string cidr) { }

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported); // Engine refuses the role earlier; belt + braces

    // ---- DNS modes -------------------------------------------------------------------------------------------------

    /// <summary>dns-forwarding install point as Engine sees it: on Android the resolver was ALREADY pointed at 127.0.0.1 and
    /// answered on the tunnel fd when the mode was baked at establish, so this confirms bookkeeping (and would throw if a
    /// responder we were promised is missing — e.g. establish ran in system mode). Never needs the loopback port.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null)
    {
        if (_dns is null)
        {
            throw new InvalidOperationException("no on-fd DNS responder exists — this session's interface was established without dns-forwarding");
        }

        _dnsRedirectInstalled = true;
        AppLog.Info($"dns redirect installed: the phone's resolver points at {_dnsCarrier} and TunDnsResponder answers it on the tunnel fd (engine resolver on :{localPort} stays unpointed)");
    }

    public void TeardownDnsRedirect()
    {
        if (!_dnsRedirectInstalled && _dns is null)
        {
            return; // never installed on this interface generation — nothing to remove
        }

        _dnsRedirectInstalled = false;
        DisposeDns(_dns, "system DNS redirection removed"); // stop answering; the next Establish/CreateTun bakes a fresh one
        _dns = null;
    }

    private void DisposeDns(TunDnsResponder? dns, string why)
    {
        if (dns is null)
        {
            return;
        }

        try { dns.Dispose(); } catch (Exception ex) { AppLog.Warn($"dns responder dispose failed ({why}): {ex.Message}"); }
    }

    private void DisposeDnsLocked(string why) { var d = _dns; _dns = null; DisposeDns(d, why); }

    // ---- system DNS (plan system-dns #167) ---------------------------------------------------------------------------

    private static readonly object SystemDnsGate = new();
    private static IReadOnlyList<SystemDnsServer>? _systemDnsCache;
    private static DateTime _systemDnsCachedAtUtc;

    /// <summary>The phone's CURRENT DNS servers: the active network's <c>LinkProperties.DnsServers</c> — the only public
    /// view of what the system resolver actually dials (plan system-dns #167). The accessor is public since API 21, so
    /// every supported Android (8+, minSdk 26) answers (#321 item 14 — the old API 31 gate emptied it on Android 8–11);
    /// "no active network" and "no servers" are the honest empty list — never an exception, never a guess. Addresses ride the shared grammar filter (IPv4, non-loopback), the source is
    /// the network's transport. Cached for a few seconds: the web UI re-reads it on every routing fetch, and
    /// LinkProperties is a binder call. The engine's expansion at connect needs no extra permission — the DNS list is
    /// public on an unconnected phone; it is exactly what a future bake should dial.</summary>
    public IReadOnlyList<SystemDnsServer> DetectSystemDns()
    {
        lock (SystemDnsGate)
        {
            if (_systemDnsCache is not null && DateTime.UtcNow - _systemDnsCachedAtUtc < TimeSpan.FromSeconds(5))
            {
                return _systemDnsCache;
            }

            var result = DetectSystemDnsUncached();
            _systemDnsCache = result;
            _systemDnsCachedAtUtc = DateTime.UtcNow;
            return result;
        }
    }

    private static IReadOnlyList<SystemDnsServer> DetectSystemDnsUncached()
    {
        try
        {
            // ConnectivityManager.getLinkProperties(Network) and LinkProperties.getDnsServers are public since API 21 — below
            // this app's minSdk 26, so every supported device (Android 8+) answers; the guard only states that floor (#321 item 14).
            if (!OperatingSystem.IsAndroidVersionAtLeast(21))
            {
                return [];
            }

            if (global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.ConnectivityService)
                    is not ConnectivityManager cm)
            {
                return [];
            }

            var network = cm.ActiveNetwork; // null before any network exists (airplane mode, very early boot)
            if (network is null)
            {
                return [];
            }

            if (cm.GetLinkProperties(network)?.DnsServers is not { Count: > 0 } servers)
            {
                return [];
            }

            var source = SystemDnsTransport(cm, network);
            var list = new List<SystemDnsServer>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in servers)
            {
                // IPv4 through the shared grammar — one filter everywhere: IPv6/loopback/any out, what remains is a
                // valid plain forwarder entry by construction, exactly like on desktop.
                var text = server is Java.Net.Inet4Address ? server.HostAddress ?? "" : "";
                if (text.Length > 0 && DnsForwarderGrammar.TryParseEntry(text, out var kind, out _) && kind == DnsEntryKind.Plain && seen.Add(text))
                {
                    list.Add(new SystemDnsServer(text, source));
                }
            }

            return list;
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: detection unavailable: {e.Message}"); // the never-throw contract
            return [];
        }
    }

    private static string SystemDnsTransport(ConnectivityManager cm, Android.Net.Network network)
    {
        try
        {
            var caps = cm.GetNetworkCapabilities(network);
            if (caps?.HasTransport(TransportType.Wifi) == true)
            {
                return "Wi-Fi";
            }

            if (caps?.HasTransport(TransportType.Cellular) == true)
            {
                return "Cellular";
            }
        }
        catch
        {
            // the source label is cosmetic — a lost round-trip costs the label, not the servers
        }

        return "network";
    }

    // ---- leak guard (plan android-leak-guard, #126) ---------------------------------------------------------------
    // Android's block is not a firewall but the VpnService itself: while the connect desire stands a BLOCKING tunnel owns
    // the default route, so user traffic either rides the mesh or black-holes into a tunnel with no reader behind it —
    // never the physical network. A live session interface IS the block (its Establish bakes SetBlocking(true) already);
    // between sessions — retry backoff, exhausted budget, a system-side teardown across a handover — a minimal stub holds
    // the line: /32 address, default route, every policy LAN excluded (LAN stays reachable), NO DNS servers, and idnet's
    // own dialed sockets escape via Protect() exactly like the desktop guard's process exemption. The DesktopApp lifecycle
    // (#123, shared) drives the seam: arm at the Connect press, remove only at Disconnect. Like the Linux/macOS block the
    // stub does NOT survive process death (the interface dies with the app's VPN slot); the always-on restart re-arms.

    /// <summary>Arm the block: from now on a blocking interface must exist until an explicit <see cref="Remove"/> — bake
    /// the black-hole stub if no session interface stands yet (the Connect press runs before the dial; the session's own
    /// Establish replaces the stub the moment it comes up). Throws with an actionable message when no service is attached
    /// or the stub could not be established — the seam contract: an arm that failed must never fake the armed state
    /// (DesktopApp logs and proceeds; the doctor's gap-report translates here into log lines + the session's blocking
    /// Establish arriving seconds later).</summary>
    public void Install(GuardPolicy policy)
    {
        lock (_gate)
        {
            if (_service is null)
            {
                throw new InvalidOperationException("no live VpnService instance attached — the Android leak guard can only arm while the foreground service runs");
            }

            _guardArmed = true;
            _guardPolicy = policy;
            EnsureGuardStubLocked(policy);
        }
    }

    /// <summary>Re-converge the standing block onto a changed policy: a live session interface carries its truth from
    /// Establish (nothing to do), only a standing stub is re-baked so a moved LAN set lands on the block too. Never arms:
    /// a Refresh without a prior Install is the guard-less case, silently skipped (the seam's desktop twin converges —
    /// here there is nothing installed to converge).</summary>
    public void Refresh(GuardPolicy policy)
    {
        lock (_gate)
        {
            if (!_guardArmed)
            {
                return;
            }

            _guardPolicy = policy;
            if (_guardPfd is not null)
            {
                EnsureGuardStubLocked(policy); // re-bake the stub only; a session interface is self-converged
            }
        }
    }

    /// <summary>The one intent that restores plain internet: disarm FIRST (so the gone-hook cannot re-bake the stub after
    /// the user said stop), then drop the stub. A live session interface is not touched — the engine's teardown closes it
    /// right after this returns. Best-effort, never throws. Spec #349: returns <c>true</c> — the stub close is the whole
    /// mechanic; there is no kernel ruleset to read back, and the gone-hook makes the disarm verifiable by construction.</summary>
    public bool Remove()
    {
        lock (_gate)
        {
            _guardArmed = false;
            _guardPolicy = null;
            var stub = _guardPfd;
            _guardPfd = null;
            if (stub is not null)
            {
                try { stub.Close(); } catch { /* already gone */ }
            }
        }

        return true;
    }

    /// <summary>Cheap installed-ness the lifecycle mirrors: a blocking interface owns the default route — the live
    /// session interface, or the stub while the block stands between sessions. Mutates nothing.</summary>
    public bool GuardInstalled
    {
        get
        {
            lock (_gate)
            {
                return _guardPfd is not null || _pfd is not null;
            }
        }
    }

    /// <summary>The gone-hook (fired by the dying session tun's reader, off-thread): the interface behind this exact
    /// generation stopped delivering — clear its state (its fd is dead; a stale field would mask the stub) — and if the
    /// guard still stands armed with no newer interface holding the line, immediately re-bake the black-hole stub. This
    /// is the handover/exhaustion hold that keeps the physical network off the default route between sessions. A dead
    /// stub or a guard-less teardown is today's plain behavior; a failed re-bake only logs (the engine's own next
    /// Establish is seconds away and is blocking by construction).</summary>
    private void OnSessionTunGone(AndroidTun gone)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_tun, gone)) { _tun = null; _probe = null; _pfd = null; } // THIS generation ended; a superseded one (reattach swap) changes nothing
            if (_tun is not null)
            {
                return;             // a newer generation took over — its blocking interface IS the block
            }

            if (!_guardArmed)
            {
                return;                 // plain Disconnect / target switch / guard-less session: the interface is honestly gone
            }

            try { EnsureGuardStubLocked(_guardPolicy ?? EmptyPolicy); }
            catch (Exception ex) { AppLog.Error($"leak guard: stub re-bake failed ({ex.Message}) — the host may have a plain route until the next session establishes"); }
        }
    }

    private static readonly GuardPolicy EmptyPolicy = new(null, [], 0, 0, null, []);

    /// <summary>Bake (or re-bake) the blocking stub — caller holds <c>_gate</c>. Skips when a live session interface
    /// already guards. Establish-new-BEFORE-releasing-old (the reassignment path's proven ordering): the framework's
    /// replace keeps the block standing without a gap, and the retired handle is closed only once the new interface is
    /// UP — a failed (re-)bake leaves any standing stub exactly where it was (leak-safe: the block never dies on the way
    /// to a better one). Throws when nothing could be established — Install propagates (no fake arm), the gone-hook logs.</summary>
    private void EnsureGuardStubLocked(GuardPolicy policy)
    {
        var service = _service;
        if (service is null)
        {
            return;      // Install checked its own; the gone-hook racing a detach cannot establish anyway
        }

        if (_pfd is not null)
        {
            return;     // a live session interface already IS the block
        }

        var builder = new VpnService.Builder(service)!;
        builder.SetSession("idnet leak guard")
            .SetBlocking(true)
            .AddAddress($"{_establishedIp ?? GuardStubAddress}", 32) // last session's overlay IP keeps the stub consistent with the mesh route; else the link-local placeholder
            .AddRoute("0.0.0.0", 0)
            .AddRoute("::", 0); // spec #639: the v6 half of the block — the stub blackholes v6 egress too (the LAN exclusions below cover v6 CIDRs as they cover v4)
        foreach (var cidr in policy.LanCidrs)
        {
            try { builder.ExcludeRoute(new IpPrefix(Java.Net.InetAddress.GetByAddress(IPAddress.Parse(cidr.Split('/')[0]).GetAddressBytes()), (short)(cidr.Contains('/') ? int.Parse(cidr.Split('/')[1]) : 32))); }
            catch (Exception ex) { AppLog.Warn($"leak guard stub: skipping LAN {cidr}: {ex.Message}"); }
        }

        var pfd = builder.Establish() ?? throw new InvalidOperationException("VpnService.Builder established nothing — another tunnel app holds the slot?");
        var old = _guardPfd; // a re-bake replaces it: close the retired handle only with the new block standing
        _guardPfd = pfd;
        if (old is not null)
        {
            try { old.Close(); } catch { /* the framework replaced it with the Establish above, or it was already dead */ }
        }

        AppLog.Info("leak guard stub up: internet blocked, LAN stays reachable — no plain route exists until the tunnel returns or Disconnect");
    }

    // ---- crash recovery + self-update -------------------------------------------------------------------------------

    /// <summary>Nothing persists across process death on Android: the tunnel interface dies with our pfd when the kernel
    /// reaps us, so there is no stale routing to flush — this only releases whatever THIS live process still holds,
    /// including a standing leak-guard stub (the plan android-leak-guard block is process-bound by construction).</summary>
    public void CleanupRouting()
    {
        lock (_gate)
        {
            StopSelfTest();
            DisposeDnsLocked("cleanup-routing");
            try { _pfd?.Close(); } catch { /* already closed */ }
            var stub = _guardPfd;
            _guardPfd = null;
            if (stub is not null)
            {
                try { stub.Close(); } catch { /* already closed */ }
            }

            _pfd = null; _tun = null; _probe = null; _establishedIp = null; _establishedIpv6 = null; // spec #639: both baselines die with the interface
        }
    }

    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) =>
        // Self-update on Android goes through the APK installer flow (UpdateFlow), never over the running executable.
        Task.FromResult<string?>("self-update is not supported on Android — install a new APK (the in-app update prompt does this)");

    // ---- TUN self-test watchdog (mirrors IdNetVpnService.StartTunSelfTest) ------------------------------------------

    private void RestartSelfTestLocked()
    {
        StopSelfTest();
        if (VpnMembershipNow().Allowed is { Count: > 0 })
        {
            return; // with an app allowlist the kernel does not divert our own probe's reply into the tunnel — it could never answer (service lesson); a "this device" deny list never holds idnet itself, so the probe keeps working there
        }

        var cts = new CancellationTokenSource();
        _selfTestCts = cts;
        _ = Task.Run(async () =>
        {
            int fails = 0;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var probe = _probe; var ip = _establishedIp;
                if (probe is null || ip is null)
                {
                    continue; // racing teardown — its cancellation ends us next tick anyway
                }

                bool ok;
                try { ok = await probe.ProbeAsync(ip, TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch { ok = false; }
                if (ok) { fails = 0; continue; }
                fails++;
                AppLog.Warn($"tun self-test: no echo reply ({fails} in a row) — TUN read loop may be dead");
                if (fails >= 2)
                {
                    // Two strikes: kill the fd so Engine's pump-death watch arms ITS bounded reconnect loop —
                    // one re-establishment mechanism for every platform (no per-OS fork inside Engine).
                    AppLog.Warn("self-test failed twice in a row — killing the tunnel fd to force auto-reconnect");
                    SimulateTunDeath();
                    return;
                }
            }
        });
    }

    private void StopSelfTest()
    {
        var cts = _selfTestCts;
        _selfTestCts = null;
        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); cts.Dispose(); } catch { /* already gone */ }
    }
}
