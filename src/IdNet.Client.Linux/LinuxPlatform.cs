using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using IdNet.Core;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and full-tunnel policy routing, iptables MASQUERADE for the exit-node
/// role. Everything here needs root or CAP_NET_ADMIN — exactly what the binary already required. No behavioural
/// change: each member forwards to the helper the engine used to call directly.</summary>
public sealed class LinuxPlatform : IClientPlatform
{
    // LAN bypass CIDRs of the current session (plan local-exit-node): a live mode switch must install/remove them with the global rule.
    private IReadOnlyList<string>? _localSubnets;

    public string Name => "Linux";

    public ITun CreateTun()
    {
        try { return new LinuxTun("idnet%d"); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root or grant CAP_NET_ADMIN)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    public void SetupFullTunnel(TunnelRouting r) { _localSubnets = r.LocalSubnets; NetConfig.SetupFullTunnel(r.Interface, localSubnets: r.LocalSubnets); }

    public void TeardownFullTunnel(TunnelRouting r) => NetConfig.TeardownFullTunnel(localSubnets: r.LocalSubnets);

    public string? ExitNodeUnsupported => null;

    public void SetupExitNodeNat() => ExitNode.SetupNat();

    /// <summary>The IDNETDNS nat chain (plan exit-node-domain-rules): the host's udp/tcp 53 → local resolver, with a mark
    /// exclusion so idnet's own marked sockets escape it. Needs CAP_NET_ADMIN — throws on failure, as the interface says.
    /// <paramref name="serverAddress"/> (the Windows marker-alias pick) is ignored: the nft rules match on PORT, whatever
    /// loopback address the resolver bound.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null) => DnsRedirect.Install(localPort, escapeNonLocal);

    public void TeardownDnsRedirect() => DnsRedirect.Remove(); // best effort by contract; cleanup-routing covers crashes too

    /// <summary>Per-destination local-exit routing (plan local-exit-node): dynamic ip-rule management — the exact commands live in NetConfig.</summary>
    public string? LocalExitUnsupported => null;
    public void SetupLocalExitBase(TunnelRouting r) { _localSubnets = r.LocalSubnets; NetConfig.SetupLocalExitBase(r.Interface); } // remembers the CIDRs for a later live switch to full tunnel (see IClientPlatform docs)
    public void InstallGlobalTunnelDefault() => NetConfig.InstallGlobalTunnelDefault(_localSubnets); // LAN bypass rules come with the catch-all — captured at setup time (see IClientPlatform docs)
    public void RemoveGlobalTunnelDefault() => NetConfig.RemoveGlobalTunnelDefault(_localSubnets);
    public void AddDirectRoute(IPAddress ip) => NetConfig.AddDirectRoute(ip);
    public void AddTunnelRoute(IPAddress ip) => NetConfig.AddTunnelRoute(ip);
    public void AddTunnelSubnet(string cidr) => NetConfig.AddTunnelSubnet(cidr); // plan exit-node-lan-access: own priority slot, see Rt.PrioTunnelSubnet
    public void RemoveDirectRoute(IPAddress ip) => NetConfig.RemoveDirectRoute(ip);
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip);
    public void RemoveTunnelSubnet(string cidr) => NetConfig.RemoveTunnelSubnet(cidr); // best effort by contract — destination-matched delete needs no stored state

    public void CleanupRouting() { NetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // per-destination routes a killed run left behind (plan local-exit-node) + tunnel-doh provider routes (plan client-dns-modes)

    // ---- self-update install + restart (plan client-auto-update) --------------------------------------------------

    /// <summary>The systemd unit that manages this binary: `<basename>.service` — scripts/install-service-linux.sh installs the desktop role exactly so by default; a custom `--unit NAME` simply fails the is-active check and takes the re-exec branch instead.</summary>
    internal static string ServiceUnitFor(string executable) => Path.GetFileName(executable) + ".service";

    /// <summary>The restart after an in-place self-update (plan client-auto-update): when this binary's systemd unit is active, `systemctl restart` it — otherwise re-exec the new binary with exactly the args that started this process. Pure: tests assert both branches without touching systemctl.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool unitActive) =>
        unitActive ? SelfRestart.Service(executable, ServiceUnitFor(executable)) : SelfRestart.Reexec(executable, args);

    // Test seams (house style, cf. UpdateService's): production keeps the real executable / probe / runner; tests aim installs at throwaway paths and record restarts so CI never touches a live service or replaces a running binary.
    internal Func<string?>? ExecutablePathProvider { get; set; }   // where this process thinks its own exe is (tests: a temp-dir copy)
    internal Func<string, bool>? UnitActiveProbe { get; set; }     // whether the systemd unit for that path is active (production: `systemctl is-active --quiet <unit>`)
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

        var replaceError = SelfInstall.ReplaceExecutable(stagedFile, target); // write-new + chmod 0755 + rename-over (atomic)
        if (replaceError is not null) { return Task.FromResult<string?>(replaceError); } // a non-root install gets an actionable error, never a crash

        AppLog.Add($"self-update installed at {target}");
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), (UnitActiveProbe ?? IsUnitActive)(ServiceUnitFor(target)));
        return Task.FromResult((RestartRunner ?? RunRestartPlan)(plan)); // the old instance exits itself as part of this — nothing must follow a successful call
    }

    private static bool IsUnitActive(string unit) // `systemctl is-active --quiet` exits 0 only when the unit exists AND is active — anything else (no systemd, custom unit name, stopped) takes the re-exec branch
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl", $"is-active --quiet {unit}") { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd(); // drain so a full buffer can't stall us — the exit code is all we read (--quiet prints nothing either way)
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // no systemctl at all (container, non-systemd distro) → re-exec branch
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
            AppLog.Add("self-update: re-exec started, shutting down this instance");
        }
        else
        {
            try { RunTool("systemctl", $"restart --no-block {plan.ServiceName}"); } // enqueued with systemd — its stop phase then sends us KillSignal=SIGINT (the unit's own config), which our handler turns into a graceful shutdown; the new binary starts right after
            catch (Exception ex) { return $"installed, but could not restart the service ({plan.ServiceName}): {ex.Message}"; }

            AppLog.Add($"self-update: restarting via systemctl ({plan.ServiceName})");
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
