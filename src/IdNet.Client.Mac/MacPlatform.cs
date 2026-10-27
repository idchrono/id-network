using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Mac;

/// <summary>The macOS OS layer of <see cref="ClientHost"/>. Darwin has no <c>/dev/net/tun</c>, no <c>fwmark</c>
/// and no iptables, so each piece has its own shape:
/// <list type="bullet">
/// <item>TUN — a <see cref="MacTun"/> unit on the built-in <c>utun</c> kernel control socket (what
///   wireguard-go/OpenVPN use: no kext, no NetworkExtension entitlement, no consent dialog).</item>
/// <item>Routing — <c>ifconfig</c>/<c>route</c> via <see cref="MacNetConfig"/>; full tunnel is the classic
///   <c>0.0.0.0/1 + 128.0.0.0/1</c> split (all of IPv4 without touching the real default route) plus a host
///   route for the server out the physical gateway, which is Darwin's answer to the Linux fwmark escape — hence
///   the server and overlay addresses this platform insists on.</item>
/// <item>Exit node — a marker block in /etc/pf.conf (<see cref="PfNat"/>): NATs the overlay space out the WAN interface and passes its flows, plus ip forwarding on. The pf twin of Linux' iptables MASQUERADE; needs root (the client already is).</item>
/// <item>DNS redirection (per-domain exit routing) — a marker block in /etc/pf.conf (<see cref="PfDnsRedirect"/>): one rdr rule
///   capturing apps' loopback-bound DNS, excluded by the resolver's dedicated forward source since Darwin has no SO_MARK. Stub-resolver
///   hosts only; needs root (the client already is).</item>
/// </list>
/// Everything here needs root (creating a utun, editing routes) — run under <c>sudo</c> or as the launchd
/// LaunchDaemon.</summary>
public sealed class MacPlatform : IClientPlatform, IClientDiagnostics
{
    // Per-destination local-exit routing (plan local-exit-node): the session context live mode switches need, captured while it is still resolvable.
    private IPAddress? _physicalGw;  // resolved BEFORE any /1 split exists — afterwards every lookup answers with the utun itself
    private IPAddress? _serverIp;    // whose escape route goes with the global tunnel default (live mode switches)
    private IPAddress? _overlayIp;   // the gateway for into-tunnel host routes in local-default mode
    private IReadOnlyList<string>? _localSubnets; // LAN bypass CIDRs — a live switch to full tunnel must install them with the /1s

    public string Name => "macOS";

    public ITun CreateTun()
    {
        try { return new MacTun(); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root — creating a utun needs it)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    public void SetupFullTunnel(TunnelRouting r)
    {
        // Without both addresses the /1 defaults would swallow idnet's own control/data traffic (no fwmark to
        // exempt it) — refuse rather than install a tunnel that cuts off the server it depends on.
        if (r.ServerIp is null)
        {
            throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
        }

        if (r.OverlayIp is null)
        {
            throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
        }

        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _localSubnets = r.LocalSubnets;
        _physicalGw = MacNetConfig.ResolveGateway(r.ServerIp); // captured for per-destination direct routes — BEFORE the /1s exist (SetupFullTunnel re-resolves internally afterwards, which is still pre-/1 thanks to its teardown-first)
        if (_physicalGw is null)
        {
            throw new Exception($"could not resolve the physical gateway for {r.ServerIp}"); // fail early with a clear message; SetupFullTunnel would refuse anyway
        }

        MacNetConfig.SetupFullTunnel(r.Interface, r.ServerIp, r.OverlayIp, r.LocalSubnets);
    }

    public void TeardownFullTunnel(TunnelRouting r) => MacNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets);

    public string? ExitNodeUnsupported => null;

    /// <summary>The pf form of the exit-node role (see <see cref="PfNat"/>): NATs the overlay space out the WAN interface, passes its flows and turns ip forwarding on. Throws with the failing command's stderr — the engine logs it and keeps the session up.</summary>
    public void SetupExitNodeNat() => PfNat.Install();

    /// <summary>The pf form of the redirection: a marker block in /etc/pf.conf (see <see cref="PfDnsRedirect"/>).
    /// <paramref name="serverAddress"/> (the Windows marker-alias pick) is ignored: the pf rules match on PORT, whatever
    /// loopback address the resolver bound.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => PfDnsRedirect.Install(localPort);

    public void TeardownDnsRedirect() => PfDnsRedirect.Remove(); // best-effort by contract — never throws (no block → nothing to do)

    /// <summary>Per-destination local-exit routing (plan local-exit-node): host routes, the same shape as the server escape route.</summary>
    public string? LocalExitUnsupported => null;

    /// <summary>The macOS local-default base needs no kernel work — without the /1 split everything already exits directly. It only remembers what a later live switch to full tunnel will need.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _localSubnets = r.LocalSubnets;
        // Best-effort capture of the physical gateway for a LATER live switch to full tunnel (direct routes need it). Pure-local operation never uses it, so — unlike SetupFullTunnel, whose absence would black-hole the control link — this must not throw.
        if (r.ServerIp is { } server)
        {
            _physicalGw = MacNetConfig.ResolveGateway(server); // still pre-/1 here: nothing has split the default yet
        }
    }

    public void InstallGlobalTunnelDefault()
    {
        if (_serverIp is null || _overlayIp is null)
        {
            throw new Exception("installing the global tunnel default needs an active session first (the server and overlay IPs are captured at setup)"); // live switch only — see IClientPlatform docs
        }

        MacNetConfig.InstallGlobalTunnelDefault(_serverIp, _overlayIp, _localSubnets); // resolves the physical gateway itself — BEFORE its own /1 install; LAN bypass routes come with it (see method docs)
    }

    public void RemoveGlobalTunnelDefault() => MacNetConfig.RemoveGlobalTunnelDefault(_serverIp, _localSubnets); // best effort by contract; null server = never connected → quiet no-ops

    public void AddDirectRoute(IPAddress ip)
    {
        if (_physicalGw is null)
        {
            throw new Exception("a direct route needs an active full-tunnel session first (the physical gateway is captured at setup)");
        }

        MacNetConfig.AddDirectRoute(ip, _physicalGw);
    }

    public void AddTunnelRoute(IPAddress ip)
    {
        if (_overlayIp is null)
        {
            throw new Exception("a tunnel route needs an active local-default session first (the overlay IP is captured at setup)");
        }

        MacNetConfig.AddTunnelRoute(ip, _overlayIp);
    }

    // Plan exit-node-lan-access v1 scope: advertised-LAN subnet routing ships for Linux desktop only. The router catches this once and degrades to per-IP rules (a macOS `route -net` port is the natural follow-up).
    public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException("advertised-LAN subnet routing is not supported on macOS in v1");

    public void RemoveDirectRoute(IPAddress ip) => MacNetConfig.RemoveDirectRoute(ip); // best effort by contract — destination-matched delete needs no stored state
    public void RemoveTunnelRoute(IPAddress ip) => MacNetConfig.RemoveTunnelRoute(ip);
    public void RemoveTunnelSubnet(string cidr) { } // nothing was ever installed on this platform — best-effort by contract

    public void CleanupRouting() { NetConfig.CleanupRouting(); PfDnsRedirect.Remove(); PfNat.Remove(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // + DoH provider host routes (plan client-dns-modes); both pf marker blocks a killed run left behind (DNS redirection + exit-node NAT) and per-destination host routes (plan local-exit-node)

    // ---- read-only diagnostics probes (plan diagnostics-doctor-page task 04) -----------------------------------------
    // Observation only: ifconfig/route invocations here never mutate anything (all installs live in MacNetConfig). Parsing is
    // pure and unit-tested off-host in MacProbe — including route(8)'s indented fields, the FM2 trim lesson.

    /// <inheritdoc />
    public DiagProbeResult TunProbe()
    {
        try
        {
            var overlay = MacProbe.FindOverlayAddress(MacProbe.ParseUtnAddresses(Capture("ifconfig", "-a")));
            return overlay is null
                ? new(false, "no utun interface carries an address in the mesh overlay space")
                : new(true, $"'{overlay.Iface}' up with {overlay.Ip}");
        }
        catch (Exception ex)
        {
            return new(false, $"TUN probe failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    /// <remarks>Darwin has no fwmark: loop avoidance is the server's /32 escape route out the physical gateway, so that
    /// host must resolve via en*, not back through a utun. The server IP comes from <paramref name="active"/> when the caller
    /// knows it, else from this instance's captured session context (null on both → nothing verifiable).</remarks>
    public DiagProbeResult RoutingProbe(TunnelRouting? active, string? routeMode = null)
    {
        if (routeMode == IdNet.Client.Storage.RouteModes.Mesh)
        {
            return new(true, "host routing untouched by design (mesh-only)"); // no utun default, no escape route expected
        }

        var serverIp = active?.ServerIp ?? _serverIp;
        if (serverIp is null)
        {
            return new(false, "cannot verify the server escape route — no resolved server IP in hand or in session context");
        }

        try
        {
            var output = Capture("route", $"-n get -inet {serverIp}");
            var iface = MacProbe.ParseField(output, "interface");
            if (iface is null)
            {
                return new(false, $"`route -n get -inet {serverIp}` answered without an interface field");
            }

            return MacProbe.EscapeRouteIsPhysical(output)
                ? new(true, $"escape route to {serverIp} exits via '{iface}' (gateway {MacProbe.ParseField(output, "gateway") ?? "?"})")
                : new(false, $"traffic to {serverIp} leaves via '{iface}' — the loop-avoidance escape route is gone (FM2 self-DoS signature)");
        }
        catch (Exception ex)
        {
            return new(false, $"routing probe failed: {ex.Message}");
        }
    }

    /// <summary>Run a read-only command and hand back its stdout; throws with stderr on a nonzero exit (cf. RunTool below —
    /// same failure shape, but capturing output instead of discarding it).</summary>
    private static string Capture(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo(fileName, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(); // .NET 10: WaitForExit() is void — the exit code comes from ExitCode
        if (p.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {err.Trim()}");
        }

        return output;
    }

    // ---- self-update install + restart (plan client-auto-update) --------------------------------------------------

    /// <summary>The launchd label of this binary's LaunchDaemon — scripts/install-service-macos.sh installs it under exactly this name; kickstart must address the same label or it would restart a ghost.</summary>
    internal const string LaunchDaemonLabel = "network.idnet.mac";

    /// <summary>The <c>launchctl</c> arguments that kill the running daemon job and start it again from its plist in one step (plan client-auto-update) — so a crashed run converges too. Pure: tests assert the exact command without touching launchd.</summary>
    internal static string KickstartCommand(string label) => $"kickstart -k system/{label}";

    /// <summary>The restart after an in-place self-update (plan client-auto-update): when this binary's LaunchDaemon is loaded, kickstart it — otherwise re-exec the new binary with exactly the args that started this process. Pure: tests assert both branches without touching launchd.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool daemonActive) =>
        daemonActive ? SelfRestart.Service(executable, LaunchDaemonLabel) : SelfRestart.Reexec(executable, args);

    // Test seams (house style, cf. UpdateService's): production keeps the real executable / probe / runner; tests aim installs at throwaway paths and record restarts so CI never touches a live daemon or replaces a running binary.
    internal Func<string?>? ExecutablePathProvider { get; set; }   // where this process thinks its own exe is (tests: a temp-dir copy)
    internal Func<string, bool>? DaemonActiveProbe { get; set; }   // whether the LaunchDaemon for that path is loaded (production: `launchctl print system/<label>`)
    internal Func<SelfRestart, string?>? RestartRunner { get; set; } // executes the restart plan and returns an optional error (tests record it instead of restarting anything)

    /// <inheritdoc />
    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // honored before any destructive step — once the rename has happened there is no half-restart to abort into
        var target = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (target is null || !File.Exists(target))
        {
            return Task.FromResult<string?>("cannot determine this process's executable path — install the update manually from your idnet server's /downloads page");
        }

        var replaceError = SelfInstall.ReplaceExecutable(stagedFile, target); // write-new + chmod 0755 + rename-over (atomic) at the install path
        if (replaceError is not null) { return Task.FromResult<string?>(replaceError); } // a non-root install gets an actionable error, never a crash

        AppLog.Info($"self-update installed at {target}");
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), (DaemonActiveProbe ?? IsDaemonLoaded)(LaunchDaemonLabel));
        return Task.FromResult((RestartRunner ?? RunRestartPlan)(plan)); // the old instance exits itself as part of this — nothing must follow a successful call
    }

    private static bool IsDaemonLoaded(string label) // `launchctl print system/<label>` exits 0 only when launchd manages that daemon (the installer's KeepAlive=true means loaded == running); anything else takes the re-exec branch
    {
        try
        {
            var psi = new ProcessStartInfo("launchctl", $"print system/{label}") { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd(); // drain so a full buffer can't stall us — the exit code is all we read (the state dump goes to stdout and is ignored)
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // no launchctl at all (not on macOS) → re-exec branch
    }

    private string? RunRestartPlan(SelfRestart plan) // production path — tests replace RestartRunner so nothing here ever runs in CI
    {
        if (!plan.ViaService)
        {
            try
            {
                var psi = new ProcessStartInfo(plan.Executable) { UseShellExecute = false }; // the environment is inherited — the re-exec keeps exactly what started this process
                foreach (var a in plan.Args) { psi.ArgumentList.Add(a); }
                using var spawned = Process.Start(psi)!; // not waited on: it must outlive us, and disposing the handle does not terminate the child
            }
            catch (Exception ex) { return $"installed, but could not start the new binary ({plan.Executable}): {ex.Message} — start it manually"; }

            RaiseSigterm(); // our own SIGTERM handler does the graceful teardown + exit (ClientHost); the spawned child is a separate process and keeps running
            AppLog.Info("self-update: re-exec started, shutting down this instance");
        }
        else
        {
            try { RunTool("launchctl", KickstartCommand(plan.ServiceName!)); } // -k kills our job (SIGTERM → the graceful handler) and starts it again from the plist — which now points at the replaced binary; if we die mid-wait, launchd has already committed to the restart
            catch (Exception ex) { return $"installed, but could not restart the daemon ({plan.ServiceName}): {ex.Message}"; }

            AppLog.Info($"self-update: restarting via launchctl ({KickstartCommand(plan.ServiceName!)})");
        }

        return null; // installed + restart triggered — the old instance exits itself as part of this
    }

    private static void RunTool(string fileName, string arguments) // throws with stderr when it fails (cf. NetConfig.RunIpc — one helper so both fail the same way)
    {
        var psi = new ProcessStartInfo(fileName, arguments) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit(); // .NET 10: WaitForExit() is void — the exit code comes from ExitCode (cf. NetConfig.RunIpc)
        if (p.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {err.Trim()}");
        }
    }

    private const int Sigterm = 15; // SIGTERM (signal.h)

    [DllImport("libc", SetLastError = true)] private static extern int Raise(int signal); // raise(2): the signal reaches our own PosixSignalRegistration handler, which does graceful teardown + exit — a hard exit only when delivery is impossible
    private static void RaiseSigterm() { if (Raise(Sigterm) != 0) { Environment.Exit(Sigterm); } }
}
