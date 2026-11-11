using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>The macOS form of system-DNS redirection (the pf twin of the Linux <see cref="DnsRedirect"/> IDNETDNS chain):
/// a marker-delimited block in <c>/etc/pf.conf</c> with ONE rdr rule that sends every loopback-bound DNS query — apps
/// asking the OS stub resolver (<c>127.0.0.53</c>, what macOS always fronts) — to the local resolver instead, without any
/// resolv.conf surgery (mDNSResponder regenerates that file on network churn; a pf rule survives it).
/// <para/>
/// Installed while dns-forwarding is active; removed on disconnect and by crash recovery (<c>cleanup-routing</c>).
/// The rule/block builders are pure data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers.</summary>
public static class PfDnsRedirect
{
    /// <summary>The pf configuration file the block is managed in (a literal Darwin path, not <c>Path.Combine</c> — tests read it on other hosts).</summary>
    public const string PfConfPath = "/etc/pf.conf";

    /// <summary>Bottom of the fixed 16-port source range (<see cref="Dns.PlainDnsClient.SourceRangeWidth"/>) plain DNS
    /// forwarder (plan dns-forwarding #135) sockets bind to on macOS. The rdr rule excludes it (<see cref="RuleLine"/>) so a
    /// plain forwarder query aimed at a loopback :53 (a resolver on this very machine) leaves the box instead of re-entering
    /// the redirection — the only thing that may ever originate :53 traffic from inside the tunnel under dns-forwarding.</summary>
    public const int PlainDnsSourcePortBase = 53500;

    internal const string MarkerBegin = "# idnet dns redirect begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet dns redirect end";

    /// <summary>The single rdr line for a local resolver on <paramref name="localPort"/> (exposed for tests). Captures exactly:
    /// udp/tcp 53, destination in the loopback space (apps → stub). The local resolver answers from its own (high, redirected-rule-own)
    /// port. DoH egress never touches :53; a MIXED list's plain forwarders (plan dns-forwarding #135) may target a loopback :53
    /// themselves, so with <paramref name="excludePlainSourcePorts"/> the rule additionally lets every packet LEAVING our fixed
    /// 16-port source range (<see cref="PlainDnsSourcePortBase"/>…+width−1, bound by <see cref="Dns.PlainDnsClient"/>) pass
    /// untranslated — those queries escape to the real forwarder instead of looping back into the redirection.
    /// Darwin's pf parser demands an explicit interface and family on standalone rdr rules (<c>on lo0 inet</c>) — a bare
    /// "rdr pass out proto …" is a syntax error there.</summary>
    internal static string RuleLine(int localPort, bool excludePlainSourcePorts = false) =>
        excludePlainSourcePorts
            ? $"rdr pass on lo0 inet proto {{ udp, tcp }} from any port ! {PlainDnsSourcePortBase}:{PlainDnsSourcePortBase + Dns.PlainDnsClient.SourceRangeWidth - 1} to 127.0.0.0/8 port 53 -> 127.0.0.1 port {localPort}"
            : $"rdr pass on lo0 inet proto {{ udp, tcp }} to 127.0.0.0/8 port 53 -> 127.0.0.1 port {localPort}";

    /// <summary>The marker-delimited block as written into the pf config (exposed for tests).</summary>
    internal static string Block(int localPort, bool excludePlainSourcePorts = false) =>
        $"{MarkerBegin}\n{RuleLine(localPort, excludePlainSourcePorts)}\n{MarkerEnd}\n";

    /// <summary>Removes any existing idnet block from a pf-config body, leaving everything else byte-for-byte (pure; testable).
    /// A missing or partial block is the expected case and yields the input unchanged.</summary>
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

    /// <summary>The full pf-config body after install: the user's rules (any stale idnet block stripped first) plus our block in the
    /// translation section — so re-installing over a crashed run converges, and removal restores exactly what was there before us.</summary>
    internal static string BuildFileContent(string existing, int localPort, bool excludePlainSourcePorts = false)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        return InsertInTranslationSection(pristine, Block(localPort, excludePlainSourcePorts));
    }

    /// <summary>pf enforces rule order — options, normalization, queueing, translation (nat/rdr), filtering: an rdr appended at EOF lands AFTER the filter anchors of macOS' default /etc/pf.conf and pfctl refuses the whole file ("Rules must be in order"). Insert before the first top-level filter statement instead; a config without one keeps the append-at-EOF behavior. Once shared with <see cref="PfAppDirect"/>' translation half — since issue #19 terminated the local relay in userspace and nothing installs that block, this placement is the DNS block's own (the marker-pair walk below still never splits a stale pair).</summary>
    private const string IdnetMarkerPrefix = "# idnet "; // every client-managed pf marker (dns redirect, exit node, app direct) starts with it

    internal static string InsertInTranslationSection(string content, string block)
    {
        var lines = content.Split('\n');
        var openBlock = -1; // first line of the idnet-managed marker block we are inside, -1 outside — PfNat's pass line, and the pass half of a stale PfAppDirect pair a killed older run may still leave in the file (issue #19 installs none), are filter statements INSIDE marker pairs (plan macos-app-groups)
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith(IdnetMarkerPrefix, StringComparison.Ordinal))
            {
                if (t.Contains(" begin", StringComparison.Ordinal))
                {
                    openBlock = i;
                }
                else if (t.TrimEnd().EndsWith(" end", StringComparison.Ordinal))
                {
                    openBlock = -1;
                }

                continue;
            }

            if (t.StartsWith("anchor ", StringComparison.Ordinal) || t.StartsWith("match ", StringComparison.Ordinal) || t.StartsWith("block", StringComparison.Ordinal) || t.StartsWith("pass ", StringComparison.Ordinal))
            {
                if (openBlock >= 0)
                {
                    i = openBlock; // a filter rule inside one of our blocks: insert before that whole block, never between its markers
                }

                var prefix = string.Join('\n', lines[..i]); // split consumed the separators — re-close the line before our block starts
                if (prefix.Length > 0 && !prefix.EndsWith('\n'))
                {
                    prefix += "\n";
                }

                return prefix + block + string.Join('\n', lines[i..]); // before the first filter rule — translation section ends where filtering begins
            }
        }

        return content + block;
    }

    /// <summary>Install the redirection (macOS, needs root). Throws with the failing command's stderr or message — the caller
    /// degrades the session to system DNS, exactly like <see cref="DnsRedirect.Install"/>.</summary>
    public static void Install(int localPort, bool excludePlainSourcePorts = false)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("system DNS redirection on macOS needs pf — run it on a Mac");
        }

        var existing = File.Exists(PfConfPath) ? File.ReadAllText(PfConfPath) : "";
        File.WriteAllText(PfConfPath, BuildFileContent(existing, localPort, excludePlainSourcePorts)); // strip-first: converges over a stale/crashed run
        EnsurePfEnabled();
        MacNetConfig.RunIpc("pfctl", $"-f {PfConfPath}"); // validates the WHOLE config — a user's own syntax error fails us here (logged upstream)
    }

    /// <summary>Best-effort removal — session teardown and crash recovery (<see cref="MacNetConfig"/> cleanup). Never throws; strips only
    /// this client's marker block, leaves every other rule byte-for-byte. An emptied file is left in place: an inert pf.conf with no rules
    /// passes all traffic, so there is nothing to roll back (and deleting a file we may not have created would be worse).</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var existing = File.Exists(PfConfPath) ? File.ReadAllText(PfConfPath) : "";
            var stripped = StripBlock(existing);
            if (stripped != existing)
            {
                File.WriteAllText(PfConfPath, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
                MacNetConfig.RunIpcQuiet("pfctl", $"-f {PfConfPath}"); // the RUNNING ruleset keeps our rule until reloaded — without this a disconnect would black-hole all DNS to the dead port
            }
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>pf must be RUNNING for our rule to mean anything; enable it (install path — throws on failure). Leaving it enabled after
    /// removal is harmless: with no rules loaded, pf passes everything. Shared with <see cref="PfNat"/> — one daemon serves both blocks.</summary>
    internal static void EnsurePfEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo("sysctl", "-n net.inet.ip.fw.enable")
            { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var state = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (state != "1")
            {
                MacNetConfig.RunIpc("pfctl", "-E"); // off → on; already-on is a no-op above
            }
        }
        catch (Exception ex) { throw new Exception($"could not enable pf: {ex.Message}"); }
    }
}
