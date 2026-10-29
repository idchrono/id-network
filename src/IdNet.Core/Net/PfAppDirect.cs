using System.Net;

namespace IdNet.Core.Net;

/// <summary>The pf half of the macOS relay for "this device" verdicts in app mode (plan macos-app-groups, phase 2): pf cannot match a
/// process, so the client decides per flow on the packet that already reached its utun, and a TCP flow whose app group exits through
/// this device is written BACK into the same utun (<c>MacPlatform.Reflect</c> → <c>MacLocalRelay.Handle</c>). This block catches
/// exactly those packets as they come in on the utun from the session's own overlay address, <c>route-to</c>s them onto <c>lo0</c>
/// (the full tunnel's /1 split would otherwise hand them straight back to the utun) and <c>rdr</c>s them there to the relay's listener
/// on <c>127.0.0.1:</c>port, which splices each connection to a socket scoped to the physical uplink. The relay's replies go to the
/// overlay address — a local one, so they stay on <c>lo0</c>, where pf undoes the <c>rdr</c> and the app's socket gets them. UDP and
/// ICMP echo never come here (the relay carries them on its own sockets).
/// <para/>
/// Two places — pf.conf demands its sections in order (options, normalization, queueing, translation, filtering) and refuses the whole
/// file otherwise ("Rules must be in order"): the <c>no rdr</c> + <c>rdr</c> lines go into the translation section exactly where
/// <see cref="PfDnsRedirect"/> puts its rdr (before the first top-level filter statement — on the stock macOS file that is
/// <c>anchor "com.apple/*"</c>), the <c>pass … route-to</c> line goes at the end of the file (filtering section, after Apple's
/// anchor). Both sit between the SAME marker pair, so one <see cref="StripBlock"/> removes both and leaves <see cref="PfNat"/>'s and
/// <see cref="PfDnsRedirect"/>'s own pairs byte-for-byte; no anchor of our own is used because neither existing block uses one (a
/// <c>rdr-anchor</c>/<c>anchor</c> pair would still need two placements in the main file plus a second <c>pfctl -a</c> load).
/// <para/>
/// The pass rule matches only TCP from the session's overlay source to a non-overlay destination: mesh traffic (to 100.64.0.0/10) is
/// never relayed, and inbound mesh packets the engine writes into the utun carry a PEER's source, never our own. The <c>no rdr</c>
/// keeps the app's own traffic to itself and to loopback out of the redirect. pf must filter <c>lo0</c> — a pf.conf with
/// <c>set skip on lo0</c> is refused at install (<see cref="HasSkipLo0"/>).
/// <para/>
/// The builders are pure data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers.</summary>
public static class PfAppDirect
{
    internal const string MarkerBegin = "# idnet app direct begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet app direct end";

    /// <summary>The translation half, first line: the app's TCP to its own overlay address or to loopback is never redirected
    /// (exposed for tests).</summary>
    internal static string NoRdrLine(IPAddress overlay) =>
        $"no rdr on lo0 inet proto tcp from {overlay}/32 to {{ {overlay}/32, 127.0.0.0/8 }}";

    /// <summary>The translation half, second line: every other TCP connection of the overlay source arriving on <c>lo0</c> goes to the
    /// relay's listener (exposed for tests).</summary>
    internal static string RdrLine(IPAddress overlay, int relayPort) =>
        $"rdr on lo0 inet proto tcp from {overlay}/32 to any -> 127.0.0.1 port {relayPort}";

    /// <summary>The filtering half: a written-back TCP packet (in on the utun, from our own overlay address, to anything outside the
    /// overlay) is routed onto <c>lo0</c>; <c>keep state</c> lets the replies back in (exposed for tests).</summary>
    internal static string PassLine(string utun, IPAddress overlay) =>
        $"pass in quick on {utun} route-to (lo0 127.0.0.1) inet proto tcp from {overlay}/32 to ! {ExitNode.OverlaySpace} keep state";

    /// <summary>The marker-delimited translation block (exposed for tests).</summary>
    internal static string TranslationBlock(IPAddress overlay, int relayPort) =>
        $"{MarkerBegin}\n{NoRdrLine(overlay)}\n{RdrLine(overlay, relayPort)}\n{MarkerEnd}\n";

    /// <summary>The marker-delimited filtering block (exposed for tests).</summary>
    internal static string FilterBlock(string utun, IPAddress overlay) => $"{MarkerBegin}\n{PassLine(utun, overlay)}\n{MarkerEnd}\n";

    /// <summary>Whether a pf-config body tells pf to skip <c>lo0</c> (<c>set skip on lo0</c>, also inside a <c>{ … }</c> list or via
    /// the <c>lo</c> interface group) — then the <c>rdr on lo0</c> never fires and the relay gets nothing (pure; testable).</summary>
    internal static bool HasSkipLo0(string pfConf)
    {
        foreach (var raw in pfConf.Split('\n'))
        {
            var hash = raw.IndexOf('#');
            var line = (hash >= 0 ? raw[..hash] : raw).Trim();
            if (!line.StartsWith("set ", StringComparison.Ordinal))
            {
                continue;
            }

            var words = line.Split([' ', '\t', '{', '}', ','], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 3 && words[1] == "skip" && words[2] == "on" && words[3..].Any(w => w is "lo0" or "lo"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes EVERY app-direct block (both halves) from a pf-config body, leaving everything else — including
    /// <see cref="PfNat"/>'s and <see cref="PfDnsRedirect"/>'s marker pairs — byte-for-byte (pure; testable). A missing or partial
    /// block is the expected case and yields the input unchanged.</summary>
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

                continue; // drop the whole block incl. markers — re-install converges on one fresh copy of each half
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    /// <summary>The full pf-config body after install: the user's rules (any stale app-direct blocks stripped first), the rdr half in
    /// the translation section and the pass half at the end — so re-installing (an overlay-IP change, a crashed run) converges, and
    /// removal restores exactly what was there before us.</summary>
    internal static string BuildFileContent(string existing, string utun, IPAddress overlay, int relayPort)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        var translated = PfDnsRedirect.InsertInTranslationSection(pristine, TranslationBlock(overlay, relayPort)); // same placement as the DNS rdr — translation before filtering
        if (translated.Length > 0 && !translated.EndsWith('\n'))
        {
            translated += "\n";
        }

        return translated + FilterBlock(utun, overlay); // filtering section: after every filter statement already there (Apple's anchor included)
    }

    /// <summary>Install the relay block (macOS, needs root) for the session's utun and overlay address, redirecting to the relay's
    /// listener on <c>127.0.0.1:</c><paramref name="relayPort"/>: write the block (strip-first), reload pf, make sure pf runs. Throws
    /// with the failing command's stderr or message (or when pf.conf skips <c>lo0</c>) — the engine then logs an error and runs the
    /// session without "this device" for app groups.</summary>
    public static void Install(string utun, IPAddress overlay, int relayPort)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("the app-direct relay needs macOS (pf) — run it on a Mac");
        }

        RequireInterfaceName(utun); // written verbatim into pf.conf — a name is letters and digits only (utun7)
        ArgumentOutOfRangeException.ThrowIfLessThan(relayPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(relayPort, 65535);

        var existing = File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";
        if (HasSkipLo0(existing))
        {
            throw new InvalidOperationException("pf skips lo0 (\"set skip on lo0\" in /etc/pf.conf) — the app-direct relay needs pf on lo0");
        }

        File.WriteAllText(PfDnsRedirect.PfConfPath, BuildFileContent(existing, utun, overlay, relayPort)); // strip-first: converges over a stale/crashed run or a previous overlay IP / relay port; the NAT and DNS blocks survive untouched
        MacNetConfig.RunIpc("pfctl", $"-f {PfDnsRedirect.PfConfPath}"); // validates the WHOLE config — a user's own syntax error fails us here (logged upstream)
        PfDnsRedirect.EnsurePfEnabled(); // pf must be RUNNING; already-enabled is a no-op (the shared check reads the state before `pfctl -E`)
    }

    /// <summary>Best-effort removal — app-mode teardown and crash recovery (<c>cleanup-routing</c>). Never throws; strips only this
    /// client's app-direct blocks, leaves every other rule byte-for-byte. An emptied file is left in place (cf. <see cref="PfNat.Remove"/>).</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var existing = File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";
            var stripped = StripBlock(existing);
            if (stripped != existing)
            {
                File.WriteAllText(PfDnsRedirect.PfConfPath, stripped); // only touch the file when we actually own something in it
                MacNetConfig.RunIpcQuiet("pfctl", $"-f {PfDnsRedirect.PfConfPath}"); // the RUNNING ruleset keeps our rules until reloaded
            }
        }
        catch { /* best effort by contract */ }
    }

    private static void RequireInterfaceName(string name)
    {
        if (name.Length == 0 || !name.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{name}' is not an interface name pf.conf can take");
        }
    }
}
