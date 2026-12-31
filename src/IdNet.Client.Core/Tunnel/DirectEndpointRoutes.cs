using System.Net;
using System.Text.Json;
using IdNet.Client.Platform;

namespace IdNet.Client.Tunnel;

/// <summary>The one owner of the /32 escape routes the LAN direct path needs (plan lan-direct #178, spec Approach step 5):
/// on platforms without a per-socket escape (macOS, Windows — no SO_MARK) the full tunnel's default would otherwise
/// carry direct frames INTO the TUN, so every ACTIVE direct endpoint (a peer's on-link LAN candidate / pin) gets a host
/// route out the physical gateway — the same shape as the server escape route, built by the existing per-destination
/// platform seam (<see cref="IClientPlatform.AddDirectRoute"/>). Linux and Android never route this owner anywhere:
/// there the marked/protected socket already escapes (the adds fail with the platform's own reason and only diag).
/// Applied routes are mirrored to a state file so <c>cleanup-routing</c> removes what a killed run left behind.
/// A peer's set replaces that peer's old routes atomically; teardown removes everything.</summary>
public sealed class DirectEndpointRoutes : IDisposable
{
    /// <summary>The crash-recovery mirror's file name, next to routing.json (one session at a time).</summary>
    public const string StateFileName = "mesh-direct-routes.json";

    private readonly IClientPlatform _platform;
    private readonly string _statePath;
    private readonly Action<string> _diag;
    private readonly RouteInstallDispatcher _installs; // #645: the dedicated route-install thread — the blocking platform adds never ride the reporting (pool) thread

    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<IPAddress>> _byPeer = new(); // attribution: WHICH peer asked for each route
    private HashSet<IPAddress> _applied = [];
    private bool _disposed;

    public DirectEndpointRoutes(IClientPlatform platform, string statePath, Action<string> diag)
    {
        _platform = platform;
        _statePath = statePath;
        _diag = diag;
        _installs = new RouteInstallDispatcher("idnet-lan-direct-routes", TimeSpan.FromMilliseconds(RouteInstallDispatcher.DefaultCoalesceMilliseconds),
            e => _diag($"a route-install pass failed: {e.Message}"));
    }

    /// <summary>What is installed right now (tests, status).</summary>
    public IReadOnlyList<IPAddress> Applied { get { lock (_gate) { return [.. _applied]; } } }

    /// <summary>The node reports one peer's ACTIVE direct endpoints (on-link candidates / pin) — an empty list means the
    /// peer is gone or moved off-link. Idempotent: an unchanged set touches nothing; a changed one converges the union.
    /// #645: the convergence runs on this owner's dedicated route-install thread and this call waits for it — the
    /// blocking platform adds never occupy the reporting thread.</summary>
    public void SetEndpoints(string nodeIdHex, IReadOnlyList<IPAddress> endpoints)
        => _installs.Run(() => SetEndpointsLocked(nodeIdHex, endpoints));

    private void SetEndpointsLocked(string nodeIdHex, IReadOnlyList<IPAddress> endpoints)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var wanted = new HashSet<IPAddress>(endpoints);
            if (_byPeer.TryGetValue(nodeIdHex, out var known) && known.SetEquals(wanted))
            {
                return; // the directory said the same thing it said last time
            }

            if (wanted.Count == 0)
            {
                _byPeer.Remove(nodeIdHex);
            }
            else
            {
                _byPeer[nodeIdHex] = wanted;
            }

            Converge();
        }
    }

    /// <summary>Retry the pending adds (route setup may have completed after a first report arrived too early).
    /// #645: runs on the dedicated route-install thread; this call waits for it.</summary>
    public void Apply() => _installs.Run(ApplyConverge);

    private void ApplyConverge()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                Converge();
            }
        }
    }

    private void Converge() // caller holds _gate
    {
        var wanted = new HashSet<IPAddress>(_byPeer.Values.SelectMany(s => s));
        foreach (var ip in _applied.Except(wanted).ToList())
        {
            Remove(ip);
            _applied.Remove(ip);
        }

        foreach (var ip in wanted.Except(_applied))
        {
            try
            {
                _platform.AddDirectRoute(ip);
                _applied.Add(ip);
            }
            catch (Exception e)
            {
                _diag($"could not install a direct route for the LAN endpoint {ip}: {e.Message} — retried on the next endpoint change"
                    + " (a platform without per-destination routes simply never carries direct frames in its tunnel)");
            }
        }

        SaveState();
    }

    private void Remove(IPAddress ip)
    {
        try
        {
            _platform.RemoveDirectRoute(ip);
        }
        catch
        {
            // best effort by contract — cleanup-routing covers a failure
        }
    }

    private sealed record PeerRoutes(string NodeIdHex, IReadOnlyList<string> Direct);
    private sealed record State(IReadOnlyList<PeerRoutes> Peers); // strings for a stable on-disk form

    private void SaveState() // caller holds _gate
    {
        try
        {
            if (_applied.Count == 0)
            {
                DeleteStateFile(_statePath); // nothing for crash recovery to remove
                return;
            }

            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var shape = new State([.. _byPeer.Select(kv => new PeerRoutes(kv.Key, [.. kv.Value.Select(ip => ip.ToString())]))]);
            var tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(shape));
            File.Move(tmp, _statePath, overwrite: true); // atomic temp+rename like the other stores
        }
        catch (Exception e)
        {
            _diag($"could not persist the LAN direct route state: {e.Message}"); // degrades only crash recovery
        }
    }

    /// <summary>Crash recovery for <c>cleanup-routing</c>: remove whatever direct-endpoint routes a killed run left
    /// behind, per the state file. Never throws.</summary>
    public static void CleanupLeftovers(IClientPlatform platform, string? statePath = null)
    {
        var path = statePath ?? ConfigPaths.File(StateFileName);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            foreach (var peer in LoadPeers(path))
            {
                foreach (var entry in peer.Direct)
                {
                    if (IPAddress.TryParse(entry, out var ip))
                    {
                        try { platform.RemoveDirectRoute(ip); } catch { /* best effort — one bad row must not stop the sweep */ }
                    }
                }
            }
        }
        catch { /* the state file is a hint; a corrupt one just means nothing to remove */ }

        DeleteStateFile(path);
    }

    private static IEnumerable<PeerRoutes> LoadPeers(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<State>(File.ReadAllText(path))?.Peers ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void DeleteStateFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // already gone / unwritable — recovery just finds it again next time
        }
    }

    /// <summary>Session end: remove every route this owner installed (best effort) and drop the state file.</summary>
    public void Dispose()
    {
        _installs.Stop(); // #645: the dedicated install thread ends after the queue drains — before the teardown below, so an in-flight pass finishes and no later pass re-adds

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
            _byPeer.Clear();
        }

        DeleteStateFile(_statePath);
    }
}
