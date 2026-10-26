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
//                          up-front from AnnounceConnect (full tunnel = !ExitNode && !MeshOnly, Engine's own formula).
//   Protect              → SocketProtector → MeshNode.Options.ProtectSocket (new OS-neutral hook on IClientPlatform).
//   Install/RemoveDns    → SetupDnsRedirect/TeardownDnsRedirect: direct-doh is answered ON THE TUNNEL FD by
//                          TunDnsResponder exactly like the service does (AddDnsServer("127.0.0.1") baked at
//                          establish); the platform-side "redirect" is therefore just bookkeeping once established.
//   self-test watchdog   → mirrors StartTunSelfTest (30 s cadence, 3 s probe, two strikes) INSIDE this class; two
//                          strikes kill the fd so Engine's generic pump-death auto-reconnect rebuilds the session —
//                          no per-platform reconnect fork in Engine (dead-on-arrival converges there too: a pump that
//                          dies right after attach exits, and WatchForTunnelDeath arms the bounded loop).
using System.Net;
using System.Net.Sockets;
using Android.App;
using Android.Net;
using Android.OS;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using OperationCanceledException = System.OperationCanceledException;
using Uri = System.Uri;

namespace IdNet.Client.Droid;

/// <summary>The Android OS layer of <see cref="Engine"/>: everything kernel-shaped goes through one
/// <c>VpnService.Builder.Establish()</c> per interface generation, wrapped in <see cref="DeferredTun"/> +
/// <see cref="TunSelfTest"/>, with sockets exempted via <c>VpnService.Protect</c>.</summary>
public sealed class AndroidPlatform : IClientPlatform
{
    private readonly object _gate = new();
    private VpnService? _service;               // the LIVE foreground-service instance while the tunnel lives (late-attached: activities may init the app long before any service exists)

    private ConnectParams? _announced;      // the session shape announced before CreateTun — what Establish bakes
    private DeferredTun? _deferred;         // this session's TUN stand-in (created by CreateTun)
    private ParcelFileDescriptor? _pfd;     // the live VPN fd (null between sessions); closing it tears the interface down
    private AndroidTun? _tun;               // current inner device behind the probe wrapper (responder writes land here)
    private TunSelfTest? _probe;            // attached/swapped into _deferred while a session lives
    private IPAddress? _establishedIp;      // address baked into the CURRENT interface generation (reassignment baseline)
    private IPAddress? _dnsCarrier;         // address direct-doh pointed the resolver at (loopback, or a carrier IP on loopback-rejecting devices)
    private volatile TunDnsResponder? _dns; // direct-doh responder answering on the tunnel fd (only when mode=doh at establish)
    private bool _dnsRedirectInstalled;     // bookkeeping for Setup/TeardownDnsRedirect as Engine sees them
    private CancellationTokenSource? _selfTestCts;

    /// <summary>A platform built without a service is fully usable until a connect actually reaches Establish —
    /// AppHost constructs it at first activity start; IdNetVpnService.Attach()es before every RequestConnect.</summary>
    public AndroidPlatform(VpnService? service = null) => _service = service;

    /// <summary>Binds the currently running foreground service (its Protect + Builder back every OS touch).</summary>
    public void Attach(VpnService service) { lock (_gate) _service = service ?? throw new ArgumentNullException(nameof(service)); }

    /// <summary>Unbinds only the instance that still owns the binding — a replacement service that already attached must not be detached by the old one's OnDestroy.</summary>
    public void Detach(VpnService service) { lock (_gate) if (ReferenceEquals(_service, service)) _service = null; }


    /// <summary>The per-app VPN allowlist source, read FRESH at every Establish so a mid-session edit lands on the next connect even
    /// when no service start interleaves it (auto-reconnect). The host wires this to the shared routing.json slot
    /// (<c>RoutingSettings.AllowedApps</c>, plan android-web-ui-parity task 09); null or empty = unrestricted. Baked via
    /// <c>AddAllowedApplication</c>: only these apps' traffic enters the tunnel.</summary>
    public Func<IReadOnlyList<string>?>? AllowedPackagesProvider { get; set; }

    private IReadOnlyList<string>? AllowedPackagesNow()
    {
        try { return AllowedPackagesProvider?.Invoke(); }
        catch (Exception ex) { AppLog.Warn($"app allowlist unreadable ({ex.GetType().Name}: {ex.Message}) — treating as unrestricted"); return null; }
    }

    /// <summary>Where the direct-doh resolver gets its mesh directory. The responder answers ON THIS platform's fd but
    /// the peer list belongs to Engine's node — AppHost wires the live closure over the engine's peers + own identity.
    /// Null falls back to a peers-only-empty directory (zone resolution dead, DoH still fine).</summary>
    public Func<MeshDeviceDirectory>? DeviceDirectoryFactory { get; set; }

    public string Name => "Android";

    public string? ExitNodeUnsupported => "a phone cannot NAT the mesh behind its mobile interface — run the exit role on Linux/macOS/Windows";

    public string? LocalExitUnsupported => "VpnService bakes routes at Establish time — Android has no per-destination route management without root";

    // ---- session announcement + socket protection -------------------------------------------------------------

    public void AnnounceConnect(ConnectParams p) { lock (_gate) _announced = p; }

    public Func<Socket, bool>? SocketProtector => ProtectSocket;

    private bool ProtectSocket(Socket s)
    {
        VpnService? svc; lock (_gate) svc = _service;
        if (svc is null) return false; // no live service instance to ask — a session that reached this was established through one anyway
        try { return svc.Protect((int)s.Handle); } catch { return false; } // same posture as the pre-Engine service's lambda
    }

    // ---- TUN lifecycle ------------------------------------------------------------------------------------------

    public ITun CreateTun()
    {
        lock (_gate)
        {
            // Defensive reset of any residue from a torn-down generation (engine disposes the tun it was handed, but
            // watchdogs and responders are OURS to stop). A live fd here would be a bug — closing it is also correct.
            StopSelfTest();
            DisposeDnsLocked("a new session starts");
            _tun = null; _probe = null; _pfd = null; _establishedIp = null; _dnsCarrier = null; _dnsRedirectInstalled = false; _dnsCarrier = null;
            var deferred = new DeferredTun("idnet");
            _deferred = deferred;
            return deferred;
        }
    }

    /// <summary>First call: bake address + routes (+ DNS) with one Establish and attach the real device under the
    /// probe wrapper. Later calls carrying a DIFFERENT ip are Engine's overlay-IP-reassignment watch: Android can only
    /// change an in-place VPN address by establishing a fresh interface — Swap keeps the node (and its buffered plane) alive.</summary>
    public void ConfigureInterface(string iface, IPAddress ip, string subnet)
    {
        lock (_gate)
        {
            if (_deferred is not { } deferred) throw new InvalidOperationException("CreateTun was never called for this session");
            if (_establishedIp is not null && _establishedIp.Equals(ip)) return; // idempotent re-configure of the same address
            bool reattach = _establishedIp is not null;
            if (reattach) AppLog.Info($"overlay IP reassigned {_establishedIp} -> {ip}: re-establishing the VPN interface (the only way Android changes it in place)");
            Establish(deferred, ip, subnet, reattach);
        }
    }

    private void Establish(DeferredTun deferred, IPAddress ip, string subnet, bool reattach)
    {
        var p = _announced ?? throw new InvalidOperationException("AnnounceConnect never ran — refusing to guess the session shape");
        var service = _service ?? throw new InvalidOperationException("no live VpnService instance attached — connect must be requested while the foreground service runs");
        bool defaultRoute = !p.MeshOnly && !p.ExitNode; // Engine's own full-tunnel formula (ConnectCore: FullTunnel: !ExitNode && !MeshOnly)

        var builder = new VpnService.Builder(service)!;
        int prefix = NetConfig.Prefix(subnet);
        builder.SetSession("idnet")
            .AddAddress($"{ip}", prefix)
            .AddRoute(subnet.Split('/')[0], prefix);
        // The fd is non-blocking by default on Android and every mesh-only connect died instantly before task-04 found this:
        // AndroidTun's reader assumes blocking reads (IdNetVpnService comment "netd wiring race was never a race").
        builder.SetBlocking(true);
        if (defaultRoute) builder.AddRoute("0.0.0.0", 0); // capture everything else too
        if (defaultRoute && p.LocalSubnets is { Count: > 0 })
            foreach (var cidr in p.LocalSubnets)
                try { builder.ExcludeRoute(new IpPrefix(Java.Net.InetAddress.GetByAddress(IPAddress.Parse(cidr.Split('/')[0]).GetAddressBytes()), (short)(cidr.Contains('/') ? int.Parse(cidr.Split('/')[1]) : 32))); }
                catch (Exception ex) { AppLog.Warn($"skipping local subnet {cidr}: {ex.Message}"); }

        // direct-doh (plan dns-two-mode-unification, mirrored from IdNetVpnService.ConnectAsync): the phone's resolver is
        // pointed at 127.0.0.1 and answered ON THE TUNNEL FD; foreign names go over DoH from protected sockets with the
        // provider pinned NOW (after Establish the system resolver IS us — resolving through it would recurse). System
        // mode touches nothing. Engine forces both exit-node and mesh-only sessions to system DNS itself.
        TunDnsResponder? dns = null;
        IPAddress? carrier = null; // which address the resolver was actually pointed at (null = loopback or no doh)
        var dohUrl = DohProviders.Resolve(p.DohProvider) ?? DohProviders.DefaultUrl;
        if (!p.MeshOnly && !p.ExitNode && p.DnsMode.IsDoh())
        {
            var host = new Uri(dohUrl).Host;
            var pinnedIps = Array.Empty<IPAddress>();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                pinnedIps = System.Net.Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cts.Token).GetAwaiter().GetResult();
                AppLog.Info($"doh: provider {host} pre-resolved -> {string.Join(", ", pinnedIps)}");
            }
            catch (Exception ex) { AppLog.Warn($"doh: could not pre-resolve provider '{host}': {ex.Message} — its name answers SERVFAIL until reconnected"); }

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
                if (Try($"resolver {carrierIp} (unowned overlay IP carries the resolver)", () => builder.AddDnsServer($"{carrierIp}"))) carrier = carrierIp;
                else AppLog.Error("dns carrier: no usable DNS pointing on this device — direct-doh session will have no system resolver");
            }

            var dohClient = new DohClient(dohUrl, TimeSpan.FromSeconds(5), retries: 2, useSocketMark: false,
                m => AppLog.Debug($"[doh] {m}"), protectSocket: ProtectSocket, pinnedAddresses: pinnedIps); // protect() = direct egress before the connect
            dns = new TunDnsResponder(
                DeviceDirectoryFactory?.Invoke() ?? new MeshDeviceDirectory(() => []),
                dohClient,
                pkt => { var t = _tun; if (t is not null) try { t.Write(pkt); } catch { /* tunnel gone */ } }, // reads THIS field live so a Swap keeps working
                pinnedProviderName: host, pinnedProviderIps: pinnedIps, m => AppLog.Debug($"[dns] {m}"), carrierAddress: carrier);
        }

        var allowedApps = AllowedPackagesNow(); // fresh per establish — routing.json edits land without needing a service restart
        if (allowedApps is { Count: > 0 })
        {
            foreach (var pkg in allowedApps)
                try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Warn($"skipping app {pkg}: {ex.Message}"); }
            AppLog.Info($"app allowlist baked: only these {allowedApps.Count} apps enter the tunnel ({string.Join(", ", allowedApps)}) — everything else keeps direct egress");
        }

        var swTun = System.Diagnostics.Stopwatch.StartNew();
        var pfd = builder.Establish() ?? throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
        AppLog.Info($"tun interface up in {swTun.ElapsedMilliseconds} ms ({ip}/{prefix}{(defaultRoute ? " full-tunnel" : " mesh-only")}{(dns is not null ? " direct-doh" : "")})");

        var tun = new AndroidTun(pfd, "idnet", consume: dns is null ? null : (pkt, len) => dns.Consume(pkt.AsSpan(0, len)));
        var probe = new TunSelfTest(tun);
        var oldDns = _dns;
        _pfd = pfd; _tun = tun; _probe = probe; _establishedIp = ip; _dns = dns; _dnsCarrier = carrier ?? IPAddress.Loopback; // commit BEFORE attach so every closure sees the live device
        if (reattach) deferred.Swap(probe); else deferred.Attach(probe);
        if (oldDns is not null && !ReferenceEquals(oldDns, dns)) DisposeDns(oldDns, "interface re-established");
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
    /// generic pump-death watch rebuilds the session — exactly what a system-side VPN teardown looks like to us.</summary>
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
        lock (_gate) StopSelfTest();
    }

    public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveGlobalTunnelDefault() { } // never installed — best effort by contract
    public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveDirectRoute(IPAddress destination) { }
    public void RemoveTunnelRoute(IPAddress destination) { }
    public void RemoveTunnelSubnet(string cidr) { }

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported); // Engine refuses the role earlier; belt + braces

    // ---- DNS modes -------------------------------------------------------------------------------------------------

    /// <summary>direct-doh install point as Engine sees it: on Android the resolver was ALREADY pointed at 127.0.0.1 and
    /// answered on the tunnel fd when the mode was baked at establish, so this confirms bookkeeping (and would throw if a
    /// responder we were promised is missing — e.g. establish ran in system mode). Never needs the loopback port.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null)
    {
        if (_dns is null) throw new InvalidOperationException("no on-fd DNS responder exists — this session's interface was established without direct-doh");
        _dnsRedirectInstalled = true;
        AppLog.Info($"dns redirect installed: the phone's resolver points at {_dnsCarrier} and TunDnsResponder answers it on the tunnel fd (engine resolver on :{localPort} stays unpointed)");
    }

    public void TeardownDnsRedirect()
    {
        if (!_dnsRedirectInstalled && _dns is null) return; // never installed on this interface generation — nothing to remove
        _dnsRedirectInstalled = false;
        DisposeDns(_dns, "system DNS redirection removed"); // stop answering; the next Establish/CreateTun bakes a fresh one
        _dns = null;
    }

    private void DisposeDns(TunDnsResponder? dns, string why)
    {
        if (dns is null) return;
        try { dns.Dispose(); } catch (Exception ex) { AppLog.Warn($"dns responder dispose failed ({why}): {ex.Message}"); }
    }

    private void DisposeDnsLocked(string why) { var d = _dns; _dns = null; DisposeDns(d, why); }

    // ---- crash recovery + self-update -------------------------------------------------------------------------------

    /// <summary>Nothing persists across process death on Android: the VPN interface dies with our pfd when the kernel
    /// reaps us, so there is no stale routing to flush — this only releases whatever THIS live process still holds.</summary>
    public void CleanupRouting()
    {
        lock (_gate)
        {
            StopSelfTest();
            DisposeDnsLocked("cleanup-routing");
            try { _pfd?.Close(); } catch { /* already closed */ }
            _pfd = null; _tun = null; _probe = null; _establishedIp = null;
        }
    }

    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) =>
        // Self-update on Android goes through the APK installer flow (UpdateFlow), never over the running executable.
        Task.FromResult<string?>("self-update is not supported on Android — install a new APK (the in-app update prompt does this)");

    // ---- TUN self-test watchdog (mirrors IdNetVpnService.StartTunSelfTest) ------------------------------------------

    private void RestartSelfTestLocked()
    {
        StopSelfTest();
        if (AllowedPackagesNow() is { Count: > 0 }) return; // with an app allowlist the kernel does not divert our own probe's reply into the tunnel — it could never answer (service lesson)
        var cts = new CancellationTokenSource();
        _selfTestCts = cts;
        _ = Task.Run(async () =>
        {
            int fails = 0;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var probe = _probe; var ip = _establishedIp;
                if (probe is null || ip is null) continue; // racing teardown — its cancellation ends us next tick anyway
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
        if (cts is null) return;
        try { cts.Cancel(); cts.Dispose(); } catch { /* already gone */ }
    }
}
