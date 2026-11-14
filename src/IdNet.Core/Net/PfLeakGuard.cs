using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The macOS form of the leak guard (the pf twin of Linux' <see cref="LeakGuard"/> chain, plan leak-guard-desktop):
/// a marker-delimited block in <c>/etc/pf.conf</c> that blocks the host's own outbound traffic while passing the allow-list
/// — loopback, the tunnel interface, the LANs, mDNS/SSDP/multicast/DHCP-shaped traffic, and idnet's own reach-the-server
/// flows (Darwin has neither SO_MARK nor a firewall program-match, so the server/DoH addresses ride a <c>const</c> pf
/// table — the table IS the exemption). INPUT stays open: a machine under the guard is still reachable FROM the LAN, and
/// replies to LAN hosts ride the states the inbound pass creates. The guard lives in the config file, so it survives the
/// death of the tunnel — a crashed session leaves the block, not a physical route.
/// <para/>The block COEXISTS with <see cref="PfDnsRedirect"/>'s and <see cref="PfNat"/>'s marker pairs — each manages only
/// its own pair; pf evaluates first-match, so the block is inserted ahead of the filter anchors (the same placement
/// helper — our passes and block must be evaluated before any pass rule further down the file). Unlike those two, the
/// guard validates with <c>pfctl -n -f</c> BEFORE loading and restores the previous file byte-for-byte when validation fails
/// — a pf.conf that does not parse would brick the network on the NEXT boot's load, and that is exactly the failure mode
/// issue #46 burned this repo once. The block builders are pure data (testable off-macOS); execution needs root.</summary>
public static class PfLeakGuard
{
    internal const string MarkerBegin = "# idnet leak guard begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet leak guard end";

    /// <summary>The server-address exemption table (pf names allow underscores; <c>const</c> — the ruleset rewrites it wholesale).</summary>
    internal const string ServerTable = "idnetguard";

    /// <summary>The pinned DoH-provider exemption table.</summary>
    internal const string DohTable = "idnetguard_doh";

    /// <summary>Install the guard (macOS, needs root): enable pf, write the block (strip-first — converges over a
    /// crashed run), validate the whole file, load it. On ANY failure after the write the previous file is restored
    /// byte-for-byte before the throw — never leave a pf.conf that could brick a later boot's load.</summary>
    public static void Install(GuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("the macOS leak guard needs pf — run it on a Mac");
        }

        PfDnsRedirect.EnsurePfEnabled(); // pf OFF must not let an installed guard read as enforced (shared with PfNat/PfDnsRedirect)
        ApplyTo(PfDnsRedirect.PfConfPath, policy, (command, arguments) => MacNetConfig.RunIpc(command, arguments));
    }

    /// <summary>Best-effort removal — explicit Disconnect and the crash drain (<c>cleanup-routing</c>). Never throws;
    /// strips only this client's guard block and leaves every other rule byte-for-byte.</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var path = PfDnsRedirect.PfConfPath;
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var stripped = StripBlock(existing);
            if (stripped != existing)
            {
                File.WriteAllText(path, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
                MacNetConfig.RunIpcQuiet("pfctl", $"-f {path}"); // the RUNNING ruleset keeps blocking until reloaded — without this the guard would outlive the Disconnect
            }
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>True when the guard block stands in the pf config (the cheap installed-ness the lifecycle mirrors into
    /// the status; the doctor refines it into a verdict). A read, never a mutation.</summary>
    /// <summary>The raw <c>/etc/pf.conf</c> text for the read-only diagnostics probe (null when unreadable) — the probe
    /// judges the marker block itself via <c>MacProbe.ParseGuard</c>; reading never mutates (plan leak-guard-desktop).</summary>
    public static string? ReadConf()
    {
        try
        {
            return File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";
        }
        catch
        {
            return null;
        }
    }

    public static bool IsInstalled()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            return File.Exists(PfDnsRedirect.PfConfPath) && File.ReadAllText(PfDnsRedirect.PfConfPath).Contains(MarkerBegin, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>Write the block into <paramref name="path"/>, then run <paramref name="run"/> to validate (<c>-n -f</c>) and
    /// load (<c>-f</c>) — the seam-dispatched core of <see cref="Install"/> so tests drive the validate-fails-restore
    /// path against a temp file with a scripted runner (exposed for tests).</summary>
    internal static void ApplyTo(string path, GuardPolicy policy, Action<string, string> run)
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : "";
        File.WriteAllText(path, BuildFileContent(existing, policy));
        try
        {
            run("pfctl", $"-n -f {path}"); // issue #46 rule: validate the WHOLE file before loading — after a write of ours. macOS pfctl parses ONLY with the file after -f (`-n` alone rejects a bare path)
            run("pfctl", $"-f {path}");
        }
        catch
        {
            try { File.WriteAllText(path, existing); } catch { /* the disk is telling us worse things */ }
            throw;
        }
    }

    /// <summary>The marker-delimited guard block as written into the pf config (exposed for tests). Order is load-bearing:
    /// pf is first-match, so every pass stands before the catch-all block, and <c>quick</c> on each rule stops the
    /// evaluation from diving into foreign anchors that could pass the dropped traffic.</summary>
    internal static string Block(GuardPolicy policy)
    {
        var v4 = policy.LanCidrs.Where(IsV4).Distinct().ToList();
        var v6 = policy.IncludeIpv6 ? policy.LanCidrs.Where(IsV6).Distinct().ToList() : [];
        var servers = policy.ServerAddresses.Where(a => IsV4(a) || (policy.IncludeIpv6 && IsV6(a))).Distinct().ToList();
        var doh = (policy.DoHAddresses ?? []).Where(a => IsV4(a) || (policy.IncludeIpv6 && IsV6(a))).Distinct().ToList();
        var lines = new List<string> { MarkerBegin };
        if (servers.Count > 0)
        {
            lines.Add($"table <{ServerTable}> const {{ {string.Join(", ", servers)} }}");
        }

        if (doh.Count > 0)
        {
            lines.Add($"table <{DohTable}> const {{ {string.Join(", ", doh)} }}");
        }

        lines.Add("pass in quick all keep state"); // INPUT untouched — and the states reply traffic rides
        lines.Add("pass out quick on lo0 keep state");
        if (policy.TunnelInterface is { Length: > 0 } tun)
        {
            lines.Add($"pass out quick on {tun} keep state"); // the session's own path keeps working under the block
        }

        foreach (var cidr in v4)
        {
            lines.Add($"pass out quick inet from any to {cidr} keep state");
        }

        foreach (var cidr in v6)
        {
            lines.Add($"pass out quick inet6 from any to {cidr} keep state");
        }

        lines.Add("pass out quick inet from any to 255.255.255.255/32 keep state");
        lines.Add("pass out quick inet from any to 224.0.0.0/4 keep state");
        if (policy.IncludeIpv6)
        {
            lines.Add("pass out quick inet6 from any to fe80::/10 keep state"); // ND/RA/mDNS/DNS-SD backbones
            lines.Add("pass out quick inet6 from any to ff00::/8 keep state");
        }

        if (servers.Count > 0)
        {
            lines.Add($"pass out quick proto tcp from any to <{ServerTable}> port {policy.ControlTcpPort} keep state");
            lines.Add($"pass out quick proto udp from any to <{ServerTable}> port {policy.ControlUdpPort} keep state");
        }

        if (doh.Count > 0)
        {
            lines.Add($"pass out quick proto tcp from any to <{DohTable}> port 443 keep state");
        }

        foreach (var (addr, port) in (policy.PlainDnsAddresses ?? []).Where(x => IsV4(x.Address) || (policy.IncludeIpv6 && IsV6(x.Address))).Distinct())
        {
            lines.Add($"pass out quick proto {{ udp, tcp }} from any to {addr} port {port} keep state"); // plain DNS forwarder (plan dns-forwarding #135): udp carries the query, tcp the truncated reply
        }

        lines.Add("block drop out quick all"); // the implicit deny is the real enforcement; this line makes it explicit and grep-able
        lines.Add(MarkerEnd);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Removes only THIS client's leak-guard block from a pf-config body, leaving everything else — every foreign
    /// rule and the other two idnet marker pairs — byte-for-byte (pure; testable). A missing or partial block is the
    /// expected case and yields the input unchanged.</summary>
    internal static string StripBlock(string content)
    {
        var lines = content.Split('\n');
        var kept = new List<string>(lines.Length);
        var inBlock = false;
        foreach (var line in lines)
        {
            if (!inBlock && line.TrimStart().StartsWith(MarkerBegin, StringComparison.Ordinal)) { inBlock = true; continue; }
            if (inBlock)
            {
                if (line.TrimStart().StartsWith(MarkerEnd, StringComparison.Ordinal))
                {
                    inBlock = false;
                }

                continue; // drop the whole block incl. markers — re-install converges on one fresh copy
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    /// <summary>The full pf-config body after install: the user's rules (any stale guard block stripped first) plus our
    /// block ahead of the filter section — so re-installing over a crashed run converges, and removal restores exactly
    /// what was there before us (exposed for tests).</summary>
    internal static string BuildFileContent(string existing, GuardPolicy policy)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        return PfDnsRedirect.InsertInTranslationSection(pristine, Block(policy));
    }

    private static bool IsV4(string cidr) => Family(cidr) == AddressFamily.InterNetwork;

    private static bool IsV6(string cidr) => Family(cidr) == AddressFamily.InterNetworkV6;

    private static AddressFamily? Family(string cidr)
    {
        var host = cidr.IndexOf('/') > 0 ? cidr[..cidr.IndexOf('/')] : cidr;
        return IPAddress.TryParse(host, out var ip) ? ip.AddressFamily : null;
    }
}
