using System.Net;
using System.Text.Json;
using IdNet.Client.Platform;

namespace IdNet.Client.Tunnel;

/// <summary>The one owner of every DoH-provider route a client session installs (plan client-dns-modes, decisions 5 and 7):
/// <list type="bullet">
/// <item><b>direct-doh</b> on platforms without a per-socket escape (macOS, Windows — no SO_MARK): a host route per pinned
/// provider IP out the physical interface, in either base — the /1 split would otherwise carry the DoH sockets into the TUN.
/// Linux needs none (the socket mark escapes), so the engine never creates this helper there for direct-doh.</item>
/// <item><b>tunnel-doh</b> in LOCAL-default (all platforms): an into-tunnel route per pinned IP — there is no catch-all, so
/// the DoH sockets would otherwise leave directly. In TUN-default nothing is needed (the catch-all / split carries them),
/// so the set follows the base live through <see cref="SetLocalDefault"/>.</item>
/// </list>
/// The pinned IPs are reported to <see cref="LocalExitRouter"/> as an exclusion set (<see cref="Owns"/>) for the whole session
/// — independent of the base — so the two owners never add or remove the same route. Applied sets are mirrored to a state
/// file that <c>cleanup-routing</c> reads after a killed run. Failed adds stay out of "applied" and are retried on the next
/// <see cref="Apply"/> (re-pin, base switch).</summary>
public sealed class DohProviderRoutes : IDisposable
{
    /// <summary>The crash-recovery mirror's file name, next to local-exit-routes.json (one session at a time).</summary>
    public const string StateFileName = "doh-provider-routes.json";

    private readonly IClientPlatform _platform;
    private readonly bool _direct; // true = direct-doh host routes; false = tunnel-doh into-tunnel routes (LOCAL-default only)
    private readonly string _statePath;
    private readonly Action<string> _diag;

    private readonly object _gate = new();
    private volatile HashSet<IPAddress> _pins = [];    // read lock-free by Owns (LocalExitRouter's apply thread)
    private bool _localDefault;
    private HashSet<IPAddress> _applied = [];
    private bool _disposed;

    /// <param name="direct">True for direct-doh (host routes out the physical NIC), false for tunnel-doh (into-tunnel routes in LOCAL-default).</param>
    /// <param name="localDefault">The session's base at creation (LocalExitRouter's initial mode).</param>
    public DohProviderRoutes(IClientPlatform platform, bool direct, bool localDefault, string statePath, Action<string> diag)
    {
        _platform = platform;
        _direct = direct;
        _localDefault = localDefault;
        _statePath = statePath;
        _diag = diag;
    }

    /// <summary>Which kind of route this owner installs (for logs/status).</summary>
    public bool IsDirect => _direct;

    /// <summary>True when <paramref name="ip"/> is a pinned provider address — LocalExitRouter's exclusion predicate.</summary>
    public bool Owns(IPAddress ip) => _pins.Contains(ip);

    /// <summary>What is installed right now (tests, status).</summary>
    public IReadOnlyList<IPAddress> Applied { get { lock (_gate) { return [.. _applied]; } } }

    /// <summary>Replace the pinned set and remove routes for addresses no longer pinned — but do NOT add the new ones yet:
    /// the caller first lets LocalExitRouter drop any route of its own for the newly excluded IPs, then calls <see cref="Apply"/>.</summary>
    public void SetPins(IReadOnlyList<IPAddress> pins)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pins = [.. pins];
            foreach (var ip in _applied.Except(Wanted()).ToList()) { Remove(ip); _applied.Remove(ip); }
            SaveState();
        }
    }

    /// <summary>The session's base flipped (LocalExitRouter.ModeChanged): tunnel-doh routes follow it.</summary>
    public void SetLocalDefault(bool localDefault)
    {
        lock (_gate) { _localDefault = localDefault; }
        Apply();
    }

    /// <summary>Converge the kernel on the wanted set: remove what is no longer wanted, add (or retry) the rest.</summary>
    public void Apply()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var want = Wanted();
            foreach (var ip in _applied.Except(want).ToList()) { Remove(ip); _applied.Remove(ip); }
            foreach (var ip in want.Except(_applied).ToList())
            {
                try
                {
                    if (_direct)
                    {
                        _platform.AddDirectRoute(ip);
                    }
                    else
                    {
                        _platform.AddTunnelRoute(ip);
                    }
                    _applied.Add(ip);
                }
                catch (Exception e) { _diag($"could not install a {(_direct ? "direct" : "tunnel")} route for the DoH provider {ip}: {e.Message} — retried on the next re-pin or routing-mode change"); }
            }

            SaveState();
        }
    }

    private HashSet<IPAddress> Wanted() => _direct || _localDefault ? [.. _pins] : []; // caller holds _gate

    private void Remove(IPAddress ip)
    {
        try
        {
            if (_direct)
            {
                _platform.RemoveDirectRoute(ip);
            }
            else
            {
                _platform.RemoveTunnelRoute(ip);
            }
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>Session end: remove everything installed (best effort) and delete the state file.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var ip in _applied)
            {
                Remove(ip);
            }

            _applied = [];
            _pins = [];
        }
        DeleteStateFile(_statePath);
    }

    private sealed record State(IReadOnlyList<string> Direct, IReadOnlyList<string> Tunnel); // the LocalExitRouter shape — strings for a stable on-disk form

    private void SaveState() // caller holds _gate
    {
        try
        {
            if (_applied.Count == 0) { DeleteStateFile(_statePath); return; } // nothing for crash recovery to remove
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var ips = _applied.Select(ip => ip.ToString()).ToList();
            var tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_direct ? new State(ips, []) : new State([], ips)));
            File.Move(tmp, _statePath, overwrite: true); // atomic temp+rename like the other stores
        }
        catch (Exception e) { _diag($"could not persist the DoH provider route state: {e.Message}"); } // degrades only crash recovery
    }

    /// <summary>Crash recovery for <c>cleanup-routing</c>: remove whatever provider routes a killed run left behind, per the
    /// state file. Never throws.</summary>
    public static void CleanupLeftovers(IClientPlatform platform, string? statePath = null)
    {
        var path = statePath ?? ConfigPaths.File(StateFileName);
        try
        {
            if (File.Exists(path))
            {
                State? loaded;
                try { loaded = JsonSerializer.Deserialize<State>(File.ReadAllText(path)); } catch { loaded = null; } // corrupt → nothing to clean; deleted below
                foreach (var s in loaded?.Direct ?? [])
                {
                    if (IPAddress.TryParse(s, out var ip))
                    {
                        try { platform.RemoveDirectRoute(ip); } catch { /* best effort */ }
                    }
                }

                foreach (var s in loaded?.Tunnel ?? [])
                {
                    if (IPAddress.TryParse(s, out var ip))
                    {
                        try { platform.RemoveTunnelRoute(ip); } catch { /* best effort */ }
                    }
                }
            }
        }
        catch { /* crash recovery must never throw */ }
        DeleteStateFile(path);
    }

    private static void DeleteStateFile(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }
}
