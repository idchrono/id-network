namespace IdNet.Core.Net;

/// <summary>The macOS form of system-DNS redirection (the pf twin of the Linux <see cref="DnsRedirect"/> IDNETDNS chain):
/// ONE rdr rule that sends every loopback-bound DNS query — apps asking the OS stub resolver (<c>127.0.0.53</c>, what
/// macOS always fronts) — to the local resolver instead, without any resolv.conf surgery (mDNSResponder regenerates that
/// file on network churn; a pf rule survives it). A list carrying a PLAIN forwarder may dial a loopback :53 itself, so the
/// mixed-list block puts a <c>no rdr</c> escape (<see cref="EscapeLine"/>) ahead of the rdr. The rules live in the dedicated
/// <see cref="PfAnchor.DnsName"/> anchor (issue #254), loaded at runtime and verified present in the kernel ruleset, so a
/// host <c>/etc/pf.conf</c> that does
/// not parse (and macOS 26's refusal of a whole-file <c>pfctl -f</c>) can never block the redirect.
/// <para/>
/// Installed while dns-forwarding is active; removed on disconnect and by crash recovery (<c>cleanup-routing</c>).
/// The rule/block builders are pure data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers. The old marker block in <c>/etc/pf.conf</c> is legacy cleanup only:
/// <see cref="Remove"/> strips it once, byte-for-byte safely, and reloads the file only when it actually changed.</summary>
public static class PfDnsRedirect
{
    /// <summary>The host pf configuration file — read only by the one-time legacy marker-block cleanup (<see cref="Remove"/>);
    /// the rules themselves live in the anchor. A literal Darwin path, not <c>Path.Combine</c> — tests read it on other hosts.</summary>
    public const string PfConfPath = "/etc/pf.conf";

    /// <summary>Bottom of the fixed 16-port source range (<see cref="Dns.PlainDnsClient.SourceRangeWidth"/>) plain DNS
    /// forwarder (plan dns-forwarding #135) sockets bind to on macOS. The mixed-list block escapes it with a leading
    /// <see cref="EscapeLine"/> so a plain forwarder query aimed at a loopback :53 (a resolver on this very machine) leaves
    /// the box instead of re-entering the redirection — the only thing that may ever originate :53 traffic from inside the
    /// tunnel under dns-forwarding.</summary>
    public const int PlainDnsSourcePortBase = 53500;

    internal const string MarkerBegin = "# idnet dns redirect begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet dns redirect end";

    /// <summary>The single rdr line for a local resolver on <paramref name="localPort"/> (exposed for tests). Captures exactly:
    /// udp/tcp 53, destination in the loopback space (apps → stub). The local resolver answers from its own (high, redirected-rule-own)
    /// port. DoH egress never touches :53; a MIXED list's plain forwarders (plan dns-forwarding #135) may target a loopback :53
    /// themselves, so the mixed-list block puts <see cref="EscapeLine"/> ahead of this rule — those queries escape to the real
    /// forwarder instead of looping back into the redirection. Darwin's pf parser demands an explicit interface and family on
    /// standalone rdr rules (<c>on lo0 inet</c>) — a bare "rdr pass out proto …" is a syntax error there.</summary>
    internal static string RuleLine(int localPort) =>
        $"rdr pass on lo0 inet proto {{ udp, tcp }} to 127.0.0.0/8 port 53 -> 127.0.0.1 port {localPort}";

    /// <summary>The plain-forwarder escape of a MIXED list — a standalone <c>no rdr</c> translation rule covering our fixed
    /// 16-port source range (<see cref="PlainDnsSourcePortBase"/>…+width−1, bound by <see cref="Dns.PlainDnsClient"/>), emitted
    /// BEFORE <see cref="RuleLine"/> because translation rules are first-match-wins: a plain dial aimed at a loopback :53 leaves
    /// untranslated instead of re-entering the redirection. It is a separate rule rather than a clause on the rdr because
    /// Darwin's pf has no <c>!</c> port negation — every <c>port ! …</c> form is a <c>syntax error</c> that makes pfctl refuse
    /// the whole anchor file and degrades the session to system DNS (issue #295).</summary>
    internal static string EscapeLine() =>
        $"no rdr on lo0 inet proto {{ udp, tcp }} from any port {PlainDnsSourcePortBase}:{PlainDnsSourcePortBase + Dns.PlainDnsClient.SourceRangeWidth - 1} to 127.0.0.0/8 port 53";

    /// <summary>The marker-delimited rule block loaded into the anchor (exposed for tests).</summary>
    internal static string Block(int localPort, bool excludePlainSourcePorts = false) =>
        excludePlainSourcePorts
            ? $"{MarkerBegin}\n{EscapeLine()}\n{RuleLine(localPort)}\n{MarkerEnd}\n"
            : $"{MarkerBegin}\n{RuleLine(localPort)}\n{MarkerEnd}\n";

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

                continue; // drop the whole block incl. markers — a stale pair is never rewritten, only removed
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    /// <summary>The anchor name, rule block and required kernel signatures of <paramref name="localPort"/> — the seam
    /// <see cref="Install"/> runs through, pinned off-host by tests. The signatures survive <c>pfctl -sn</c>: the redirect
    /// target and the loopback destination, plus the plain-forwarder escape when one is configured — for the escape only
    /// single tokens of the <c>no rdr</c> line are used (<c>no rdr on lo0</c>, <see cref="PlainDnsSourcePortBase"/>), because
    /// pf builds normalise a range differently (<c>53500:53515</c> vs <c>53500 &gt;&lt; 53515</c>). Computing a plan writes
    /// nothing — the anchor load path (<see cref="PfAnchor.Apply"/>) is the only place a file is born.</summary>
    internal static (string Anchor, string Rules, IReadOnlyList<string> Signatures) Plan(int localPort, bool excludePlainSourcePorts = false)
    {
        var signatures = new List<string> { $"-> 127.0.0.1 port {localPort}", "127.0.0.0/8" };
        if (excludePlainSourcePorts)
        {
            signatures.Add("no rdr on lo0"); // pfctl -sn keeps the escape rule; these tokens survive its normalisation
            signatures.Add($"{PlainDnsSourcePortBase}");
        }

        return (PfAnchor.DnsName, Block(localPort, excludePlainSourcePorts), signatures);
    }

    /// <summary>Install the redirection (macOS, needs root): enable pf, then load the block into
    /// <see cref="PfAnchor.DnsName"/> and verify the kernel ruleset contains it. Throws with the failing command's stderr or
    /// message — the caller degrades the session to system DNS, exactly like <see cref="DnsRedirect.Install"/>. The host's
    /// <c>/etc/pf.conf</c> is never written or reloaded: the anchor load is atomic and replaces the previous anchor content,
    /// so a reconnect converges on one rdr rule.</summary>
    public static void Install(int localPort, bool excludePlainSourcePorts = false)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("system DNS redirection on macOS needs pf — run it on a Mac");
        }

        EnsurePfEnabled(); // pf OFF must not let the redirect load into an inert anchor
        var (anchor, rules, signatures) = Plan(localPort, excludePlainSourcePorts);
        PfAnchor.Apply(anchor, rules, signatures, tempDir: null, run: MacNetConfig.RunIpc, capture: MacNetConfig.CaptureIpc);
    }

    /// <summary>Best-effort removal — session teardown and crash recovery (<see cref="MacNetConfig"/> cleanup). Never throws;
    /// flushes the anchor, then strips only this client's legacy marker block out of the pf config, leaving every other rule
    /// and the sibling marker pairs byte-for-byte, and reloads the file only when the strip actually changed it. An emptied
    /// file is left in place: an inert pf.conf with no rules passes all traffic, so there is nothing to roll back (and
    /// deleting a file we may not have created would be worse).</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            RemoveWith(PfConfPath, MacNetConfig.RunIpcQuiet, MacNetConfig.RunIpcQuiet);
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>The seam behind <see cref="Remove"/>: flush the DNS anchor so a crashed session's redirect does not outlive
    /// the cleanup, then remove the pre-#254 marker block from <paramref name="path"/> and reload that file only when the
    /// strip changed it. The reload is the legacy path only; the anchor load is proven by <see cref="Install"/>.</summary>
    internal static void RemoveWith(string path, Action<string, string> flush, Action<string, string> reload)
    {
        flush("pfctl", PfAnchor.FlushArgs(PfAnchor.DnsName)); // RunIpcQuiet in production: a missing anchor must not block the legacy strip
        var existing = File.Exists(path) ? File.ReadAllText(path) : "";
        var stripped = StripBlock(existing);
        if (stripped != existing)
        {
            File.WriteAllText(path, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
            reload("pfctl", $"-f {path}"); // the RUNNING ruleset keeps our rule until reloaded — without this a disconnect would black-hole all DNS to the dead port
        }
    }

    /// <summary>pf must be RUNNING for our rule to mean anything; enable it (install path — throws on failure). Leaving it enabled after
    /// removal is harmless: with no rules loaded, pf passes everything. Shared with <see cref="PfNat"/> — one daemon serves both blocks.
    /// The probe is <c>pfctl -s info</c> (the same read the doctor does): modern macOS has no ipfw, so the old
    /// <c>sysctl net.inet.ip.fw.enable</c> probe answered "unknown oid" and issued a wrong pf-enable decision.</summary>
    internal static void EnsurePfEnabled()
    {
        try
        {
            EnsurePfEnabled(() => MacNetConfig.CaptureIpc("pfctl", "-s info"), () => MacNetConfig.RunIpc("pfctl", "-E"));
        }
        catch (Exception ex) { throw new Exception($"could not enable pf: {ex.Message}"); }
    }

    /// <summary>Enable pf exactly once when <paramref name="readStatus"/> does not report it enabled — the delegate seam the
    /// tests drive (production passes <c>pfctl -s info</c> and <c>pfctl -E</c>). An already-enabled pf issues no redundant
    /// <c>-E</c>; nothing else is ever probed (in particular no <c>sysctl</c>).</summary>
    internal static void EnsurePfEnabled(Func<string> readStatus, Action enable)
    {
        if (!PfStatusEnabled(readStatus()))
        {
            enable();
        }
    }

    /// <summary>True when <c>pfctl -s info</c> output reports <c>Status: Enabled</c> — leading/trailing whitespace ignored,
    /// ordinal ignore case (pure; testable off-macOS).</summary>
    internal static bool PfStatusEnabled(string pfInfo) =>
        pfInfo.Trim().StartsWith("Status: Enabled", StringComparison.OrdinalIgnoreCase);
}
