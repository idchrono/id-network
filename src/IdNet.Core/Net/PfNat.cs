using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>The macOS form of the exit-node role (the pf twin of Linux' <see cref="ExitNode"/> iptables MASQUERADE): a
/// marker-delimited block in <c>/etc/pf.conf</c> that NATs the overlay space out the WAN interface and passes its flows,
/// plus ip forwarding on at runtime. A mesh member running with <c>--exit-node</c> forwards other members' packets out
/// its physical NIC; without source-NAT they would carry 100.64.x.y sources no upstream accepts back from.
/// <para/>
/// The block COEXISTS with <see cref="PfDnsRedirect"/>'s own markers in the same file — each manages only its own
/// marker pair, so an exit node that also observes DNS (it never does: exit nodes skip local routing entirely) or a
/// future combined setup cannot clobber the other. The NAT line rewrites overlay sources to the WAN's OWN address as
/// they leave (<c>-> ({wan})</c>, pf's form of MASQUERADE); the single stateful pass opens only outbound-initiated flows —
/// replies ride the created states, so inbound-initiated connections into the mesh are never opened (the pf twin of Linux'
/// RELATED,ESTABLISHED-only reverse rule).
/// <para/>
/// The WAN interface is resolved from the CURRENT default route at install time (<c>route -n get default</c>) — an exit
/// node does not full-tunnel itself, so there is no server IP to resolve against. Re-installing over a crashed run or a
/// changed uplink converges: strip-first, then re-insert one fresh block in the translation section, before the filter
/// anchors (pf enforces rule order — see <see cref="PfDnsRedirect.InsertInTranslationSection"/>). Runtime forwarding is
/// set here; persistence across reboots belongs to the exit profile (<c>scripts/install-service-macos.sh</c> writes
/// <c>/etc/sysctl.conf</c>) — the same split as Linux' ExitNode + install script. The line/block builders are pure
/// data (testable off-macOS); execution needs root and shells out to <c>pfctl</c>/<c>sysctl</c>, reusing
/// <see cref="MacNetConfig"/>'s run helpers.</summary>
public static class PfNat
{
    /// <summary>The source range that gets NATed — the whole CGNAT block every hosted network allocates from (default is a
    /// /16, named networks take /24s in 100.65.x.0/24); a narrower rule would silently fail to NAT non-default networks.</summary>
    public const string OverlaySpace = ExitNode.OverlaySpace;

    internal const string MarkerBegin = "# idnet exit node begin — managed by the idnet client; do not edit between markers";
    internal const string MarkerEnd = "# idnet exit node end";

    /// <summary>The NAT line: rewrite overlay sources to the WAN's own address as they leave (exposed for tests).</summary>
    internal static string NatLine(string wan) => $"nat on {{{wan}}} inet from {OverlaySpace} to any -> ({wan})";

    /// <summary>The single stateful pass: new connections overlay→out; replies match the created states, so this never opens
    /// inbound-initiated flows into the mesh (exposed for tests).</summary>
    internal static string PassLine() => $"pass quick inet from {OverlaySpace} to any keep state";

    /// <summary>The marker-delimited block as written into the pf config (exposed for tests).</summary>
    internal static string Block(string wan) => $"{MarkerBegin}\n{NatLine(wan)}\n{PassLine()}\n{MarkerEnd}\n";

    /// <summary>Removes only THIS client's exit-node block from a pf-config body, leaving everything else — including
    /// <see cref="PfDnsRedirect"/>'s own marker pair — byte-for-byte (pure; testable). A missing or partial block is the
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

    /// <summary>The full pf-config body after install: the user's rules (any stale idnet exit-node block stripped first) plus our
    /// block in the translation section — so re-installing over a crashed run converges, and removal restores exactly what was there before us.</summary>
    internal static string BuildFileContent(string existing, string wan)
    {
        var pristine = StripBlock(existing);
        if (pristine.Length > 0 && !pristine.EndsWith('\n'))
        {
            pristine += "\n";
        }

        return PfDnsRedirect.InsertInTranslationSection(pristine, Block(wan));
    }

    /// <summary>Install the exit-node NAT (macOS, needs root): resolve the WAN interface, enable ip forwarding at runtime, write
    /// the block and reload pf. Throws with the failing command's stderr or message — the engine logs it and keeps the session up.</summary>
    public static void Install()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("exit-node NAT setup needs macOS (pf) — run it on a Mac");
        }

        var wan = MacNetConfig.ResolveDefaultInterface(); // fail fast BEFORE touching anything: no uplink → nothing to NAT onto
        if (wan is null)
        {
            throw new Exception("could not resolve the default-route interface for exit-node NAT (`route -n get default` returned nothing) — check that this host has an active uplink");
        }

        MacNetConfig.RunIpc("sysctl", "-w net.inet.ip.forwarding=1"); // runtime; persistence across reboots is the exit profile's job (install-service-macos.sh), same split as Linux' ExitNode
        PfDnsRedirect.EnsurePfEnabled(); // pf must be RUNNING for our rules to mean anything — shared with the DNS-redirect block

        var existing = File.Exists(PfDnsRedirect.PfConfPath) ? File.ReadAllText(PfDnsRedirect.PfConfPath) : "";
        File.WriteAllText(PfDnsRedirect.PfConfPath, BuildFileContent(existing, wan)); // strip-first: converges over a stale/crashed run; the DNS-redirect block (if present) survives untouched
        MacNetConfig.RunIpc("pfctl", $"-f {PfDnsRedirect.PfConfPath}"); // validates the WHOLE config — a user's own syntax error fails us here (logged upstream)
    }

    /// <summary>Best-effort removal — session teardown and crash recovery. Never throws; strips only this client's exit-node block,
    /// leaves every other rule byte-for-byte. An emptied file is left in place: an inert pf.conf with no rules passes all traffic, so
    /// there is nothing to roll back (and deleting a file we may not have created would be worse).</summary>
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
                File.WriteAllText(PfDnsRedirect.PfConfPath, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
                MacNetConfig.RunIpcQuiet("pfctl", $"-f {PfDnsRedirect.PfConfPath}"); // the RUNNING ruleset keeps our rule until reloaded — without this a disconnect would keep NATing (harmless but stale) and forwarding stays on, which is also harmless with no state
            }
        }
        catch { /* best effort by contract */ }
    }
}
