using System.Net;
using System.Net.Sockets;

namespace IdNet.Core.Net;

/// <summary>The Windows loopback-<c>:53</c> bind-fallback chain (plan windows-exit-rules-dns-observation): adapter DNS
/// lists carry no port, so a redirecting resolver MUST hold <c>:53</c> — but <c>:53</c> is commonly squatted (ICS'
/// svchost on <c>0.0.0.0:53</c>, Win11's dnscache stub on <c>127.0.0.53:53</c>), and a failed bind silently killed DNS
/// observation (per-domain exit rules inert). <see cref="Select"/> therefore tries, in order:
/// <list type="number">
/// <item>plain bind <c>127.0.0.1:&lt;port&gt;</c> — the normal case (nothing holds :53);</item>
/// <item><c>127.0.0.1:&lt;port&gt;</c> with <c>SO_REUSEADDR</c> — Windows lets a specific-address reuse bind coexist with
/// a wildcard holder that did not exclude reuse (the ICS shape, probe-verified) and delivers each query to the most
/// specific match; the resolver socket must then carry the same option (<c>DnsServer</c>'s reuseAddress), or the real
/// bind fails where the probe succeeded;</item>
/// <item>the marker aliases <c>127.0.0.54</c>..<c>127.0.0.58</c> — the address-disjoint guarantee: for each candidate
/// the loopback alias is ensured via <c>netsh interface ip add address "Loopback Pseudo-Interface 1" &lt;ip&gt;
/// 255.255.255.255</c> (behind <see cref="WinDnsOverride.ExecOverride"/> — an "already assigned" answer is success, so
/// a crashed run's leftover alias is reused, never doubled), then the bind is probed plain and with reuse.
/// <c>127.0.0.53</c> is NEVER a candidate — that is the dnscache stub's own address, and answering from it would feed
/// the stub's queries back into itself.</item>
/// </list>
/// All attempts failing throws with every attempt listed (the engine's existing degrade/log paths handle it — loud, never
/// silent). The chosen address rides back to the caller, which persists it in the DNS-override state file
/// (<see cref="WinDnsOverride.Install"/>'s <c>MarkerIp</c>); teardown deletes a recorded alias via
/// <see cref="RemoveMarker"/> — best effort, since a reboot clears active-store aliases anyway and the next run's add is
/// idempotent.
/// <para/>
/// Bind attempts are THROWAWAY <see cref="UdpClient"/>-shape probes (raw UDP socket, closed immediately) — the real bind
/// comes moments later from <see cref="Dns.DnsServer"/>, which receives the same address + reuse flag, so the probe's
/// answer is the real bind's answer except for a tiny race window (another process squatting the port in between); a
/// lost race fails the resolver build into the same degrade/log paths as a busy <c>ResolverBindPort</c> does today. Returning
/// a held socket instead would close that window but needs <c>DnsServer</c> to accept an externally bound socket — not
/// worth the plumbing against a single-process race on a one-shot setup path.
/// <para/>
/// Caveats pinned by design, to be proven live (plan verification battery): netsh's interface name is localized — a
/// non-English Windows whose "Loopback Pseudo-Interface 1" is named differently fails every candidate add and throws
/// with netsh's own text (the alias add is a robustness mechanism — Windows routes all of 127/8 to loopback, so binds
/// and delivery work without it); a user manually squatting the 127.0.0.5x range loses observation on it (logged at
/// selection by the caller). The pure parts (candidate list, command lines, already-assigned matching) are testable
/// off-Windows; with <see cref="BindProbeOverride"/> + <see cref="WinDnsOverride.ExecOverride"/> faked, the WHOLE chain
/// runs on any platform without touching a socket below the ephemeral range or a real netsh.</summary>
public static class WinResolverBind
{
    /// <summary>The chain's answer: the loopback address the resolver must bind (DnsServer's <c>bind:</c>), whether the
    /// socket needs <c>SO_REUSEADDR</c> (the probe only predicts the real bind when the same option is applied —
    /// DnsServer's <c>reuseAddress</c>), and whether the address is a marker alias (teardown's netsh delete +
    /// the state file's <c>MarkerIp</c> bookkeeping keys off it; WinDnsOverride.Install derives the same from the
    /// address itself).</summary>
    public sealed record Selection(IPAddress Address, bool IsMarkerAlias, bool ReuseAddress);

    /// <summary>The marker alias candidates, in attempt order: 127.0.0.54..58. Deliberately excludes 127.0.0.53 (Win11
    /// dnscache stub — binding it would self-loop the stub's queries) and 127.0.0.1 (the chain's own steps 1-2).</summary>
    internal static readonly IPAddress[] MarkerCandidates =
    [
        IPAddress.Parse("127.0.0.54"),
        IPAddress.Parse("127.0.0.55"),
        IPAddress.Parse("127.0.0.56"),
        IPAddress.Parse("127.0.0.57"),
        IPAddress.Parse("127.0.0.58"),
    ];

    /// <summary>The loopback interface netsh keys the alias add/delete by. Localized on non-English Windows — see the
    /// class docs' caveat: a name mismatch fails the add, the chain throws with netsh's text, nothing breaks silently.</summary>
    internal const string LoopbackInterfaceName = "Loopback Pseudo-Interface 1";

    private const string NetshExe = "netsh.exe"; // the documented interface-ip tool — same external-tool posture as WinDnsOverride's powershell write, same exec seam

    /// <summary>Test hook: replaces the live UDP bind probe (null in production, where the throwaway socket below
    /// answers). <c>(endpoint, reuseAddress) → could bind</c> — fakes script which chain step wins so CI never binds
    /// :53 and never depends on this machine's port owners. Same posture as WinDnsOverride's seams.</summary>
    internal static Func<IPEndPoint, bool, bool>? BindProbeOverride;

    /// <summary>Pick the loopback address (+ socket option) a redirecting resolver can actually hold
    /// <paramref name="port"/> on — the class docs' chain, in order. Throws with every attempt listed when nothing
    /// works; the caller (Engine) routes that into its existing degrade/log paths. Production calls this on Windows
    /// only (the engine gate); the method itself is OS-neutral so tests drive it anywhere.</summary>
    public static Selection Select(int port = WinDnsOverride.OverridePort)
    {
        var attempts = new List<string>();

        if (Probe(new IPEndPoint(IPAddress.Loopback, port), reuseAddress: false))
        {
            return new Selection(IPAddress.Loopback, IsMarkerAlias: false, ReuseAddress: false); // the normal case: :53 is ours for the taking
        }

        attempts.Add($"127.0.0.1:{port} plain bind (address in use)");

        if (Probe(new IPEndPoint(IPAddress.Loopback, port), reuseAddress: true))
        {
            return new Selection(IPAddress.Loopback, IsMarkerAlias: false, ReuseAddress: true); // the ICS shape: coexist with the wildcard holder, win delivery by specificity
        }

        attempts.Add($"127.0.0.1:{port} SO_REUSEADDR (refused)");

        foreach (var candidate in MarkerCandidates)
        {
            if (!AddMarkerAlias(candidate, out var aliasError))
            {
                attempts.Add($"{candidate}:{port} alias add failed ({aliasError})");
                continue; // no alias, no candidate — the next one may add cleanly
            }

            if (Probe(new IPEndPoint(candidate, port), reuseAddress: false))
            {
                return new Selection(candidate, IsMarkerAlias: true, ReuseAddress: false);
            }

            if (Probe(new IPEndPoint(candidate, port), reuseAddress: true))
            {
                return new Selection(candidate, IsMarkerAlias: true, ReuseAddress: true);
            }

            attempts.Add($"{candidate}:{port} bind (in use even with its own alias)"); // something squats our reserved range — try the next candidate (the added alias stays; the next run's add is idempotent)
        }

        throw new Exception($"loopback port {port} is unavailable to the local resolver — tried: {string.Join("; ", attempts)}");
    }

    /// <summary>The netsh command line that ensures one marker alias exists on the loopback pseudo-interface (host
    /// route implied by the /32 mask). Pinned verbatim by tests — the quoting IS the contract.</summary>
    internal static string AddAliasArgs(string ip) =>
        $"interface ip add address \"{LoopbackInterfaceName}\" {ip} 255.255.255.255";

    /// <summary>The netsh command line that deletes one marker alias (teardown's best-effort remove —
    /// <see cref="RemoveMarker"/>).</summary>
    internal static string DeleteAliasArgs(string ip) =>
        $"interface ip delete address \"{LoopbackInterfaceName}\" {ip}";

    /// <summary>Ensure one candidate's loopback alias exists: netsh add through WinDnsOverride's exec seam (the same
    /// boundary the adapter-DNS write uses — fakes record both, production runs elevated like this process). An
    /// "already assigned" answer is SUCCESS by design (idempotent): a previous run — or a crash — left the alias, and
    /// this run reuses it; the state file's MarkerIp record (not this call) owns the teardown delete, so nothing is
    /// ever scheduled for deletion that this run did not adopt. False + the tool's first output line on a hard failure
    /// (never throws — a candidate that cannot get its alias is skipped, not fatal until the chain exhausts).</summary>
    internal static bool AddMarkerAlias(IPAddress address, out string error)
    {
        WinDnsOverride.ExecResult result;
        try
        {
            result = WinDnsOverride.Exec(NetshExe, AddAliasArgs(address.ToString()));
        }
        catch (Exception ex) { error = ex.Message; return false; } // the exec seam itself failed (tool missing, no rights to spawn) — a skip, not a crash

        if (result.ExitCode == 0 || IsAlreadyAssigned(result.Output))
        {
            error = "";
            return true;
        }

        error = WinDnsOverride.FirstLine(result.Output);
        return false;
    }

    /// <summary>Whether a failed netsh add is the benign "the alias is already there" answer. Matches the English
    /// forms netsh prints for a duplicate object/address plus the Russian-locale form (a known incident-host shape);
    /// an UNMATCHED localized form degrades to "candidate failed, try the next" and finally to the loud chain-exhausted
    /// throw carrying netsh's own text — never a silent wrong answer.</summary>
    internal static bool IsAlreadyAssigned(string output) =>
        output.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||   // "The object already exists." — netsh's duplicate-add answer
        output.Contains("already assigned", StringComparison.OrdinalIgnoreCase) || // the address-conflict phrasing some builds print
        output.Contains("уже существует", StringComparison.OrdinalIgnoreCase);      // the same answer on a Russian-locale Windows (netsh localizes)

    /// <summary>Delete a marker alias (teardown / cleanup-routing of a recorded <c>MarkerIp</c>) — best effort by
    /// contract: never throws, exit code ignored. A failure means the alias is gone already (a reboot clears the
    /// active store) or was never ours to keep; either way nothing points at it once the adapter restore ran.</summary>
    internal static void RemoveMarker(IPAddress address)
    {
        try { WinDnsOverride.Exec(NetshExe, DeleteAliasArgs(address.ToString())); } catch { /* best effort by contract */ }
    }

    /// <summary>One bind attempt: seam-dispatched (production = the throwaway socket below, fakes script the answer).</summary>
    private static bool Probe(IPEndPoint endpoint, bool reuseAddress) => (BindProbeOverride ?? RealProbe)(endpoint, reuseAddress);

    private static bool RealProbe(IPEndPoint endpoint, bool reuseAddress)
    {
        try
        {
            // Mirrors DnsServer's bind exactly: a plain UDP socket (UdpClient's ExclusiveAddressUse default is false —
            // probe-verified), + SO_REUSEADDR before Bind for the chain's reuse steps. Closed immediately; the real bind
            // follows from DnsServer with the same address + option (see the class docs on the race window).
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (reuseAddress)
            {
                probe.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }

            probe.Bind(endpoint);
            return true;
        }
        catch (SocketException) { return false; } // in use / refused / not available — all read as "this step lost, next candidate"
    }
}
