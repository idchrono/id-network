using IdNet.Core.Net;

namespace IdNet.Client.Platform;

/// <summary>The leak-guard seam (plan leak-guard-desktop): an OS-persistent block on the host's INTERNET egress while this
/// machine's internet traffic is supposed to ride the tunnel — so a dropped session, an exhausted reconnect budget, a crash
/// or a restart never hands the host a plain physical default route again. Only the OUTBOUND direction is filtered; INPUT
/// is never touched, which is what keeps the machine reachable FROM the LAN (and every reply to a LAN host is LAN-destination
/// egress, allowed). Internet returns only when the guard is removed — an explicit Disconnect; a crash or reboot never does.</summary>
/// <remarks><para>Armed the moment a qualifying connect is requested (full tunnel + tunnel target — the
/// "this device" target never guards) and re-converged on every session start (the tunnel-interface exemption and the
/// server-address set follow the live session); removed only by user intent. A platform without an implementation simply
/// has no leak guard — hosts resolve the seam via <c>platform is ILeakGuard</c> and skip silently (Android implements it
/// with its own mechanic — the block is a blocking VpnService interface, the live session's or a black-hole stub, plan
/// android-leak-guard).</para>
/// <para>Every method is idempotent and converge-style: <see cref="Install"/> over a crashed run's leftovers rewrites them
/// into exactly the intended state (the OS state outlives this process BY DESIGN — the guard is installed with OS-native
/// persistence: an iptables chain, a pf config block, persistent firewall rules), and <see cref="Remove"/> is best-effort,
/// never throwing (a half-removed guard is retried by <c>cleanup-routing</c>, and the doctor reports what it sees).</para></remarks>
public interface ILeakGuard
{
    /// <summary>Install the egress block + allow-list from <paramref name="policy"/> (idempotent: Linux rotates the two
    /// guard chains atomically — the candidate is filled off-jump, then the OUTPUT jump swaps over to it (#246); the other
    /// platforms' strip-and-rewrite converges over stale or crashed state). Throws with an actionable message when the
    /// guard could NOT be installed — the caller logs and decides; a failed install must never fake the armed state.
    /// Linux's per-family install makes one failure shape its own exception (#449): <see cref="PartialGuardInstallException"/>
    /// means the IPv4 half was published and the IPv6 half failed — part of the block STANDS, so the caller keeps the arm
    /// (the session's refresh retries the rest) and reports the error, never the quiet "not armed" reading.</summary>
    void Install(GuardPolicy policy);

    /// <summary>Re-converge the installed guard onto a changed policy — the live session's tunnel interface materialized
    /// (its name is only known once it exists), the server IPs re-resolved, the LAN set moved. Default: same converge
    /// path as <see cref="Install"/> (platforms whose install is a pure rewrite never need more).</summary>
    void Refresh(GuardPolicy policy) => Install(policy);

    /// <summary>Remove the guard and restore plain host egress (explicit user intent, or the drain path of
    /// <c>cleanup-routing</c>). Best-effort, never throws; removing an absent guard is the expected case. Spec #349:
    /// the return is the VERIFIED result — <c>true</c> when the block is gone for sure (removed and read back from the
    /// kernel, or the platform has nothing to verify); <c>false</c> when the OS MAY STILL HOLD the block because the
    /// removal could not be verified — a caller must never read that as restoration.</summary>
    bool Remove();

    /// <summary>Cheap read of the installed-ness the lifecycle mirrors into <c>/api/state</c> (the OS-state probe the
    /// doctor's read-only check refines into a full verdict). Must not mutate anything.</summary>
    bool GuardInstalled { get; }
}
