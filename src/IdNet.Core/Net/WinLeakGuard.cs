using System.Net;
using System.Text;
using System.Text.Json;

namespace IdNet.Core.Net;

/// <summary>The Windows form of the leak guard (the WFP twin of Linux' <see cref="LeakGuard"/> chain and macOS'
/// <see cref="PfLeakGuard"/> block, plan leak-guard-desktop): flip the active firewall profile's default OUTBOUND action
/// to <c>Block</c> and open the allow-list back up with named rules — the profile block is what keeps the internet away
/// while the tunnel is supposed to carry it, the rules are what keeps the LAN, the mesh space, and idnet's own
/// reach-the-server traffic alive. Loopback needs no rule (WFP exempts it), DHCP/NDP ride Windows' own kernel-priority
/// exemptions, and INPUT is untouched — the machine stays reachable FROM the LAN.
/// <para/>
/// Snapshot discipline is <see cref="WinDnsOverride"/>'s: the current <c>Firewall Policy</c> string is captured to a
/// state file (atomic temp+rename) BEFORE anything changes, and survives crashes as the restore memory — teardown and
/// <c>cleanup-routing</c> restore it exactly. The rules themselves are group-deletable without any state file
/// (<c>DisplayGroup "idnet leak guard"</c>), so debris is always removable; a corrupt state file is deleted but its
/// block is NOT lifted — when the original policy is unknown, staying blocked is the honest (leak-safe) answer, and the
/// doctor names <c>cleanup-routing</c>.</summary>
/// <remarks><para>Tunnel-interface exemption: <c>New-NetFirewallRule -InterfaceAlias</c> (the documented interface-bound
/// form the spec's risk list flagged — netsh's <c>add rule</c> has no interface parameter) bound to the live session's
/// adapter name, carried by <see cref="GuardPolicy.TunnelInterface"/> at refresh; alongside it a destination-scoped
/// belt allows the mesh space (a rule an app's packet matches once its destination is in <c>100.64.0.0/10</c>, no
/// interface plumbing needed). The exe-scoped "self" rule (<c>-Program</c> = the running client's path) is the Windows
/// twin of Linux' fwmark: control, data and DoH all belong to this one process.</para>
/// <para>Writes run behind <see cref="WinDnsOverride"/>'s exec seam (netsh + powershell — the same posture as the DNS
/// override: documented tools, an injectable runner, elevation inherited from the service); the pure parts
/// (policy parse, profile args, rule scripts, state round-trip) are testable off-Windows.</para></remarks>
public static class WinLeakGuard
{
    /// <summary>Every rule this guard creates carries it — deletion-by-group needs no state file.</summary>
    internal const string RuleGroup = "idnet leak guard";

    /// <summary>Spec #373: the carve-out rules' own display group — the per-destination guard allows
    /// <c>LocalExitRouter</c> installs for DIRECT carve-outs. A SEPARATE group on purpose: the guard's convergence
    /// (<see cref="InstallScript"/>) deletes ONLY <see cref="RuleGroup"/> — a literal display-group match never
    /// reaches this one — so the carve contents outlive every arm/refresh natively (Windows keeps the default no-op
    /// <c>ResyncCarveAllows</c>, the same reason Linux' IDNETCARVE chains do). Group-deletable without a state file,
    /// the same posture as <see cref="RuleGroup"/>.</summary>
    internal const string CarveRuleGroup = "idnet leak guard carve";

    /// <summary>The guard's rule-name suffixes (<c>idnet-guard-&lt;name&gt;</c>) in install order — the probe enumerates
    /// exactly these; conditional ones (tunnel/server/doh/lan) are only required when the expected policy has their data,
    /// the same rule <see cref="InstallScript"/> follows.</summary>
    public static readonly IReadOnlyList<string> RuleNames = ["self", "tunnel", "mesh", "server-tcp", "server-udp", "doh", "lan"];

    /// <summary>What the restore memory holds: the profile's <c>Firewall Policy</c> string exactly as <c>netsh advfirewall
    /// show currentprofile</c> printed it (e.g. "BlockInbound,AllowOutbound") — restoring re-applies it verbatim.</summary>
    internal sealed record State(string FirewallPolicy);

    // ---- production flows (Windows-gated; the tools run behind the exec seam) --------------------------------------

    /// <summary>Arm the guard (Windows, needs elevation — the service already is): snapshot the current policy (once — a
    /// standing snapshot from a crashed run is the TRUE original and is never overwritten), converge the rule group,
    /// then flip the profile's outbound to Block. Throws with the failing tool's output when a step fails; the snapshot
    /// stays either way — it is the restore memory, not an install marker.</summary>
    public static void Install(string statePath, GuardPolicy policy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("the Windows leak guard needs WFP (netsh + powershell) — run it on Windows");
        }

        ArgumentNullException.ThrowIfNull(policy);
        if (LoadState(statePath) is null)
        {
            var shown = Exec("netsh", "advfirewall show currentprofile");
            var saved = ParseFirewallPolicy(shown.Output);
            if (saved is null)
            {
                throw new Exception($"could not read the current firewall policy (`netsh advfirewall show currentprofile`): {Tail(shown.Output)}");
            }

            SaveState(statePath, new State(saved)); // BEFORE any mutation: the crash-safe memory of what to restore
        }

        var rules = Exec("powershell", Encoded(InstallScript(policy, Environment.ProcessPath ?? "idnet")));
        if (rules.ExitCode != 0)
        {
            throw new Exception($"installing the leak-guard rules failed: {Tail(rules.Output)}");
        }

        var flip = Exec("netsh", BlockOutboundArgs(LoadState(statePath)?.FirewallPolicy ?? throw new Exception("the guard snapshot vanished mid-install")));
        if (flip.ExitCode != 0)
        {
            throw new Exception($"blocking outbound traffic failed: {Tail(flip.Output)} — the guard is NOT active, retry");
        }
    }

    /// <summary>Disarm (explicit Disconnect and the crash drain): delete the rule group AND the carve-out group
    /// (always — no state needed; spec #373: the carve allows are session-scoped, they go with the guard they existed
    /// for), restore the saved policy when the snapshot is trustworthy, and only then forget it. A corrupt snapshot is deleted
    /// but its block is left standing: restoring an UNKNOWN policy could hand back a wider-open state than the user had,
    /// and an honest block beats a guess (the doctor points at <c>cleanup-routing</c>). Best-effort, never throws.</summary>
    public static void Remove(string statePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Exec("powershell", Encoded(RemoveScript())); // rules by group — works with no state file at all
            var state = LoadState(statePath, out var corrupt);
            if (corrupt)
            {
                TryDelete(statePath); // unreadable memory, unknown origin: drop the memory, keep the block (leak-safe)
                return;
            }

            if (state is null)
            {
                return; // nothing was ever installed (or already removed)
            }

            var restore = Exec("netsh", RestorePolicyArgs(state.FirewallPolicy));
            if (restore.ExitCode == 0)
            {
                TryDelete(statePath); // restored exactly — the memory is spent
            }
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>Cheap installed-ness the lifecycle mirrors into the status: our snapshot standing (the doctor's probe
    /// checks the actual profile + rules against it).</summary>
    public static bool IsInstalled(string statePath) => OperatingSystem.IsWindows() && File.Exists(statePath);

    // ---- per-destination guard allows (spec #373): the WFP rules in the guard's carve-out group -------------------
    // The guard's profile block would kill the very traffic AddDirectRoute sends out this device, so every DIRECT
    // carve-out rides an Outbound-Allow rule in CarveRuleGroup (LocalExitRouter composes allow-then-route). The
    // group's contents belong to the router — the guard's convergence touches ONLY RuleGroup, so they outlive every
    // arm/refresh — and they drain with the session: disarm deletes the whole group, cleanup-routing drains it.

    /// <summary>Spec #373: allow one destination through the guard's carve-out group (Windows, needs elevation — the
    /// service already is): converge its rule (delete-then-add, so a re-apply never fails on "rule already exists").
    /// Throws with the failing tool's output when the add fails — the router retries on its next change.</summary>
    public static void AddCarveAllow(IPAddress ip)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("the Windows carve-out allow needs WFP (powershell) — run it on Windows");
        }

        var result = Exec("powershell", Encoded(CarveAllowScript(ip)));
        if (result.ExitCode != 0)
        {
            throw new Exception($"adding the carve-out allow for {ip} failed: {Tail(result.Output)}");
        }
    }

    /// <summary>Spec #373: remove one carve-out allow again (best effort, never throws — the quiet twin of
    /// <see cref="AddCarveAllow"/>; a stale rule is inert without its route). Session teardown and crash recovery go
    /// through this too.</summary>
    public static void RemoveCarveAllow(IPAddress ip)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try { Exec("powershell", Encoded(CarveRemoveScript(ip))); } // the exit code is ignored by contract: the script is silent-continue, and a failure here is the drain's problem, not the session's
        catch { /* best effort by contract */ }
    }

    /// <summary>Spec #373: the cleanup-routing drain of the carve-out group — the per-destination allows are
    /// session-scoped kernel state, so they die with the session even when the state file that listed them was lost.
    /// The guard group itself is NOT touched (#319: cleanup-routing never lifts the guard — the disarm's
    /// <see cref="RemoveScript"/> removes both). Best effort, never throws; off-Windows a no-op, like <see cref="Remove"/>.</summary>
    public static void DrainCarveRules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try { Exec("powershell", Encoded(CarveDrainScript())); }
        catch { /* best effort by contract */ }
    }

    // ---- pure / testable off-Windows ---------------------------------------------------------------

    /// <summary>Extract the current profile's <c>Firewall Policy</c> value from <c>netsh advfirewall show currentprofile</c>
    /// output (the comma pair like <c>BlockInbound,AllowOutbound</c>), null when no such line exists (exposed for tests).</summary>
    internal static string? ParseFirewallPolicy(string? netshShowOutput)
    {
        foreach (var raw in (netshShowOutput ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Firewall Policy", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[("Firewall Policy".Length)..].Trim().Trim(':', ' ');
            var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2 && parts[0].EndsWith("inbound", StringComparison.OrdinalIgnoreCase)
                && parts[1].EndsWith("outbound", StringComparison.OrdinalIgnoreCase)
                ? $"{parts[0]},{parts[1]}"
                : null;
        }

        return null;
    }

    /// <summary>The netsh args that block outbound while KEEPING the profile's inbound semantics exactly as found
    /// (exposed for tests — INPUT-shaped state is never ours to change).</summary>
    internal static string BlockOutboundArgs(string savedPolicy) =>
        $"advfirewall set currentprofile firewallpolicy={savedPolicy.Split(',')[0].Trim()},blockoutbound";

    /// <summary>The netsh args that re-apply the saved policy verbatim (exposed for tests).</summary>
    internal static string RestorePolicyArgs(string savedPolicy) => $"advfirewall set currentprofile firewallpolicy={savedPolicy}";

    /// <summary>The PowerShell that converges the guard's rule group: delete the group (crash convergence), then add —
    /// self (the exe: the WFP twin of the fwmark), tunnel interface + mesh space (session traffic), server ports and
    /// pinned DoH (the control path must stay reachable to lift the block at all), and the LANs. <c>-ErrorActionPreference
    /// Stop</c> + exit codes: a failed rule fails the install (exposed for tests).</summary>
    internal static string InstallScript(GuardPolicy policy, string programPath)
    {
        var s = new StringBuilder();
        s.Append("$ErrorActionPreference='Stop';try{Get-NetFirewallRule -DisplayGroup '").Append(RuleGroup)
            .Append("' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;");
        Rule(s, "self", $"-Program '{PsQuote(programPath)}'");
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            Rule(s, "tunnel", $"-InterfaceAlias '{PsQuote(tun)}'"); // the interface-bound allow (spec spike answer: New-NetFirewallRule is the documented form)
        }

        Rule(s, "mesh", $"-RemoteAddress '{ExitNode.OverlaySpace}'"); // destination-scoped belt for mesh-bound flows, independent of interface plumbing
        var servers = string.Join(",", policy.ServerAddresses.Distinct());
        if (servers.Length > 0)
        {
            Rule(s, "server-tcp", $"-Protocol TCP -RemotePort {policy.ControlTcpPort} -RemoteAddress '{servers}'");
            Rule(s, "server-udp", $"-Protocol UDP -RemotePort {policy.ControlUdpPort} -RemoteAddress '{servers}'");
        }

        var doh = string.Join(",", (policy.DoHAddresses ?? []).Distinct());
        if (doh.Length > 0)
        {
            Rule(s, "doh", $"-Protocol TCP -RemotePort 443 -RemoteAddress '{doh}'");
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Distinct()) // plain DNS forwarders (plan dns-forwarding #135): both transports, one rule pair per entry
        {
            Rule(s, $"plain-udp-{addr}-{port}", $"-Protocol UDP -RemotePort {port} -RemoteAddress '{PsQuote(addr)}'");
            Rule(s, $"plain-tcp-{addr}-{port}", $"-Protocol TCP -RemotePort {port} -RemoteAddress '{PsQuote(addr)}'");
        }

        var lan = string.Join(",", policy.LanCidrs.Where(c => c.Contains(':') || c.Contains('.')).Distinct());
        if (lan.Length > 0)
        {
            Rule(s, "lan", $"-RemoteAddress '{lan}'"); // v4 + v6 CIDRs both fit -RemoteAddress
        }

        s.Append("exit 0}catch{Write-Output $_;exit 1}");
        return s.ToString();

        void Rule(StringBuilder sb, string name, string conditions) => sb
            .Append($"New-NetFirewallRule -DisplayGroup '{RuleGroup}' -Name 'idnet-guard-").Append(name)
            .Append($"' -DisplayName '{RuleGroup}: ").Append(name).Append("' -Direction Outbound -Action Allow ")
            .Append(conditions).Append(" -Profile Any | Out-Null;");
    }

    /// <summary>The PowerShell that deletes the guard's rule group AND the carve-out group (spec #373: disarm is
    /// session teardown — the carve allows are session-scoped, they go with the guard they existed for) — exposed for
    /// tests, silent-continue: absent rules are the expected case (crash drain). ONE invocation, both groups.</summary>
    internal static string RemoveScript() =>
        "$ErrorActionPreference='Stop';try{Get-NetFirewallRule -DisplayGroup '" + RuleGroup +
        "' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;" +
        "Get-NetFirewallRule -DisplayGroup '" + CarveRuleGroup +
        "' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;exit 0}catch{Write-Output $_;exit 1}";

    /// <summary>The WFP rule name for one carve-out destination (exposed for tests): <c>idnet-carve-{address}</c>
    /// with colons → dashes — a v6 address's colons never reach the name (the address itself rides -RemoteAddress
    /// untouched); the mapping is unambiguous because an address never contains a dash.</summary>
    internal static string CarveRuleName(IPAddress ip) => "idnet-carve-" + ip.ToString().Replace(':', '-');

    /// <summary>The PowerShell that converges ONE carve-out allow (spec #373): delete the named rule first (a re-apply
    /// or a crashed run's leftover converges — silent-continue, an absent rule is the expected case), then add it to
    /// the carve group. The add is NOT quiet: a failure fails the script (exit 1) so <see cref="AddCarveAllow"/>
    /// throws and the router retries on its next change (exposed for tests).</summary>
    internal static string CarveAllowScript(IPAddress ip)
    {
        var name = CarveRuleName(ip);
        var address = PsQuote(ip.ToString());
        return "$ErrorActionPreference='Stop';try{" +
            $"Get-NetFirewallRule -Name '{name}' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;" +
            $"New-NetFirewallRule -DisplayGroup '{CarveRuleGroup}' -Name '{name}' -DisplayName '{CarveRuleGroup}: {ip}' -Direction Outbound -Action Allow -RemoteAddress '{address}' -Profile Any | Out-Null;" +
            "exit 0}catch{Write-Output $_;exit 1}";
    }

    /// <summary>The PowerShell that deletes ONE carve-out rule by name (exposed for tests) — silent-continue: an
    /// absent rule is the expected case (double-remove, crash drain); nothing else in the store is touched.</summary>
    internal static string CarveRemoveScript(IPAddress ip) =>
        "$ErrorActionPreference='Stop';try{Get-NetFirewallRule -Name '" + CarveRuleName(ip) +
        "' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;exit 0}catch{Write-Output $_;exit 1}";

    /// <summary>The PowerShell that drains the WHOLE carve-out group (exposed for tests) — cleanup-routing's sweep;
    /// silent-continue, and it never touches <see cref="RuleGroup"/>: the guard itself stands per #319.</summary>
    internal static string CarveDrainScript() =>
        "$ErrorActionPreference='Stop';try{Get-NetFirewallRule -DisplayGroup '" + CarveRuleGroup +
        "' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;exit 0}catch{Write-Output $_;exit 1}";

    /// <summary>PowerShell single-quoted-string escaping (double the quote).</summary>
    internal static string PsQuote(string value) => value.Replace("'", "''");

    /// <summary>Ship a script as <c>-EncodedCommand</c> (base64 UTF-16LE) — no quoting surface between us and the shell.</summary>
    internal static string Encoded(string script) =>
        $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";

    /// <summary>Load + validate the snapshot; null when absent or corrupt (corrupt reported through <paramref name="corrupt"/>
    /// so the caller can distinguish "nothing to restore" from "unknown — keep blocking").</summary>
    internal static State? LoadState(string path, out bool corrupt)
    {
        corrupt = false;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            if (ParseFirewallPolicy("Firewall Policy " + state?.FirewallPolicy) is null)
            {
                corrupt = true; // a snapshot whose policy string cannot be re-applied verbatim is worthless (and dangerous)
                return null;
            }

            return state;
        }
        catch
        {
            corrupt = true;
            return null;
        }
    }

    internal static State? LoadState(string path) => LoadState(path, out _);

    /// <summary>Atomic persist (temp + overwrite-rename — a crash never leaves half a file), same as the DNS override.</summary>
    internal static void SaveState(string path, State state)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>Run one external-tool call — <see cref="WinDnsOverride"/>'s seam, shared: production starts the child
    /// process (elevated as far as this process is); tests inject <see cref="WinDnsOverride.ExecOverride"/>.</summary>
    internal static WinDnsOverride.ExecResult Exec(string fileName, string arguments) => WinDnsOverride.Exec(fileName, arguments);

    private static string Tail(string output)
    {
        var t = output.Trim();
        return t.Length > 200 ? t[^200..] : t;
    }
}
