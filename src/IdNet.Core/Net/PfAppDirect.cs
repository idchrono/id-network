using System.Net;

namespace IdNet.Core.Net;

/// <summary>The macOS reflection of "this device" verdicts in app mode (plan macos-app-groups, phase 2): pf cannot match a process,
/// so the client decides per flow on the packet that already reached its utun, and a flow whose app group exits through this device
/// is written BACK into the same utun (<c>MacPlatform.Reflect</c>). This block catches exactly those packets as they come in on the
/// utun from the session's own overlay address and sends them out the physical uplink (<c>route-to</c> — the full tunnel's /1 split
/// would otherwise hand them straight back to the utun), source-NATed to the WAN's own address so replies find their way home.
/// <para/>
/// Two rules, two places — pf.conf demands its sections in order (options, normalization, queueing, translation, filtering) and refuses
/// the whole file otherwise ("Rules must be in order"): the <c>nat</c> line goes into the translation section exactly where
/// <see cref="PfDnsRedirect"/> puts its rdr (before the first top-level filter statement — on the stock macOS file that is
/// <c>anchor "com.apple/*"</c>), the <c>pass … route-to</c> line goes at the end of the file (filtering section, after Apple's
/// anchor). Both sit between the SAME marker pair, so one <see cref="StripBlock"/> removes both and leaves <see cref="PfNat"/>'s and
/// <see cref="PfDnsRedirect"/>'s own pairs byte-for-byte; no anchor of our own is used because neither existing block uses one (a
/// <c>nat-anchor</c>/<c>anchor</c> pair would still need two placements in the main file plus a second <c>pfctl -a</c> load).
/// <para/>
/// The pass rule matches only the session's overlay source with a non-overlay destination: mesh traffic (to 100.64.0.0/10) is never
/// reflected, and inbound mesh packets the engine writes into the utun carry a PEER's source, never our own. No ip forwarding is
/// needed: a <c>route-to</c> on an inbound rule hands the packet straight to the WAN's output (pf_route), which runs the outbound pf
/// pass — and with it the nat line — on that interface (the macOS 26 spike, plan macos-app-groups step 9, verifies this end to end).
/// <para/>
/// The builders are pure data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers.</summary>
public static class PfAppDirect
{
    internal const string MarkerBegin = "# idnet app direct begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet app direct end";

    /// <summary>The translation half: the session's overlay source leaves the WAN as the WAN's own address (exposed for tests).</summary>
    internal static string NatLine(string wan, IPAddress overlay) => $"nat on {wan} inet from {overlay}/32 to any -> ({wan})";

    /// <summary>The filtering half: a reflected packet (in on the utun, from our own overlay address, to anything outside the overlay)
    /// is routed out the WAN via the physical gateway; <c>keep state</c> lets the replies back in (exposed for tests).</summary>
    internal static string PassLine(string utun, string wan, IPAddress gateway, IPAddress overlay) =>
        $"pass in quick on {utun} route-to ({wan} {gateway}) inet from {overlay}/32 to ! {ExitNode.OverlaySpace} keep state";

    /// <summary>The marker-delimited translation block (exposed for tests).</summary>
    internal static string TranslationBlock(string wan, IPAddress overlay) => $"{MarkerBegin}\n{NatLine(wan, overlay)}\n{MarkerEnd}\n";

    /// <summary>The marker-delimited filtering block (exposed for tests).</summary>
    internal static string FilterBlock(string utun, string wan, IPAddress gateway, IPAddress overlay) =>
        $"{MarkerBegin}\n{PassLine(utun, wan, gateway, overlay)}\n{MarkerEnd}\n";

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

    /// <summary>The full pf-config body after install: the user's rules (any stale app-direct blocks stripped first), the nat half in
    /// the translation section and the pass half at the end — so re-installing (an overlay-IP change, a crashed run) converges, and
    /// removal restores exactly what was there before us.</summary>
    internal static string BuildFileContent(string existing, string utun, IPAddress overlay, string wan, IPAddress gateway)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        var translated = PfDnsRedirect.InsertInTranslationSection(pristine, TranslationBlock(wan, overlay)); // same placement as the DNS rdr — translation before filtering
        if (translated.Length > 0 && !translated.EndsWith('\n'))
        {
            translated += "\n";
        }

        return translated + FilterBlock(utun, wan, gateway, overlay); // filtering section: after every filter statement already there (Apple's anchor included)
    }

    /// <summary>Install the reflection block (macOS, needs root) for the session's utun and overlay address, out the WAN interface via
    /// the physical gateway: write the block (strip-first), reload pf, make sure pf runs. Throws with the failing command's stderr or
    /// message — the engine then logs an error and runs the session without reflection.</summary>
    public static void Install(string utun, IPAddress overlay, string wan, IPAddress gateway)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("app-direct reflection needs macOS (pf) — run it on a Mac");
        }

        RequireInterfaceName(utun);
        RequireInterfaceName(wan); // both are written verbatim into pf.conf — a name is letters and digits only (utun7, en0)

        var existing = File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";
        File.WriteAllText(PfDnsRedirect.PfConfPath, BuildFileContent(existing, utun, overlay, wan, gateway)); // strip-first: converges over a stale/crashed run or a previous overlay IP; the NAT and DNS blocks survive untouched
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
