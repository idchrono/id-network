using System.Diagnostics;
using IdNet.Core.Dns;

namespace IdNet.Core.Net;

/// <summary>The macOS form of system-DNS redirection (the pf twin of the Linux <see cref="DnsRedirect"/> IDNETDNS chain):
/// a marker-delimited block in <c>/etc/pf.conf</c> with ONE rdr rule that sends every loopback-bound DNS query — apps
/// asking the OS stub resolver (<c>127.0.0.53</c>, what macOS always fronts) — to the local resolver instead, without any
/// resolv.conf surgery (mDNSResponder regenerates that file on network churn; a pf rule survives it).
/// <para/>
/// Loop avoidance is by SENDER, not by socket mark: Darwin has no SO_MARK, so this client's own forwards would look like
/// apps' queries — except the forwarding resolver sends them from <see cref="DnsServer.UpstreamSource"/> (127.0.0.2), and
/// the rule excludes exactly that sender. The stub daemon's OWN upstream queries go to REAL DNS (non-loopback destinations)
/// and never match a loopback-destination rule, so they escape without any extra clause — the same traffic split as Linux'
/// <c>! -d 127/8 RETURN</c>, reached differently.
/// <para/>
/// Only STUB hosts are supported: when /etc/resolv.conf lists real servers directly there is no sender to exclude (apps and
/// this client's forwards share the interface address), so such a host would loop — refused by name, like v1 was for all of macOS.
/// Installed while per-domain exit-routing rules are active; removed on disconnect and by crash recovery (<c>cleanup-routing</c>).
/// The rule/block builders are pure data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers.</summary>
public static class PfDnsRedirect
{
    /// <summary>The pf configuration file the block is managed in (a literal Darwin path, not <c>Path.Combine</c> — tests read it on other hosts).</summary>
    public const string PfConfPath = "/etc/pf.conf";

    internal const string MarkerBegin = "# idnet dns redirect begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet dns redirect end";

    /// <summary>The single rdr line for a local resolver on <paramref name="localPort"/> (exposed for tests). Captures exactly:
    /// udp/tcp 53, destination in the loopback space (apps → stub), sender NOT this client's dedicated forward source.
    /// Darwin's pf parser demands an explicit interface and family on standalone rdr rules (<c>on lo0 inet</c>) and negates
    /// addresses with <c>!</c>, not the word <c>not</c> — a bare "rdr pass out proto … from not X" is a syntax error there.</summary>
    internal static string RuleLine(int localPort) =>
        $"rdr pass on lo0 inet proto {{ udp, tcp }} from ! {DnsServer.UpstreamSource} to 127.0.0.0/8 port 53 -> 127.0.0.1 port {localPort}";

    /// <summary>The marker-delimited block as written into the pf config (exposed for tests).</summary>
    internal static string Block(int localPort) => $"{MarkerBegin}\n{RuleLine(localPort)}\n{MarkerEnd}\n";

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
    internal static string BuildFileContent(string existing, int localPort)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        return InsertInTranslationSection(pristine, Block(localPort));
    }

    /// <summary>pf enforces rule order — options, normalization, queueing, translation (nat/rdr), filtering: an rdr appended at EOF lands AFTER the filter anchors of macOS' default /etc/pf.conf and pfctl refuses the whole file ("Rules must be in order"). Insert before the first top-level filter statement instead; a config without one keeps the append-at-EOF behavior.</summary>
    private static string InsertInTranslationSection(string content, string block)
    {
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("anchor ", StringComparison.Ordinal) || t.StartsWith("match ", StringComparison.Ordinal) || t.StartsWith("block", StringComparison.Ordinal) || t.StartsWith("pass ", StringComparison.Ordinal))
            {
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

    /// <summary>Refused-by-name gate (pure, so it is testable off-macOS): observation needs the host's stub resolver as upstream.
    /// On a non-stub host apps and this client's own forwards share one sender address — with no SO_MARK to exclude by, every
    /// forwarded query would bounce back into us.</summary>
    internal static void Validate(int localPort, bool escapeNonLocal)
    {
        if (!escapeNonLocal)
        {
            throw new Exception("macOS system-DNS observation needs the host's stub resolver as upstream (127/8 in /etc/resolv.conf): without SO_MARK there is no way to tell this client's own forwards from apps' direct queries, so a non-stub macOS host would loop — per-domain exit routing observes nothing there");
        }
    }

    /// <summary>Install the redirection (macOS, needs root). Throws with the failing command's stderr or message — the caller logs
    /// and continues (the mesh stays up, the host keeps its own DNS), exactly like <see cref="DnsRedirect.Install"/>.</summary>
    public static void Install(int localPort, bool escapeNonLocal = false)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("system DNS redirection on macOS needs pf — run it on a Mac");
        }

        Validate(localPort, escapeNonLocal);

        var existing = File.Exists(PfConfPath) ? File.ReadAllText(PfConfPath) : "";
        File.WriteAllText(PfConfPath, BuildFileContent(existing, localPort)); // strip-first: converges over a stale/crashed run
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
