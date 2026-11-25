using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>The macOS form of the exit-node role (the pf twin of Linux' <see cref="ExitNode"/> iptables MASQUERADE): ONE
/// NAT rule plus ONE stateful pass that NATs the overlay space out the WAN interface and passes its flows, plus ip
/// forwarding on at runtime. A mesh member running with <c>--exit-node</c> forwards other members' packets out its
/// physical NIC; without source-NAT they would carry 100.64.x.y sources no upstream accepts back from. The rules live in
/// the dedicated <see cref="PfAnchor.NatName"/> anchor (issue #254), loaded at runtime and verified present in the kernel
/// ruleset — <c>-s nat</c> carries the nat line, <c>-s rules</c> the pass line — so a host <c>/etc/pf.conf</c> that does
/// not parse can never block the exit node, and nothing is written to the host's file during a connect.
/// <para/>
/// The NAT line rewrites overlay sources to the WAN's OWN address as they leave (<c>-> ({wan})</c>, pf's form of
/// MASQUERADE); the single stateful pass opens only outbound-initiated flows — replies ride the created states, so
/// inbound-initiated connections into the mesh are never opened (the pf twin of Linux' RELATED,ESTABLISHED-only reverse
/// rule). The anchor is independent of <see cref="PfDnsRedirect"/>'s, so an exit node that also observes DNS (it never
/// does: exit nodes skip local routing entirely) or a future combined setup cannot clobber the other.
/// <para/>
/// The WAN interface is resolved from the CURRENT default route at install time (<c>route -n get default</c>) — an exit
/// node does not full-tunnel itself, so there is no server IP to resolve against. The anchor load replaces the previous
/// anchor content atomically, so re-installing over a crashed run or a changed uplink converges on one NAT rule. Runtime
/// forwarding is set here; persistence across reboots belongs to the exit profile (<c>install-service --exit-node</c>
/// writes <c>/etc/sysctl.conf</c>) — the same split as Linux' ExitNode + install script. The old marker block in
/// <c>/etc/pf.conf</c> is legacy cleanup only: <see cref="Remove"/> strips it once, byte-for-byte safely, and reloads the
/// file only when it actually changed. The line/block builders are pure data (testable off-macOS); execution needs root
/// and shells out to <c>pfctl</c>/<c>sysctl</c>, reusing <see cref="MacNetConfig"/>'s run helpers.</summary>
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

    /// <summary>The marker-delimited rule block loaded into the anchor (exposed for tests).</summary>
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

                continue; // drop the whole block incl. markers — a stale pair is never rewritten, only removed
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    /// <summary>The anchor name, rule block and required kernel signatures of <paramref name="wan"/> — the seam
    /// <see cref="Install"/> runs through, pinned off-host by tests. <c>pfctl -sn</c> must carry the NAT pool target and
    /// <c>pfctl -sr</c> the overlay pass source; the helper verifies both captures.</summary>
    internal static (string Anchor, string Rules, IReadOnlyList<string> Signatures) Plan(string wan) =>
        (PfAnchor.NatName, Block(wan), [$"-> ({wan})", $"from {OverlaySpace}"]);

    /// <summary>Install the exit-node NAT (macOS, needs root): resolve the WAN interface, enable ip forwarding at runtime,
    /// then load the block into <see cref="PfAnchor.NatName"/> and verify the kernel ruleset contains it. Throws with the
    /// failing command's stderr or message — the engine logs it and keeps the session up. The host's <c>/etc/pf.conf</c> is
    /// never written or reloaded; the anchor load is atomic and replaces the previous anchor content, so a reconnect or an
    /// uplink change converges on one NAT rule.</summary>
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

        MacNetConfig.RunIpc("sysctl", "-w net.inet.ip.forwarding=1"); // runtime; persistence across reboots is the exit profile's job (install-service --exit-node), same split as Linux' ExitNode
        PfDnsRedirect.EnsurePfEnabled(); // pf must be RUNNING for our rules to mean anything — shared with the DNS-redirect block

        var (anchor, rules, signatures) = Plan(wan);
        PfAnchor.Apply(anchor, rules, signatures, tempDir: null, run: MacNetConfig.RunIpc, capture: MacNetConfig.CaptureIpc);
    }

    /// <summary>Best-effort removal — session teardown and crash recovery. Never throws; flushes the anchor, then strips only
    /// this client's legacy exit-node block out of the pf config, leaving every other rule and the sibling marker pairs
    /// byte-for-byte, and reloads the file only when the strip actually changed it. An emptied file is left in place: an
    /// inert pf.conf with no rules passes all traffic, so there is nothing to roll back (and deleting a file we may not have
    /// created would be worse).</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            RemoveWith(PfDnsRedirect.PfConfPath, MacNetConfig.RunIpcQuiet, MacNetConfig.RunIpcQuiet);
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>The seam behind <see cref="Remove"/>: flush the NAT anchor so a crashed session's translation does not
    /// outlive the cleanup, then remove the pre-#254 marker block from <paramref name="path"/> and reload that file only
    /// when the strip changed it. The reload is the legacy path only; the anchor load is proven by <see cref="Install"/>.</summary>
    internal static void RemoveWith(string path, Action<string, string> flush, Action<string, string> reload)
    {
        flush("pfctl", PfAnchor.FlushArgs(PfAnchor.NatName)); // RunIpcQuiet in production: a missing anchor must not block the legacy strip
        var existing = File.Exists(path) ? File.ReadAllText(path) : "";
        var stripped = StripBlock(existing);
        if (stripped != existing)
        {
            File.WriteAllText(path, stripped.Length == 0 ? "" : stripped); // only touch the file when we actually own something in it
            reload("pfctl", $"-f {path}"); // the RUNNING ruleset keeps our rule until reloaded — without this a disconnect would keep NATing (harmless but stale) and forwarding stays on, which is also harmless with no state
        }
    }
}
