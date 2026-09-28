using System.Net;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Client.Platform;
using IdNet.Client.Rules;

namespace IdNet.Client.Linux.ExtendedMode;

/// <summary>Linux extended mode for one tunnel session: the per-app cgroup watcher (<see cref="ProcessWatcher"/>)
/// and the per-domain DNS interceptor (<see cref="DnsInterceptor"/>) behind the marked-:53 redirect, on top of the
/// nftables/ip-rule scaffolding in <see cref="NetConfig.SetupExtendedRouting"/>. Lifted verbatim out of the engine
/// when the OS layer was split out — same best-effort contract: a failure logs and continues, it never takes the
/// tunnel down. Rules are snapshotted from their stores at session start; mid-session edits apply on reconnect.</summary>
public sealed class LinuxExtendedMode : IExtendedModeRuntime
{
    private readonly Action<string> _log;
    private ProcessWatcher? _watcher;
    private DnsInterceptor? _interceptor;

    public LinuxExtendedMode(Action<string> log) => _log = log;

    public IReadOnlyDictionary<string, DnsCacheEntry> DnsCache => _interceptor?.GetCache() ?? new Dictionary<string, DnsCacheEntry>();

    public void SetupRouting(string iface, IReadOnlyList<string>? localSubnets) =>
        NetConfig.SetupExtendedRouting(iface, localSubnets: localSubnets);

    /// <summary>Best effort and independent of <see cref="Dispose"/>, which runs first on the teardown path (the
    /// cgroup members must be restored before their marking rule goes away).</summary>
    public void TeardownRouting(IReadOnlyList<string>? localSubnets)
    {
        try { NetConfig.TeardownExtendedRouting(localSubnets: localSubnets); } catch { /* teardown path */ }
    }

    public void Start(DnsEndpoint? meshDns)
    {
        try
        {
            var appRules = AppRuleStore.Load().Where(r => r.Enabled).ToList();
            if (appRules.Count > 0 && !ProcessWatcher.CgroupsAvailable())
                _log("no cgroup v2 hierarchy on this host — per-app rules inactive");
            else if (appRules.Count > 0)
            {
                _watcher = new ProcessWatcher(appRules, _log);
                _watcher.Start(); // throws when the cgroup leaf cannot be created (needs root)
                _log($"per-app routing ON — {appRules.Count} rule(s), matched processes move to /sys/fs/cgroup/{AppRouting.CgroupName}/apps");
            }
        }
        catch (Exception ex)
        {
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
            _log($"per-app routing unavailable: {ex.Message} — domain rules unaffected");
        }

        TryStartDnsInterceptor(meshDns, DomainRuleStore.Load().Where(r => r.Enabled).ToList());
    }

    /// <summary>A late-arriving policy activates domain rules that were skipped at connect; an updated one
    /// re-points the running interceptor's mesh upstream.</summary>
    public void OnDnsPolicy(DnsEndpoint? meshDns)
    {
        if (meshDns is null || !IPAddress.TryParse(meshDns.Ip, out var ip)) return;
        if (_interceptor is null) TryStartDnsInterceptor(meshDns, DomainRuleStore.Load().Where(r => r.Enabled).ToList());
        else _interceptor.SetMeshUpstreams([new IPEndPoint(ip, meshDns.Port)]);
    }

    /// <summary>Starts the DNS interceptor + IDNET_EXT_DNS redirect when there are enabled domain rules. Needs the
    /// server's DNS policy endpoint as mesh upstream; without it the rules stay inactive until a policy arrives
    /// (<see cref="OnDnsPolicy"/>) or the session reconnects. On failure nothing is left half-installed.</summary>
    private void TryStartDnsInterceptor(DnsEndpoint? meshDns, IReadOnlyList<DomainRule> rules)
    {
        if (_interceptor is not null || rules.Count == 0) return; // already running / nothing to route
        if (meshDns is null || !IPAddress.TryParse(meshDns.Ip, out var ip))
        {
            _log("no server DNS policy yet — domain rules inactive until the policy arrives or reconnect");
            return;
        }
        try
        {
            var engine = new DomainRuleEngine(rules);
            _interceptor = new DnsInterceptor(DnsInterceptor.DefaultPort, engine, [new IPEndPoint(ip, meshDns.Port)], SystemDns.Nameservers(), _log);
            _interceptor.Start(); // throws when 127.0.0.1:1053 is taken — the redirect must not point at a dead port
            AppRouting.InstallDnsRedirect(DnsInterceptor.DefaultPort);
            _log($"per-domain routing ON — {rules.Count} rule(s), mesh DNS {meshDns.Ip}:{meshDns.Port}, marked :53 → 127.0.0.1:{DnsInterceptor.DefaultPort}");
        }
        catch (Exception ex)
        {
            try { _interceptor?.Dispose(); } catch { }
            _interceptor = null;
            AppRouting.RemoveDnsRedirect(); // never leave a redirect pointing at a dead port
            _log($"per-domain routing unavailable: {ex.Message}");
        }
    }

    public void Dispose()
    {
        try { _watcher?.Dispose(); } catch { /* best effort */ }
        _watcher = null;
        try { _interceptor?.Dispose(); } catch { /* best effort */ }
        _interceptor = null;
    }
}
