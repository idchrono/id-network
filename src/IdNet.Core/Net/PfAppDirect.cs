namespace IdNet.Core.Net;

/// <summary>The cleanup-only remnant of the macOS "this device" relay (issue #19). The relay terminates in userspace and installs
/// no pf rule at all: the write-back redirection this block used to carry measured dead on macOS 26 — xnu never delivers the
/// daemon's injected packets to a loopback listener, so no <c>route-to</c>/<c>rdr</c> shape can hand a flow to a local port (and
/// suppressing the kernel's RSTs turned out to be neither possible on the <c>tcp_respond</c> path nor necessary: the relay filters
/// them by its own flow state). What survives here is the marker pair an older version wrote into /etc/pf.conf, plus the code that
/// finds and strips it: app-mode teardown (<c>MacPlatform.RemoveAppDirect</c>) and crash recovery (<c>cleanup-routing</c>) remove a
/// block a killed run left behind, restoring every other rule byte-for-byte — <see cref="PfNat"/>'s and
/// <see cref="PfDnsRedirect"/>'s own marker pairs included. Nothing installs this block any more;
/// <see cref="MacProbe.HasAppDirectBlock"/> reads a surviving pair as a stale run and the doctor says "run cleanup-routing".
/// <para/>
/// An older version wrote its two halves between the SAME marker pair — the <c>no rdr</c> + <c>rdr on lo0 … → 127.0.0.1:</c>port
/// lines in the translation section (before the first top-level filter statement, the same slot old versions also used for
/// <see cref="PfDnsRedirect"/>'s rdr, because pf refuses a file whose sections are out of order; issue #254 loads that rdr into a
/// runtime anchor instead) and the <c>pass … route-to (lo0 127.0.0.1)</c> line at the end of
/// the file — so one <see cref="StripBlock"/> removes both. <see cref="MacProbe.HasAppDirectBlock"/> matches on
/// <see cref="MarkerBegin"/> alone, so a half-written pair (killed mid-install) is still detected and stripped.</summary>
public static class PfAppDirect
{
    internal const string MarkerBegin = "# idnet app direct begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet app direct end";

    /// <summary>Removes EVERY app-direct block (both halves, and a half-written one: everything from its begin marker to the end
    /// marker or end of file) from a pf-config body, leaving everything else — including <see cref="PfNat"/>'s and
    /// <see cref="PfDnsRedirect"/>'s marker pairs and the user's own rules — byte-for-byte (pure; testable). A missing block is the
    /// expected case and yields the input unchanged; running it twice converges on the same body.</summary>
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

    /// <summary>Best-effort removal of a stale block — app-mode teardown and crash recovery (<c>cleanup-routing</c>). Never throws;
    /// strips only this client's app-direct blocks, leaves every other rule byte-for-byte. An emptied file is left in place (cf.
    /// <see cref="PfNat.Remove"/>).</summary>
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
}
