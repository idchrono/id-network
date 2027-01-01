using System.Net;
using System.Text.Json;
using IdNet.Client.Platform;

namespace IdNet.Client.Tunnel;

/// <summary>The one owner of every DoH-provider route a client session installs (plan client-dns-modes, decision 7):
/// <b>dns-forwarding</b> on platforms without a per-socket escape (macOS, Windows — no SO_MARK): a host route per pinned
/// provider IP out the physical interface — the /1 split would otherwise carry the DoH sockets into the TUN.
/// Plan dns-doh-failover-cache: pins arrive as ordered <b>per-provider groups</b> (one session with N providers) while
/// <see cref="Owns"/>/<see cref="Applied"/> stay the flat union — the leak guard exempts exactly this set.
/// Linux needs none (the socket mark escapes), so the engine never creates this helper there.
/// The pinned IPs are reported to <see cref="LocalExitRouter"/> as an exclusion set (<see cref="Owns"/>) for the whole
/// session, so the two owners never add or remove the same route. Applied sets are mirrored to a state
/// file that <c>cleanup-routing</c> reads after a killed run. Failed adds stay out of "applied" and are retried on the next
/// <see cref="Apply"/> (re-pin).</summary>
public sealed class DohProviderRoutes : IDisposable
{
    /// <summary>The crash-recovery mirror's file name, next to local-exit-routes.json (one session at a time).</summary>
    public const string StateFileName = "doh-provider-routes.json";

    private readonly IClientPlatform _platform;
    private readonly string _statePath;
    private readonly Action<string> _diag;
    private readonly RouteInstallDispatcher _installs; // #645: the dedicated route-install thread — the blocking platform adds never ride the re-pin (pool) thread

    private readonly object _gate = new();
    private volatile HashSet<IPAddress> _pins = [];    // read lock-free by Owns (LocalExitRouter's apply thread)
    private HashSet<IPAddress> _applied = [];
    private IReadOnlyList<(string Url, IReadOnlyList<IPAddress> Pins)> _providers = []; // per-provider shape — the state file's form
    private bool _disposed;

    public DohProviderRoutes(IClientPlatform platform, string statePath, Action<string> diag)
    {
        _platform = platform;
        _statePath = statePath;
        _diag = diag;
        _installs = new RouteInstallDispatcher("idnet-doh-provider-routes", TimeSpan.FromMilliseconds(RouteInstallDispatcher.DefaultCoalesceMilliseconds),
            e => _diag($"a route-install pass failed: {e.Message}"));
    }

    /// <summary>True when <paramref name="ip"/> is a pinned provider address — LocalExitRouter's exclusion predicate.</summary>
    public bool Owns(IPAddress ip) => _pins.Contains(ip);

    /// <summary>What is installed right now (tests, status).</summary>
    public IReadOnlyList<IPAddress> Applied { get { lock (_gate) { return [.. _applied]; } } }

    /// <summary>Replace the per-provider pin groups (plan dns-doh-failover-cache) and remove routes for addresses no
    /// longer pinned by ANY provider — but do NOT add the new ones yet: the caller first lets LocalExitRouter drop any
    /// route of its own for the newly excluded IPs, then calls <see cref="Apply"/>. #645: runs on this owner's
    /// dedicated route-install thread; this call waits for it (the re-pin's ordering — routes before the pinned
    /// client — rides on that).</summary>
    public void SetPins(IReadOnlyList<(string Url, IReadOnlyList<IPAddress> Pins)> providers)
        => _installs.Run(() => SetPinsLocked(providers));

    private void SetPinsLocked(IReadOnlyList<(string Url, IReadOnlyList<IPAddress> Pins)> providers)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _providers = providers;
            _pins = [.. providers.SelectMany(g => g.Pins)];
            foreach (var ip in _applied.Except(_pins).ToList()) { Remove(ip); _applied.Remove(ip); }
            SaveState();
        }
    }

    /// <summary>Converge the kernel on the wanted set: remove what is no longer wanted, add (or retry) the rest.
    /// #645: runs on the dedicated route-install thread; this call waits for it.</summary>
    public void Apply() => _installs.Run(ApplyConverge);

    private void ApplyConverge()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var ip in _applied.Except(_pins).ToList()) { Remove(ip); _applied.Remove(ip); }
            foreach (var ip in _pins.Except(_applied).ToList())
            {
                try
                {
                    _platform.AddDirectRoute(ip);
                    _applied.Add(ip);
                }
                catch (Exception e) { _diag($"could not install a direct route for the DoH provider {ip}: {e.Message} — retried on the next re-pin"); }
            }

            SaveState();
        }
    }

    private void Remove(IPAddress ip)
    {
        try
        {
            _platform.RemoveDirectRoute(ip);
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>Session end: remove everything installed (best effort) and delete the state file.</summary>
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
            _pins = [];
        }
        DeleteStateFile(_statePath);
    }

    private sealed record ProviderState(string Url, IReadOnlyList<string> Direct);
    private sealed record State(IReadOnlyList<ProviderState> Providers); // strings for a stable on-disk form; per-provider attribution (plan dns-doh-failover-cache) — the pre-multi-provider {"Direct":[…]} shape is NOT migrated (#5), cleanup still removes it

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

            var shape = new State([.. _providers.Select(g => new ProviderState(g.Url, [.. g.Pins.Select(ip => ip.ToString())]))]);
            var tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(shape));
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
                var ips = new List<IPAddress>();
                try
                {
                    // Both shapes are REMOVED, never migrated (#5): the current per-provider one and the old flat
                    // {"Direct":[…]} one a pre-#131 run may have left behind — nothing stranded either way.
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var lists = new List<JsonElement>();
                    if (doc.RootElement.TryGetProperty("Providers", out var providers) && providers.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var provider in providers.EnumerateArray())
                        {
                            if (provider.TryGetProperty("Direct", out var direct) && direct.ValueKind == JsonValueKind.Array)
                            {
                                lists.Add(direct);
                            }
                        }
                    }
                    else if (doc.RootElement.TryGetProperty("Direct", out var legacy) && legacy.ValueKind == JsonValueKind.Array)
                    {
                        lists.Add(legacy);
                    }

                    foreach (var list in lists)
                    {
                        foreach (var entry in list.EnumerateArray())
                        {
                            if (entry.ValueKind == JsonValueKind.String && IPAddress.TryParse(entry.GetString(), out var ip))
                            {
                                ips.Add(ip);
                            }
                        }
                    }
                }
                catch { } // corrupt/foreign → nothing to clean; deleted below

                foreach (var ip in ips)
                {
                    try { platform.RemoveDirectRoute(ip); } catch { /* best effort */ }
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
