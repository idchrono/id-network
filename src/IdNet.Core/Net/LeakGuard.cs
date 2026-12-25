using System.Net;
using System.Net.Sockets;
using IdNet.Core.Install;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>The Linux leak guard (plan leak-guard-desktop): a named filter chain <see cref="Chain"/> jumped to from
/// OUTPUT (and its v6 twin <see cref="ChainV6"/> in ip6tables) that drops the host's own internet egress unless it
/// matches the allow-list — the tunnel interface, loopback, the LANs, DHCP/broadcast/multicast, the "this device" app
/// groups (IDNETAPP marks their packets <see cref="Rt.AppLocalMark"/>, issue #418 — the exact-mark ACCEPT keeps them
/// out of the catch-all DROP), and everything idnet itself sends (its sockets carry <see cref="MeshNode.SocketMark"/>,
/// the same exemption <see cref="DnsRedirect"/> returns on, plus belt-and-braces per-address allows for the server and
/// pinned DoH providers so raw probes from the guarded process pass even unmarked). INPUT is never touched: the machine stays reachable FROM the LAN, and replies
/// to LAN hosts are LAN-destination egress. Unlike routing, the DROP survives the death of the tunnel — that IS the
/// point: it is installed while the connect desire stands, so a crashed session leaves the block in place, not a
/// physical default route.
/// <para/>The idiom is an atomic rotation (issue #246), NOT the flush-and-refill <see cref="DnsRedirect"/> uses: a
/// candidate chain (the rotation slot <see cref="ChainAlt"/> / <see cref="ChainV6Alt"/>, never published while it is
/// filled) receives the whole allow-list plus the catch-all DROP, only then is the OUTPUT jump re-pointed onto it
/// in place, and the retired chain is deleted best-effort — a mid-list failure leaves the previously working chain
/// and the jump EXACTLY as they were, so the block can never be downgraded to fail-open by a refresh. The first
/// install keeps the old shape (fill, then add the jump once). Teardown stays best-effort and never throws. The
/// command lists are pure and testable (no execution); <see cref="Install"/> and <see cref="Remove"/> run every
/// command through one process seam (internal, fake-able by tests), production only as root.
/// <para/>Spec #373: the guard chain jumps to the carve-out chain (<see cref="CarveChain"/> / <see cref="CarveChainV6"/>)
/// immediately before its catch-all DROP — the per-destination allows for "this device" carve-outs live THERE (the
/// router keeps them in sync with its applied direct set), never inside the guard chain: a refresh re-rotates the
/// static allow-list without ever touching the router's dynamic one.</summary>
public static class LeakGuard
{
    /// <summary>The v4 chain (filter/OUTPUT) — grep-friendly, sibling of IDNETDNS/IDNETAPP.</summary>
    public const string Chain = "IDNETGUARD";

    /// <summary>The v6 twin (ip6tables, filter/OUTPUT). One name keeps the leftovers-probe honest for both families.</summary>
    public const string ChainV6 = "IDNETGUARD6";

    /// <summary>The v4 rotation slot (#246): the never-published candidate the next refresh fills while the OUTPUT
    /// jump still lives on <see cref="Chain"/>, then the jump swaps over. Like its siblings it stays a leftover
    /// marker for <see cref="NetConfig.RoutingLeftoversPresent"/> (substring of <see cref="Chain"/>).</summary>
    public const string ChainAlt = "IDNETGUARD2";

    /// <summary>The v6 rotation slot (#246), twin of <see cref="ChainAlt"/> for ip6tables.</summary>
    public const string ChainV6Alt = "IDNETGUARD62";

    /// <summary>The v4 carve-out chain (#373): the per-destination guard allows <c>LocalExitRouter</c> keeps for
    /// every DIRECT carve-out — the guard chain jumps to it immediately before its catch-all DROP, so a carved
    /// destination passes while everything else still drops. Its CONTENTS belong to the router: a guard refresh
    /// never flushes them (the rotation only best-effort <c>-N</c>s the chain), and the whole surface drains with
    /// the session — teardown and <c>cleanup-routing</c> — never with the guard's #319 lifecycle.</summary>
    public const string CarveChain = "IDNETCARVE";

    /// <summary>The v6 twin (ip6tables) of <see cref="CarveChain"/> — the same router-kept per-destination allows.</summary>
    public const string CarveChainV6 = "IDNETCARVE6";

    /// <summary>The BOUNDED xtables lock wait of the availability fallback (#245): a bare <c>-w</c> waits forever for
    /// the lock, so a stuck holder (firewalld, an iptables-restore loop) used to hang Connect indefinitely. 5 s is the
    /// spec's floor (5–10): a healthy concurrent holder releases long before, a stuck one must not park the caller.</summary>
    internal const int LockWaitSeconds = 5;

    /// <summary>The availability probes (exposed for tests; no execution): a bare rule dump first, then the same with
    /// the bounded <c>-w</c> lock wait — never the bare <c>-w</c> (#245).</summary>
    internal static IReadOnlyList<string> AvailabilityProbes() =>
    [
        "-S OUTPUT",
        $"-w {LockWaitSeconds} -S OUTPUT",
    ];

    /// <summary>Shared bounded runner for every iptables/ip6tables spawn (#245). 10 s comfortably covers the worst
    /// probe (the fallback's own <c>-w</c> caps its lock wait) and the millisecond-scale rule commands.</summary>
    private static readonly ProcessRunner Runner = new();

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Install (or re-converge) the guard from <paramref name="policy"/>. Throws with the failing command's
    /// stderr when the v4 half fails; the v6 half is skipped (never fatal) when ip6tables is absent — the host simply
    /// has no v6 stack to guard. When the v6 half fails AFTER the v4 half was published, a
    /// <see cref="PartialGuardInstallException"/> reports the partial install (#449): the IPv4 block stands, the IPv6
    /// half is missing — the caller keeps the arm and the session's Connected edge retries the rest. A refresh is an
    /// atomic rotation (#246): until the jump moves, the OLD chain keeps standing, so a failed refresh can never leave
    /// OUTPUT without a complete DROP chain.</summary>
    public static void Install(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("the Linux leak guard needs Linux (iptables) — run it on a Linux host");
        }

        Install(policy, RunProcess);
    }

    /// <summary>The seam form of <see cref="Install(GuardPolicy)"/>: every command goes through <paramref name="exec"/>,
    /// so the rotation's ordering and a failure injected at the Nth command are provable off-host, root-free (house
    /// style, cf. PfAnchor.Apply). The platform gate stays on the public door; the OS is the production concern, the
    /// ordering is the tested contract.</summary>
    internal static void Install(GuardPolicy policy, Func<string, string, ExecOutcome> exec)
    {
        var available = false;
        string? lastProbeFailure = null;
        foreach (var probe in AvailabilityProbes())
        {
            (var probeExit, lastProbeFailure) = RunProbe(exec, "iptables", probe);
            if (probeExit == 0)
            {
                available = true;
                break;
            }
        }

        if (!available)
        {
            throw new Exception(AvailabilityUnavailableMessage(lastProbeFailure));
        }

        RotateInstall(exec, "iptables", Chain, ChainAlt, CarveChain, InstallCommands(policy), InstallCommands(policy, ChainAlt));

        if (policy.IncludeIpv6 && HasIp6Tables(exec))
        {
            try
            {
                RotateInstall(exec, "ip6tables", ChainV6, ChainV6Alt, CarveChainV6, InstallCommandsV6(policy), InstallCommandsV6(policy, ChainV6Alt));
            }
            catch (Exception ex)
            {
                // #449: the v4 half is already published — the jump moved (or the first install's jump was added) — so
                // this is a PARTIAL install, not the plain "nothing stands" failure: the caller keeps the arm, reports
                // the error to the doctor, and the session's Connected edge retries the v6 half with the live tunnel.
                throw new PartialGuardInstallException($"the IPv4 guard stands; the IPv6 half failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>Best-effort removal — explicit Disconnect and the crash drain (<c>cleanup-routing</c>). Never throws;
    /// absent chains (never installed, already removed, including the rotation slot #246) are the expected case.</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Remove(RunProcess);
    }

    /// <summary>The seam form of <see cref="Remove"/> (no platform gate — the fake-exec tests run anywhere).</summary>
    internal static void Remove(Func<string, string, ExecOutcome> exec)
    {
        foreach (var arguments in TeardownCommands())
        {
            Quiet(exec, "iptables", arguments);
        }

        foreach (var arguments in TeardownCommandsV6())
        {
            Quiet(exec, "ip6tables", arguments);
        }
    }

    /// <summary>True when the guard's jump is live in OUTPUT (the cheap installed-ness the lifecycle mirrors into the
    /// status; the doctor's parser refines this into a full verdict). A probe, never a mutation. The jump lives on
    /// either rotation name (#246) — both answer installed.</summary>
    public static bool IsInstalled() => OperatingSystem.IsLinux() && IsInstalled(RunProcess);

    /// <summary>Its seam form.</summary>
    internal static bool IsInstalled(Func<string, string, ExecOutcome> exec) =>
        Quiet(exec, "iptables", $"-C OUTPUT -j {Chain}") == 0 || Quiet(exec, "iptables", $"-C OUTPUT -j {ChainAlt}") == 0;

    /// <summary>The ordered iptables arguments that fill <see cref="Chain"/> (exposed for tests; no execution).
    /// Re-converging over a stale/crashed run starts with the candidate's own flush, so a rotation always lands on
    /// exactly these rules. Order is load-bearing: every allow first, the carve-out jump (#373) right before the
    /// catch-all DROP last — iptables evaluates top-down, the tunnel-interface ACCEPT is what keeps a working
    /// session working while the block stands, and the <see cref="CarveChain"/> jump is what keeps a carved
    /// destination working while everything else drops.</summary>
    internal static IReadOnlyList<string> InstallCommands(GuardPolicy policy) => InstallCommands(policy, Chain);

    /// <summary>The same allow-list aimed at <paramref name="chain"/> — the rotation slot (#246) included, so the
    /// candidate is filled with exactly the live chain's shape before the jump moves.</summary>
    internal static IReadOnlyList<string> InstallCommands(GuardPolicy policy, string chain)
    {
        var v4 = policy.LanCidrs.Where(IsV4).ToList();
        var servers = policy.ServerAddresses.Where(IsV4).ToList();
        var doh = (policy.DoHAddresses ?? []).Where(IsV4).ToList();
        var rules = new List<string>
        {
            $"-t filter -F {chain}",
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add($"-t filter -A {chain} -o {tun} -j ACCEPT"); // the session's own path — the tunnel passes while the guard stands
        }

        rules.Add($"-t filter -A {chain} -o lo -j ACCEPT");
        rules.Add($"-t filter -A {chain} -d 127.0.0.0/8 ! -o lo -j ACCEPT"); // dns-forwarding (plan #135): IDNETDNS's REDIRECT lands on 127.0.0.1:port while filter/OUTPUT still sees the physical NIC as oif, so `-o lo` above never matches the rewritten query — without this it hits the DROP (issue #147); `! -o lo` leaves the unchanged lo path (127.0.0.53 stubs) to the rule above
        foreach (var cidr in v4)
        {
            rules.Add($"-t filter -A {chain} -d {cidr} -j ACCEPT"); // LAN (directly-connected ∪ LocalSubnets)
        }

        rules.Add($"-t filter -A {chain} -d 255.255.255.255/32 -j ACCEPT");
        rules.Add($"-t filter -A {chain} -d 224.0.0.0/4 -j ACCEPT");
        rules.Add($"-t filter -A {chain} -p udp --sport 68 --dport 67 -j ACCEPT"); // the client's unicast DHCP renewal (RFC 2131 §4.4.5) to a server outside the LAN allow (relayed DHCP); the broadcast stages ride 255.255.255.255/32 (#450)
        rules.Add($"-t filter -A {chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT"); // idnet's own sockets (the DnsRedirect exemption)
        rules.Add($"-t filter -A {chain} -m mark --mark 0x{Rt.AppLocalMark:x}/0xffffffff -j ACCEPT"); // the "this device" app groups (issue #418): IDNETAPP marks their packets 0x4946 and the rule at 98 routes them out of the physical interface — without this ACCEPT they reach the catch-all DROP while the guard stands
        foreach (var ip in servers)
        {
            rules.Add($"-t filter -A {chain} -d {ip} -p tcp --dport {policy.ControlTcpPort} -j ACCEPT");
            rules.Add($"-t filter -A {chain} -d {ip} -p udp --dport {policy.ControlUdpPort} -j ACCEPT");
        }

        foreach (var ip in doh)
        {
            rules.Add($"-t filter -A {chain} -d {ip} -p tcp --dport 443 -j ACCEPT"); // pinned DoH egress stays reachable
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV4(x.Address)).Distinct())
        {
            rules.Add($"-t filter -A {chain} -d {addr} -p udp --dport {port} -j ACCEPT"); // plain DNS forwarder (plan dns-forwarding #135): the query rides UDP…
            rules.Add($"-t filter -A {chain} -d {addr} -p tcp --dport {port} -j ACCEPT"); // …and TCP answers the truncated ones
        }

        rules.Add($"-t filter -A {chain} -j {CarveChain}"); // #373: the router's per-destination DIRECT allows ride the carve-out chain — jumped just before the catch-all so a carved destination is never DROPped
        rules.Add($"-t filter -A {chain} -j DROP"); // everything else: the internet is NOT reachable while the guard stands
        return rules;
    }

    /// <summary>The v6 twin of <see cref="InstallCommands(GuardPolicy, string)"/> for ip6tables (exposed for tests; no
    /// execution). LAN link-local + configured v6 prefixes + multicast stay; everything else drops.</summary>
    internal static IReadOnlyList<string> InstallCommandsV6(GuardPolicy policy) => InstallCommandsV6(policy, ChainV6);

    /// <summary>The same v6 allow-list aimed at <paramref name="chain"/> (rotation slot included, #246).</summary>
    internal static IReadOnlyList<string> InstallCommandsV6(GuardPolicy policy, string chain)
    {
        var v6 = policy.LanCidrs.Where(IsV6).ToList();
        var servers = policy.ServerAddresses.Where(IsV6).ToList();
        var doh = (policy.DoHAddresses ?? []).Where(IsV6).ToList();
        var rules = new List<string>
        {
            $"-t filter -F {chain}",
        };
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            rules.Add($"-t filter -A {chain} -o {tun} -j ACCEPT");
        }

        rules.Add($"-t filter -A {chain} -o lo -j ACCEPT");
        rules.Add($"-t filter -A {chain} -d fe80::/10 -j ACCEPT"); // link-local: ND, RA, mDNS/DNS-SD backbones
        foreach (var cidr in v6)
        {
            rules.Add($"-t filter -A {chain} -d {cidr} -j ACCEPT");
        }

        rules.Add($"-t filter -A {chain} -d ff00::/8 -j ACCEPT");
        rules.Add($"-t filter -A {chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j ACCEPT");
        rules.Add($"-t filter -A {chain} -m mark --mark 0x{Rt.AppLocalMark:x}/0xffffffff -j ACCEPT"); // the "this device" app groups' IPv6 (issue #418): IDNETAPP6 marks their packets 0x4946 — the exact-mark twin of the v4 exemption
        foreach (var ip in servers)
        {
            rules.Add($"-t filter -A {chain} -d {ip} -p tcp --dport {policy.ControlTcpPort} -j ACCEPT");
            rules.Add($"-t filter -A {chain} -d {ip} -p udp --dport {policy.ControlUdpPort} -j ACCEPT");
        }

        foreach (var ip in doh)
        {
            rules.Add($"-t filter -A {chain} -d {ip} -p tcp --dport 443 -j ACCEPT");
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV6(x.Address)).Distinct())
        {
            rules.Add($"-t filter -A {chain} -d {addr} -p udp --dport {port} -j ACCEPT"); // plain forwarder, both transports (plan dns-forwarding #135)
            rules.Add($"-t filter -A {chain} -d {addr} -p tcp --dport {port} -j ACCEPT");
        }

        rules.Add($"-t filter -A {chain} -j {CarveChainV6}"); // #373: the v6 twin of the carve-out jump
        rules.Add($"-t filter -A {chain} -j DROP");
        return rules;
    }

    /// <summary>The ordered teardown for <see cref="Remove"/> (exposed for tests; no execution): jump out of both
    /// rotation names first, then flush + delete both chains (#246), then the carve-out chains (#373) — the order
    /// that never strands a jump into a removed chain, and the drain that also clears a chain the rotation left
    /// behind. The carve chains go LAST on purpose: the guard chains' jumps keep them undeletable until the guard
    /// chains themselves are gone (an <c>-X</c> on a jumped-to chain fails busy).</summary>
    internal static IReadOnlyList<string> TeardownCommands() =>
    [
        $"-t filter -D OUTPUT -j {Chain}",
        $"-t filter -D OUTPUT -j {ChainAlt}",
        $"-t filter -F {Chain}",
        $"-t filter -X {Chain}",
        $"-t filter -F {ChainAlt}",
        $"-t filter -X {ChainAlt}",
        $"-t filter -F {CarveChain}",
        $"-t filter -X {CarveChain}",
    ];

    /// <summary>Its v6 twin (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> TeardownCommandsV6() =>
    [
        $"-t filter -D OUTPUT -j {ChainV6}",
        $"-t filter -D OUTPUT -j {ChainV6Alt}",
        $"-t filter -F {ChainV6}",
        $"-t filter -X {ChainV6}",
        $"-t filter -F {ChainV6Alt}",
        $"-t filter -X {ChainV6Alt}",
        $"-t filter -F {CarveChainV6}",
        $"-t filter -X {CarveChainV6}",
    ];

    private static bool IsV4(string cidr) => IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetwork);

    private static bool IsV6(string cidr) => (IPAddress.TryParse(cidr, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        || (cidr.IndexOf('/') > 0 && IPAddress.TryParse(cidr[..cidr.IndexOf('/')], out var net) && net.AddressFamily == AddressFamily.InterNetworkV6);

    /// <summary>The outcome of one command through the exec seam: exit code (negative = the process never started
    /// or hit the #245 bound, reason on <paramref name="StandardError"/>) plus captured streams.</summary>
    internal readonly record struct ExecOutcome(int ExitCode, string StandardOutput, string StandardError);

    /// <summary>The production exec seam: run <c>program</c> with <paramref name="arguments"/> (no shell) through the
    /// shared bounded <see cref="ProcessRunner"/> (#245 — on expiry the process tree is killed), never throwing: a
    /// command that cannot start or times out becomes a negative exit with the reason on stderr — the timeout
    /// message names the hung command, its arguments and the bound — exactly what the quiet probes read as failure
    /// and <see cref="OrThrow"/> phrases like a failing command's stderr.</summary>
    private static ExecOutcome RunProcess(string program, string arguments)
    {
        try
        {
            var result = Runner.Run(program, ProcessRunner.SplitArguments(arguments), CommandTimeout);
            return new ExecOutcome(result.ExitCode, result.StandardOutput, result.StandardError);
        }
        catch (Exception ex) { return new ExecOutcome(-1, "", ex.Message); } // e.g. iptables not installed, or a #245 timeout
    }

    /// <summary>The atomic rotation install of one family (#246) — the invariant is that the OUTPUT jump NEVER points
    /// at a half-populated chain: the candidate (the rotation name the jump does not live on) is created and filled
    /// COMPLETE (flush, allow-list, carve-out jump, catch-all DROP last) while it publishes nothing; only then is the
    /// jump re-pointed in place with <c>-R OUTPUT &lt;rulenum&gt;</c>, and the retired chain is flushed + deleted
    /// best-effort — the next refresh swaps back. A failure before the re-point leaves the old chain AND the jump
    /// exactly as they were (the block keeps standing); the half-filled candidate is inert — the next rotation
    /// flushes it, <c>cleanup-routing</c> drains it. With no live jump this is the first install and keeps the
    /// pre-#246 shape: fill, then add the jump last. A jump the rule dump cannot locate fails loudly instead of
    /// falling back to -D/-A, which would re-open the fail-open window this rotation removes. The rule dump falls
    /// back to the bounded <c>-w</c> probe (#245) — never the bare <c>-w</c> that waits forever for the xtables
    /// lock. <paramref name="carveChain"/> (#373) is best-effort <c>-N</c>'d before the fill: the fill's carve jump
    /// needs its target, and an EXISTING carve chain is the router's — its contents are never touched by a refresh.
    /// </summary>
    private static void RotateInstall(Func<string, string, ExecOutcome> exec, string program, string primary, string alt,
        string carveChain, IReadOnlyList<string> fillPrimary, IReadOnlyList<string> fillAlt)
    {
        var output = CaptureQuiet(exec, program, "-S OUTPUT") ?? CaptureQuiet(exec, program, $"-w {LockWaitSeconds} -S OUTPUT");
        var (live, jumpRule) = LiveJump(output, primary, alt);
        var candidate = live == primary ? alt : primary;
        var fill = live == primary ? fillAlt : fillPrimary;

        Quiet(exec, program, $"-N {carveChain}"); // absent → create; exists → the router's carve-out chain, contents NEVER flushed by a refresh (#373)
        Quiet(exec, program, $"-N {candidate}"); // absent → create; exists = last cycle's retired (or a crashed run's half-filled, inert) slot
        foreach (var arguments in fill)
        {
            OrThrow(exec, program, arguments); // flush the candidate, then the whole allow-list — catch-all DROP last
        }

        if (live is null)
        {
            if (Quiet(exec, program, $"-C OUTPUT -j {candidate}") != 0)
            {
                OrThrow(exec, program, $"-A OUTPUT -j {candidate}"); // first install: the jump arrives only once the chain is complete
            }

            return;
        }

        if (jumpRule is not { } rule)
        {
            throw new Exception($"`{program} -S OUTPUT`: the jump to {live} is there but its rule position is unreadable — cannot re-point it atomically, the working chain stands untouched");
        }

        OrThrow(exec, program, $"-R OUTPUT {rule} -j {candidate}"); // the atomic swap: the candidate is complete before this line and the old chain stands after it
        Quiet(exec, program, $"-t filter -F {live}"); // retire the old chain — best effort: nothing jumps to it anymore
        Quiet(exec, program, $"-t filter -X {live}");
    }

    /// <summary>The guard chain (primary or rotation slot #246) the OUTPUT dump actually jumps to — the name the
    /// doctor must read for the live guard (public: the platform probe layers cross this assembly's boundary; the
    /// rotation itself consumes the rule-positioned <c>LiveJump</c> internally). Null when no guard jump is present.</summary>
    public static string? LiveChain(string? outputSaveDump) => LiveJump(outputSaveDump, Chain, ChainAlt).Name;

    /// <summary>Pure: the guard jump's chain name and 1-based rule number (its position among the <c>-A</c> rule
    /// lines — how <c>-R OUTPUT &lt;rulenum&gt;</c> counts) in an <c>-S OUTPUT</c> saved dump; (null, null) when the
    /// dump is unreadable or holds no guard jump. Suffix-exact matching: <c>-j IDNETGUARD2</c> never reads as a jump
    /// to the primary (and a v4 jump never reads as a v6 one).</summary>
    internal static (string? Name, int? Rule) LiveJump(string? outputSaveDump, string primary, string alt)
    {
        if (outputSaveDump is null)
        {
            return (null, null);
        }

        var rule = 0;
        foreach (var line in outputSaveDump.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("-A ", StringComparison.Ordinal))
            {
                continue;
            }

            rule++;
            if (trimmed.EndsWith($"-j {primary}", StringComparison.Ordinal))
            {
                return (primary, rule);
            }

            if (trimmed.EndsWith($"-j {alt}", StringComparison.Ordinal))
            {
                return (alt, rule);
            }
        }

        return (null, null);
    }

    private static int Quiet(Func<string, string, ExecOutcome> exec, string program, string arguments) => exec(program, arguments).ExitCode;

    private static string? CaptureQuiet(Func<string, string, ExecOutcome> exec, string program, string arguments)
    {
        var result = exec(program, arguments);
        return result.ExitCode == 0 ? result.StandardOutput : null; // a failing read arrives as null — probes read it as absent
    }

    private static void OrThrow(Func<string, string, ExecOutcome> exec, string program, string arguments)
    {
        var result = exec(program, arguments);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{program} {arguments}` failed: {result.StandardError.Trim()}");
        }
    }

    /// <summary>Is ip6tables usable on this host? The public face of <see cref="HasIp6Tables"/> — the same #245-bounded
    /// probe pair, for the once-per-session decision app mode takes (#451): false when the tool is missing or fails
    /// against the kernel (e.g. the legacy backend on a kernel booted with <c>ipv6.disable=1</c>) — the posture the
    /// guard's own IPv6 half already takes on such a host.</summary>
    public static bool Ip6TablesAvailable() => OperatingSystem.IsLinux() && HasIp6Tables(RunProcess);

    /// <summary>ip6tables present? A probe of each family's availability pair (#245-bounded, never bare <c>-w</c>).</summary>
    private static bool HasIp6Tables(Func<string, string, ExecOutcome> exec) =>
        AvailabilityProbes().Any(probe => Quiet(exec, "ip6tables", probe) == 0);

    /// <summary>One availability probe through the exec seam with the failure kept (#245 review): the exit code plus
    /// why it failed — the probe's stderr, an exit note when it printed nothing, or the seam's negative-exit reason
    /// when the run itself failed (a missing tool, a #245 timeout naming the command and its bound). That detail is
    /// what turns the generic "is iptables installed and are we root?" into the xtables-lock scenario's real reason.</summary>
    private static (int ExitCode, string? Failure) RunProbe(Func<string, string, ExecOutcome> exec, string program, string arguments)
    {
        var result = exec(program, arguments);
        if (result.ExitCode == 0)
        {
            return (0, null);
        }

        var detail = result.StandardError.Trim();
        return (result.ExitCode, detail.Length > 0 ? detail : $"exit {result.ExitCode}");
    }

    /// <summary>The thrown message when every availability probe failed (#245 review): the generic hint plus the LAST
    /// probe's failure detail, so the bounded <c>-w</c> lock-wait expiry reads as itself, not as a missing tool.
    /// Internal and pure — pinned by <c>LeakGuardLinuxTests</c> without root.</summary>
    internal static string AvailabilityUnavailableMessage(string? lastProbeFailure)
        => "`iptables` is unavailable — cannot install the leak guard (is iptables installed and are we root?)"
           + (string.IsNullOrWhiteSpace(lastProbeFailure) ? "" : $" — last probe: {lastProbeFailure}");
}

/// <summary>The shape of one guard installation (plan leak-guard-desktop) — immutable data the platform builders turn
/// into command lines / config blocks, so tests pin the exact allow-list off-host. Lives beside its Linux builder
/// because the OS layers below <c>IdNet.Client.Core</c> consume it too (the dependency runs the other way); the seam
/// <see cref="Client.Platform.ILeakGuard"/> speaks this type. <paramref name="LanCidrs"/> arrives as the union of the
/// directly-connected subnets (computed by the caller from the host's interfaces at install time) and the configured
/// <c>LocalSubnets</c> — the same LAN truth the tunnel's LAN-bypass routing uses, which is exactly what the guard must
/// keep working while everything else is blocked.</summary>
/// <param name="TunnelInterface">The live session's TUN interface name, or null before any session exists — during the
/// dial itself idnet's own traffic rides the exempt path (mark / program / server table), not the interface one.</param>
/// <param name="ServerAddresses">The profile's server control addresses, NUMERIC (resolution is the caller's job — no
/// hostname ever reaches a firewall rule). The Darwin exemption (a pf table) needs them; Linux/Windows accept these
/// too as belt-and-braces alongside their own-socket exemption.</param>
/// <param name="ControlTcpPort">The profile's control TCP port (the server address + this port stays reachable).</param>
/// <param name="ControlUdpPort">The profile's data-plane UDP port.</param>
/// <param name="DoHAddresses">Pinned DoH provider addresses (numeric) when the session runs dns-forwarding DNS — they must
/// stay reachable for DNS resolution, or the guard silently degrades DNS. Null/empty = nothing to exempt.</param>
/// <param name="LanCidrs">LAN prefixes (v4 and/or v6 strings) that must keep passing: directly-connected subnets ∪
/// routing.json <c>LocalSubnets</c>.</param>
/// <param name="IncludeIpv6">Guard the v6 egress too (the platform skips the v6 half only where the stack has no v6).</param>
public sealed record GuardPolicy(
    string? TunnelInterface,
    IReadOnlyList<string> ServerAddresses,
    int ControlTcpPort,
    int ControlUdpPort,
    IReadOnlyList<string>? DoHAddresses,
    IReadOnlyList<string> LanCidrs,
    bool IncludeIpv6 = true,
    // The plain DNS forwarders of a mixed list (plan dns-forwarding #135): numeric entry + its port, each needing BOTH
    // the udp (the query) and the tcp (the truncated reply) allow beside the DoH tcp/443 exemptions.
    IReadOnlyList<(string Address, int Port)>? PlainDnsAddresses = null);

/// <summary>The partial-install failure of <see cref="LeakGuard.Install"/> (#449): the IPv4 half was published — the
/// OUTPUT jump stands over a complete v4 chain — and the IPv6 half then failed (an ip6tables command error, or a #245
/// lock timeout after the availability probe passed). Part of the block therefore STANDS: this is neither the plain
/// "nothing was installed" failure (the caller drops the arm) nor a full install — the caller keeps the arm so the
/// session's Connected-edge refresh re-installs with the live tunnel interface (retrying the v6 half), and reports the
/// error to the doctor. The inner exception carries the failing ip6tables command.</summary>
public sealed class PartialGuardInstallException(string message, Exception inner) : Exception(message, inner);
