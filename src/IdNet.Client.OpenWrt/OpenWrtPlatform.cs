using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Client.Updates;
using IdNet.Core;
using IdNet.Core.Install;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.OpenWrt;

/// <summary>The OpenWrt OS layer of <see cref="IdNet.Client.App.ClientHost"/> (spec #380): a <see cref="LinuxTun"/>
/// device via <c>/dev/net/tun</c> (kmod-tun), the REUSED <see cref="NetConfig"/> policy routing (table 200, prio
/// 96/99/100 — forwarded LAN traffic already rides it; <c>ip-full</c> provides the real <c>ip</c>) plus the LAN-gateway
/// halves (<see cref="OpenWrtGateway"/> MASQUERADE + FORWARD leak guard), the dnsmasq DNS chain
/// (<see cref="OpenWrtDns"/> / <see cref="OpenWrtSystemDns"/>) and the procd/UCI service lifecycle
/// (<see cref="OpenWrtService"/>). The router joins the mesh as an ordinary member and full-tunnels its home LAN.
/// <para/>
/// Refused by NAME (the seam's convention, never a silent no-op): the exit-node role (the router is a gateway FOR its
/// LAN, not an exit for the mesh — possible later) and per-app rows (the router cannot see LAN devices' apps). The
/// leak-guard seam (<see cref="ILeakGuard"/>) is the FORWARD guard — armed at the Connect desire, released only by
/// Disconnect or an off-tunnel target switch (the shared <c>DesktopApp</c> lifecycle drives it). Everything here needs
/// root — exactly what the binary already required.</summary>
public sealed class OpenWrtPlatform : IClientPlatform, ILeakGuard
{
    // LAN bypass CIDRs of the current session — the IPv4 part of the router's LAN truth (#419), not the configured
    // rows alone: setup, teardown and a live mode switch all carry this list.
    private IReadOnlyList<string>? _localSubnets;

    public string Name => "OpenWrt";

    /// <summary>The fw4 zone step that opens session setup (a seam so a test can pin that it runs before any routing).</summary>
    internal Action EnsureFirewallZoneAction { get; set; } = OpenWrtGateway.EnsureFirewallZone;

    /// <summary>procd adopts the service process (PPID 1) — the start-time routing drain keys on this once the one-time
    /// <c>--config</c> bootstrap is scrubbed. A manual start from a shell has the shell as its parent, so it never
    /// drains a live service's state.</summary>
    public bool IsServiceProcess => GetParentPid() == 1;

    private static int GetParentPid()
    {
        try { return GetParentPidNative(); } catch { return 0; } // a probe that cannot run reads as "not the service"
    }

    [DllImport("libc", EntryPoint = "getppid")] private static extern int GetParentPidNative();

    /// <summary>Opens the TUN as-is: <see cref="LinuxTun"/>'s failures name their translated errno (root/CAP_NET_ADMIN,
    /// <c>kmod-tun</c> for a missing module).</summary>
    public ITun CreateTun() => new LinuxTun("idnet%d", diag: m => AppLog.Debug(m));

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    /// <summary>The fw4 zone first (#406 — fw4 rejects LAN→tunnel forwarding without it; a failure throws before any
    /// routing, nothing to tear down), then the reused TUN base (catch-all at prio 100) plus the LAN MASQUERADE. The
    /// LAN bypass (#419) is the IPv4 part of the router's LAN truth — its LAN interfaces minus the WAN devices,
    /// merged with the configured rows — remembered in <see cref="_localSubnets"/> and carried by the teardown and
    /// the live mode switch, so a router whose LAN is not the seed's 192.168.1.0/24 keeps its LAN out of the tunnel
    /// instead of routing every LAN packet into table 200. A killed run can leave the prio-100 slot holding more
    /// than the idempotent teardown converges, so the catch-all re-add can die with <c>File exists</c> — drain
    /// idnet's own routing leftovers once and retry (the Linux platform's posture).</summary>
    public void SetupFullTunnel(TunnelRouting r)
    {
        EnsureFirewallZoneAction();
        var truth = OpenWrtGateway.CaptureLanTruth(r);
        _localSubnets = truth.WanCaptureOk ? OpenWrtGateway.BypassCidrs(truth.Cidrs) : r.LocalSubnets;
        try
        {
            NetConfig.SetupFullTunnel(r.Interface, r.ServerIp, _localSubnets, r.OverlayIp);
        }
        catch (Exception ex) when (ex.Message.Contains("File exists", StringComparison.Ordinal))
        {
            AppLog.Warn($"full-tunnel base install hit a leftover routing rule ({ex.Message}) — draining idnet's own routing leftovers and retrying once");
            NetConfig.CleanupRouting();
            NetConfig.SetupFullTunnel(r.Interface, r.ServerIp, _localSubnets, r.OverlayIp);
        }

        AppLog.Info($"openwrt gateway: LAN bypass {string.Join(", ", _localSubnets ?? [])}");
        OpenWrtGateway.Install(r.Interface, truth.Cidrs); // SNAT forwarded LAN traffic to the router's overlay IP
    }

    /// <summary>Best effort, never throws: the MASQUERADE half then the reused policy-routing teardown — the bypass
    /// rules go with the list this session remembered (the configured rows when no session ever set it).</summary>
    public void TeardownFullTunnel(TunnelRouting r)
    {
        OpenWrtGateway.RemoveMasq();
        NetConfig.TeardownFullTunnel(r.ServerIp, _localSubnets ?? r.LocalSubnets);
    }

    /// <summary>Refused by NAME: the router is a full-tunnel gateway FOR its LAN, not a mesh exit node (possible later).</summary>
    public string? ExitNodeUnsupported => "the exit-node role is not available on OpenWrt yet";

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported);

    /// <summary>Refused by NAME: the router cannot see LAN devices' apps, so per-app rows cannot be enforced.</summary>
    public string? AppExitNodesUnsupported => "per-app rules are not available on OpenWrt — the router cannot see LAN devices' apps";

    // Per-destination local-exit routing reuses NetConfig's dynamic ip-rule management (domain rows steer LAN traffic
    // through DNS observation); the FORWARD guard's carve-out jump lets the DIRECT allows pass.
    public string? LocalExitUnsupported => null;

    /// <summary>The fw4 zone first (#406 — LAN flows a row sends into the tunnel need it too), then the LOCAL base (no
    /// catch-all) plus the LAN MASQUERADE for the into-tunnel /32s; remembers the LAN bypass — the IPv4 part of the
    /// router's LAN truth (#419), the configured rows on a failed WAN capture — so a later live switch to full
    /// tunnel installs the same rules <see cref="SetupFullTunnel"/> would have.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        EnsureFirewallZoneAction();
        var truth = OpenWrtGateway.CaptureLanTruth(r);
        _localSubnets = truth.WanCaptureOk ? OpenWrtGateway.BypassCidrs(truth.Cidrs) : r.LocalSubnets;
        NetConfig.SetupLocalExitBase(r.Interface);
        OpenWrtGateway.Install(r.Interface, truth.Cidrs);
    }

    public void InstallGlobalTunnelDefault() => NetConfig.InstallGlobalTunnelDefault(_localSubnets);
    public void RemoveGlobalTunnelDefault() => NetConfig.RemoveGlobalTunnelDefault(_localSubnets);
    public void AddDirectRoute(IPAddress ip) => NetConfig.AddDirectRoute(ip);
    public void AddTunnelRoute(IPAddress ip) => NetConfig.AddTunnelRoute(ip);
    public void RemoveDirectRoute(IPAddress ip) => NetConfig.RemoveDirectRoute(ip);
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip);
    public void AddTunnelPrefixRoute(string cidr) => NetConfig.AddTunnelPrefixRoute(cidr);       // issue #622: the ip-row half of the LOCAL base — a whole CIDR into the tunnel
    public void RemoveTunnelPrefixRoute(string cidr) => NetConfig.RemoveTunnelPrefixRoute(cidr);
    public void AddCarveAllow(IPAddress ip) => NetConfig.AddCarveAllow(ip);   // the FORWARD guard jumps to IDNETCARVE before its DROP
    public void RemoveCarveAllow(IPAddress ip) => NetConfig.RemoveCarveAllow(ip);

    // ---- DNS chain (dnsmasq upstream → session resolver → WAN resolvers) ------------------------------------------

    /// <summary>Point dnsmasq at the session resolver (UCI snapshot first). <paramref name="serverAddress"/> is the
    /// loopback the resolver ACTUALLY bound (the engine's bind-fallback pick — dnsmasq holds plain <c>:53</c>);
    /// <paramref name="localPort"/> its port. Throws on failure — the engine degrades the session to system DNS.</summary>
    public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null)
    {
        OpenWrtDns.InstallUpstream(localPort, serverAddress);
        _dnsPort = localPort;
        _dnsAddress = serverAddress;
        _dnsRedirectActive = true;
    }

    public void TeardownDnsRedirect()
    {
        _dnsRedirectActive = false;
        OpenWrtDns.Restore(); // best effort by contract; cleanup-routing covers crashes too
    }

    /// <summary>Proof through dnsmasq (the OS resolver): a fresh name resolved through dnsmasq counted by the session
    /// resolver — the macOS-style system-path probe, not the loopback-stub dial.</summary>
    public bool DnsRedirectUsesSystemResolver => true;

    public IReadOnlyList<SystemDnsServer> DetectSystemDns() => OpenWrtSystemDns.Detect();

    // ---- network-change watch (re-apply the dnsmasq upstream on a WAN change) -------------------------------------

    private CancellationTokenSource? _watchCts;
    private int _dnsPort;
    private IPAddress? _dnsAddress;
    private volatile bool _dnsRedirectActive;

    /// <summary>The poll interval of the best-effort netifd watch (a seam so a test can drive it deterministically).</summary>
    internal TimeSpan WatchInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The WAN fingerprint a change is detected against (a seam; production reads netifd's resolver file).</summary>
    internal Func<string>? WanFingerprintProvider { get; set; }

    /// <summary>Deliver network-change notifications (issue #177) and re-apply the dnsmasq upstream when the WAN
    /// resolvers move (a dnsmasq restart briefly drops LAN DNS — the accepted residual risk). Best-effort: a watch that
    /// cannot start simply never fires (the dead-link deadline stays the fallback).</summary>
    public void WatchNetworkChanges(Action onChange)
    {
        var cts = new CancellationTokenSource();
        _watchCts?.Cancel();
        _watchCts = cts;
        var fingerprint = WanFingerprintProvider ?? DefaultWanFingerprint;
        var interval = WatchInterval;
        _ = Task.Run(async () =>
        {
            string? last = null;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var current = fingerprint();
                    if (last is not null && !string.Equals(current, last, StringComparison.Ordinal))
                    {
                        onChange();
                        ReapplyDnsUpstream();
                    }

                    last = current;
                }
                catch { /* best effort — the watch never throws into the host */ }

                try { await Task.Delay(interval, cts.Token); }
                catch { break; }
            }
        });
    }

    private static string DefaultWanFingerprint()
    {
        try { return File.ReadAllText("/tmp/resolv.conf.auto"); }
        catch { return ""; }
    }

    private void ReapplyDnsUpstream()
    {
        if (!_dnsRedirectActive)
        {
            return;
        }

        try { OpenWrtDns.InstallUpstream(_dnsPort, _dnsAddress); }
        catch (Exception ex) { AppLog.Warn($"dns: could not re-apply the dnsmasq upstream after a network change ({ex.Message})"); }
    }

    // ---- crash recovery / leftovers probe -------------------------------------------------------------------------

    /// <summary>Crash recovery for <c>cleanup-routing</c>: the reused routing drain (which also drains the carve-out
    /// chains), the LAN MASQUERADE and the dnsmasq snapshot restore, plus the per-destination route leftovers. Spec
    /// #319: the FORWARD guard is NOT lifted here — a standing connect desire owns it; only the manual
    /// <c>cleanup-routing</c> removes it through <see cref="CleanupLeakGuardDebris"/> (the ILeakGuard.Remove below).</summary>
    public void CleanupRouting()
    {
        NetConfig.CleanupRouting();
        OpenWrtGateway.RemoveMasq();
        OpenWrtDns.Restore();
        LocalExitRouter.CleanupLeftovers(this);
        DohProviderRoutes.CleanupLeftovers(this);
        DirectEndpointRoutes.CleanupLeftovers(this);
    }

    public bool RoutingLeftoversPresent() => RoutingLeftoversPresent(includeLeakGuard: true);

    public bool RoutingLeftoversPresent(bool includeLeakGuard = true) =>
        NetConfig.RoutingLeftoversPresent(TryCapture("ip", "rule show"),
            [TryCapture("iptables", "-t nat -S"), TryCapture("iptables", "-t mangle -S"), TryCapture("ip6tables", "-S")], includeLeakGuard)
        || OpenWrtGateway.LeftoversPresent(TryCapture("iptables", "-t nat -S"), TryCapture("iptables", "-S"), TryCapture("ip6tables", "-S"), includeLeakGuard)
        || OpenWrtDns.LeftoversPresent()
        || (includeLeakGuard && OpenWrtGateway.OffloadLeftoversPresent()); // the offload disable rides the guard — a keep run leaves it standing on purpose

    /// <summary>The reset drains kernel routing/firewall state, so it needs root — the same privilege every install
    /// here needs.</summary>
    public string? NetworkResetUnavailableReason =>
        (IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess)
            ? null
            : "network settings reset needs root — run the client as its service or with sudo";

    // ---- leak guard (the FORWARD guard) ---------------------------------------------------------------------------

    public void Install(GuardPolicy policy) => OpenWrtGateway.InstallGuard(policy);
    public void Refresh(GuardPolicy policy) => OpenWrtGateway.InstallGuard(policy); // converge: re-fill the chains, leave an already-disabled offload alone
    public bool Remove() => OpenWrtGateway.RemoveGuard(); // spec #349: the VERIFIED result (true only when read back gone)
    public bool GuardInstalled => OpenWrtGateway.GuardInstalled;

    // ---- LuCI CORS origin allowlist --------------------------------------------------------------------------------

    /// <summary>The router's own LuCI origin(s), derived from the UCI <c>web_host</c> (the LAN address the SPA/API binds
    /// for LuCI). Empty when unset/loopback — a loopback bind is not reachable from a LAN browser, so no cross-origin
    /// allow is offered. The per-request Bearer check is unchanged.</summary>
    public IReadOnlyList<string> WebCorsOrigins
    {
        get
        {
            var host = (WebHostProvider ?? DefaultWebHost)();
            if (string.IsNullOrWhiteSpace(host) || IsLoopbackHost(host))
            {
                return [];
            }

            return [$"http://{host}", $"https://{host}"];
        }
    }

    internal Func<string?>? WebHostProvider { get; set; }

    private string? DefaultWebHost()
    {
        try
        {
            var result = CommandRunner.Run("uci", ["get", "idnet.main.web_host"], ProbeTimeout);
            return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
        }
        catch { return null; }
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    // ---- self-update install + restart (procd seam) ---------------------------------------------------------------

    /// <summary>The restart after an in-place self-update: when this binary runs as the procd service,
    /// <c>/etc/init.d/idnet restart</c> — otherwise re-exec the new binary with exactly the args that started this
    /// process. Pure: tests assert both branches without touching procd.</summary>
    internal static SelfRestart PlanSelfRestart(string executable, string[] args, bool serviceActive) =>
        serviceActive ? SelfRestart.Service(executable, OpenWrtService.InitPath) : SelfRestart.Reexec(executable, args);

    internal Func<string?>? ExecutablePathProvider { get; set; }
    internal Func<bool>? ServiceActiveProbe { get; set; }
    internal Func<SelfRestart, string?>? RestartRunner { get; set; }

    private bool DefaultServiceActive() => File.Exists(InitScriptPath) && IsServiceProcess;

    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (target is null || !File.Exists(target))
        {
            return Task.FromResult<string?>("cannot determine this process's executable path — install the update manually from the latest release at https://github.com/idchrono/id-network/releases/latest");
        }

        var replaceError = SelfInstall.ReplaceExecutable(stagedFile, target); // write-new + chmod 0755 + rename-over (atomic)
        if (replaceError is not null) { return Task.FromResult<string?>(replaceError); }

        AppLog.Info($"self-update installed at {target}");
        var plan = PlanSelfRestart(target, SelfInstall.OwnArguments(), (ServiceActiveProbe ?? DefaultServiceActive)());
        return Task.FromResult((RestartRunner ?? RunRestartPlan)(plan));
    }

    private string? RunRestartPlan(SelfRestart plan)
    {
        if (!plan.ViaService)
        {
            try
            {
                using var spawned = Process.Start(SelfInstall.ReexecStartInfo(plan))!; // not waited on: it must outlive us — the start info carries the hand-over (our PID in IDNET_REEXEC_PARENT_PID), so the child waits for our exit before it binds the channel (issue #417)
            }
            catch (Exception ex) { return $"installed, but could not start the new binary ({plan.Executable}): {ex.Message} — start it manually"; }

            SelfInstall.RaiseSigterm();
            AppLog.Info("self-update: re-exec started, shutting down this instance");
        }
        else
        {
            try { RunTool(plan.ServiceName!, "restart"); } // /etc/init.d/idnet restart — procd stops us (SIGTERM → graceful teardown) and starts the new binary
            catch (Exception ex) { return $"installed, but could not restart the service ({plan.ServiceName}): {ex.Message}"; }

            AppLog.Info($"self-update: restarting via procd ({plan.ServiceName})");
        }

        return null;
    }

    // ---- service install / uninstall (procd + UCI) ----------------------------------------------------------------

    internal string InitScriptPath => InitPathOverride ?? OpenWrtService.InitPath;
    internal string UciConfigPath => UciPathOverride ?? OpenWrtService.UciPath;
    internal string? InitPathOverride { get; set; }
    internal string? UciPathOverride { get; set; }
    internal Func<bool>? IsRootProbe { get; set; }
    internal Func<string>? CurrentVersionProvider { get; set; }
    internal Func<string>? StateDirectoryProvider { get; set; }
    internal IProcessRunner? ServiceRunner { get; set; }
    internal Action? RoutingDrain { get; set; }
    internal Func<Task>? WaitPause { get; set; }

    private IProcessRunner Runner => ServiceRunner ??= new ProcessRunner();
    private string StateDirectory => (StateDirectoryProvider ?? (() => ConfigPaths.Directory))();
    private string CurrentVersion => (CurrentVersionProvider ?? (() => AppVersion.Current))();

    private void DrainUninstallRouting()
    {
        CleanupRouting();
        Remove(); // uninstall ends the connect desire — the standing block leaves with the service (#319)
    }

    public async Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? OpenWrtService.DefaultPrefix : o.Prefix!;
        var target = Path.Combine(prefix, OpenWrtService.InstalledBinaryName);
        var initPath = InitScriptPath;
        var uciPath = UciConfigPath;
        var source = ExecutablePathProvider?.Invoke() ?? SelfInstall.CurrentExecutablePath();
        if (source is null || !File.Exists(source))
        {
            return ServiceInstallResult.Fail("cannot determine this process's executable path — download the client again from the latest release at https://github.com/idchrono/id-network/releases/latest");
        }

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ install -m 0755 '{source}' '{target}'",
                $"+ write {initPath} (procd init, DOTNET_BUNDLE_EXTRACT_BASE_DIR={OpenWrtService.BundleExtractDir})",
                File.Exists(uciPath) ? $"+ keep {uciPath} (the operator's lifecycle options survive an update)" : $"+ write {uciPath} (enabled=1, web_host='{o.WebHost ?? ""}', join='{o.Join ?? ""}')",
                $"+ {initPath} enable && {initPath} start",
            };
            return ServiceInstallResult.Success([.. plan]);
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview.");
        }

        var lines = new List<string>();
        try
        {
            if (File.Exists(initPath))
            {
                // Existing service: UPDATE IN PLACE. The init/UCI are never rewritten — a hand-pinned web_host/join
                // must survive (spec #215), and the version guard keeps a stale downloaded binary from downgrading a host.
                var installed = ReadInstalledVersion(target);
                var comparison = installed is null ? 1 : AppVersion.Compare(CurrentVersion, installed);
                if (installed is not null && comparison < 0 && !o.Force)
                {
                    return ServiceInstallResult.Fail($"refusing to downgrade: the installed client is v{installed}, this binary is v{CurrentVersion} — pass --force to reinstall");
                }

                if (installed is not null && comparison == 0 && !o.Force)
                {
                    if (IsActive(initPath))
                    {
                        return ServiceInstallResult.Success($"already up to date (v{installed}) — service is running", $"service: {initPath} status");
                    }

                    var ensureStart = RunServiceTool(initPath, ["start"], timeout: ProcessRunner.ServiceLifecycleTimeout);
                    if (ensureStart is not null || !await WaitActive(initPath))
                    {
                        return ServiceInstallResult.Fail($"the service is not running — start it manually: {initPath} start");
                    }

                    return ServiceInstallResult.Success($"already up to date (v{installed}) — service was not running; started it");
                }

                lines.Add("stopping idnet");
                RunServiceTool(initPath, ["stop"], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
                var replaceError = SelfInstall.ReplaceExecutable(source, target);
                if (replaceError is not null)
                {
                    RunServiceTool(initPath, ["start"], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
                    return ServiceInstallResult.Fail($"{replaceError} — the previous binary was kept and the service restarted.");
                }

                var startError = RunServiceTool(initPath, ["start"], timeout: ProcessRunner.ServiceLifecycleTimeout);
                if (startError is not null || !await WaitActive(initPath))
                {
                    return ServiceInstallResult.Fail($"the service did not become active after the update — start it manually: {initPath} start");
                }

                lines.Add($"updated to v{CurrentVersion} and restarted idnet.");
                return ServiceInstallResult.Success([.. lines]);
            }

            // First install.
            ServiceFiles.CopyExecutable(source, target);
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(initPath)!);
            File.WriteAllText(initPath, OpenWrtService.RenderProcdInit(target, o.WebPort));
            if (OperatingSystem.IsLinux()) { File.SetUnixFileMode(initPath, Executable0755); } // the procd init must be executable
            ServiceFiles.EnsureDirectory(Path.GetDirectoryName(uciPath)!);
            if (!File.Exists(uciPath))
            {
                File.WriteAllText(uciPath, OpenWrtService.RenderUciConfig(enabled: true, o.WebHost, o.Join));
            }

            var enableError = RunServiceTool(initPath, ["enable"]);
            if (enableError is not null)
            {
                return ServiceInstallResult.Fail(enableError);
            }

            var installStartError = RunServiceTool(initPath, ["start"], timeout: ProcessRunner.ServiceLifecycleTimeout);
            if (installStartError is not null || !await WaitActive(initPath))
            {
                return ServiceInstallResult.Fail($"the service did not become active after install — start it manually: {initPath} start");
            }

            lines.Add($"installed {target} and started idnet (procd) as root.");
            lines.AddRange(NextSteps(o.WebPort));
            return ServiceInstallResult.Success([.. lines]);
        }
        catch (Exception ex)
        {
            return ServiceInstallResult.Fail($"install failed: {ex.Message}");
        }
    }

    public Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions o, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = string.IsNullOrWhiteSpace(o.Prefix) ? OpenWrtService.DefaultPrefix : o.Prefix!;
        var target = Path.Combine(prefix, OpenWrtService.InstalledBinaryName);
        var initPath = InitScriptPath;
        var uciPath = UciConfigPath;

        if (o.DryRun)
        {
            var plan = new List<string>
            {
                $"+ {initPath} stop && {initPath} disable",
                "+ cleanup-routing + FORWARD-guard removal + dnsmasq restore (drain the host state, then lift the standing block — #319)",
                $"+ uci delete firewall.{OpenWrtGateway.FirewallForwardingSection} firewall.{OpenWrtGateway.FirewallZone} + fw4 reload (the idnet zone)",
                $"+ rm -f {initPath} {uciPath}",
                $"+ rm -f {target}",
                o.PurgeData ? $"+ rm -rf {StateDirectory}" : $"+ keep {StateDirectory} (pass --purge-data to delete it)",
            };
            return Task.FromResult(ServiceInstallResult.Success([.. plan]));
        }

        if (!(IsRootProbe?.Invoke() ?? Environment.IsPrivilegedProcess))
        {
            return Task.FromResult(ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview."));
        }

        var lines = new List<string>();
        try
        {
            RunServiceTool(initPath, ["stop"], bestEffort: true, timeout: ProcessRunner.ServiceLifecycleTimeout);
            RunServiceTool(initPath, ["disable"], bestEffort: true);
            (RoutingDrain ?? DrainUninstallRouting)();
            lines.Add("drained the routing/DNS state and removed the FORWARD leak guard.");
            lines.Add(RemoveFirewallZone());
            TryDelete(initPath);
            TryDelete(uciPath);
            TryDelete(target);
            lines.Add($"removed {initPath}, {uciPath} and {target}.");
            if (o.PurgeData)
            {
                TryDeleteDirectory(StateDirectory);
                lines.Add($"purged {StateDirectory}.");
            }
            else
            {
                lines.Add($"kept {StateDirectory} — pass --purge-data to delete it.");
            }

            return Task.FromResult(ServiceInstallResult.Success([.. lines]));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ServiceInstallResult.Fail($"uninstall failed: {ex.Message}"));
        }
    }

    /// <summary>#406: delete the fw4 zone <c>idnet</c> and its <c>lan → idnet</c> forwarding, commit, reload fw4 — through
    /// the recordable <see cref="RunServiceTool"/> seam, best effort (an absent section reads as success). A failed
    /// commit or reload is named with the manual recipe, never reported as removed.</summary>
    private string RemoveFirewallZone()
    {
        string? failure = null;
        foreach (var c in OpenWrtGateway.FirewallZoneRemoveCommands())
        {
            var error = RunServiceTool(c.Tool, ProcessRunner.SplitArguments(c.Arguments), bestEffort: true);
            if (error is not null && !c.Quiet)
            {
                failure ??= error;
            }
        }

        return failure is null
            ? $"removed the fw4 zone '{OpenWrtGateway.FirewallZone}'."
            : $"could not remove the fw4 zone '{OpenWrtGateway.FirewallZone}' ({failure}) — remove it by hand: uci delete firewall.{OpenWrtGateway.FirewallForwardingSection}; uci delete firewall.{OpenWrtGateway.FirewallZone}; uci commit firewall; /etc/init.d/firewall reload";
    }

    /// <summary>#277: remove the one-time first-boot <c>join</c> option from UCI once its token is consumed by the first
    /// successful import — a standing config must not carry a claimable or burnable one. Best effort, never throws.</summary>
    public void ScrubBootstrapArgs()
    {
        try
        {
            RunServiceTool("uci", ["delete", "idnet.main.join"], bestEffort: true);
            RunServiceTool("uci", ["commit", "idnet"], bestEffort: true);
        }
        catch
        {
            // best-effort defence in depth (#277): the token is one-time with a 10-min TTL — a failed scrub is never fatal
        }
    }

    private IReadOnlyList<string> NextSteps(int? webPort) =>
    [
        $"service: {OpenWrtService.InitPath} status|start|stop|restart",
        $"enable : uci set idnet.main.enabled='1' && uci commit idnet && {OpenWrtService.InitPath} restart",
        "remove : idnet-client-openwrt uninstall-service",
        webPort is { } port
            ? $"web ui : set uci idnet.main.web_host to the LAN address, then open http://<router>:{port}/ — the token is in {Path.Combine(StateDirectory, "web-token")} (LuCI reads it via rpcd)"
            : "web ui : disabled (--web off)",
    ];

    private string? ReadInstalledVersion(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var result = Runner.Run(path, ["--version"]);
            if (result.ExitCode != 0)
            {
                return null;
            }

            var token = result.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            return token is { Length: > 1 } && token[0] == 'v' ? token[1..] : null;
        }
        catch
        {
            return null;
        }
    }

    private const int ActiveProbeAttempts = 10;

    private async Task<bool> WaitActive(string initPath)
    {
        for (var attempt = 0; attempt < ActiveProbeAttempts; attempt++)
        {
            if (IsActive(initPath))
            {
                return true;
            }

            await (WaitPause ?? StaticWaitPause)();
        }

        return false;
    }

    private static Task StaticWaitPause() => Task.Delay(200);

    private bool IsActive(string initPath)
    {
        try { return Runner.Run(initPath, ["running"], ProbeTimeout).ExitCode == 0; }
        catch { return false; }
    }

    private string? RunServiceTool(string fileName, IReadOnlyList<string> args, bool bestEffort = false, TimeSpan? timeout = null)
    {
        try
        {
            var result = timeout is { } bound ? Runner.Run(fileName, args, bound) : Runner.Run(fileName, args);
            if (result.ExitCode == 0)
            {
                return null;
            }

            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput.Trim() : result.StandardError.Trim();
            return $"{fileName} {string.Join(' ', args)} failed: {detail}";
        }
        catch (Exception ex)
        {
            return bestEffort ? $"{fileName} unavailable ({ex.Message})" : $"{fileName} failed: {ex.Message}";
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); } } catch { /* best effort */ }
    }

    // ---- read-only probe plumbing ---------------------------------------------------------------------------------

    private static readonly ProcessRunner CommandRunner = new();
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private static string? TryCapture(string fileName, string arguments)
    {
        try
        {
            var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
            return result.ExitCode == 0 ? result.StandardOutput : null;
        }
        catch { return null; } // probe-only: unreadable ≠ leftover
    }

    private static void RunTool(string fileName, string arguments)
    {
        var result = CommandRunner.Run(fileName, ProcessRunner.SplitArguments(arguments));
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }

    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
}
