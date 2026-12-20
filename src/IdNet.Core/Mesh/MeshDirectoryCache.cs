using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Core.Mesh;

/// <summary>One directory member as the outage cache remembers it (plan lan-direct #178, spec Approach step 4): just enough
/// to open a NEW peer session from the LAN while the server is unreachable — identity to authenticate the handshake with,
/// the overlay address to route to, a name for the logs, and the LAN endpoint claims that the direct line dials.</summary>
public sealed record CachedPeer(
    [property: JsonPropertyName("NodeIdHex")] string NodeIdHex,
    [property: JsonPropertyName("PubKeyHex")] string PubKeyHex,
    [property: JsonPropertyName("OverlayIp")] string? OverlayIp,
    [property: JsonPropertyName("Hostname")] string? Hostname,
    [property: JsonPropertyName("LanAddresses")] string[]? LanAddresses);

/// <summary>The persisted directory: own assignment (the TUN keeps its address across an outage) plus the members (plan
/// lan-direct #178). Written atomically (tmp + rename) with owner-only mode after every directory change to
/// <c>&lt;config dir&gt;/mesh-cache.json</c>; a cache is a hint, never authority:
/// the next successful registration replaces it wholesale.</summary>
public sealed record CachedDirectory(
    [property: JsonPropertyName("OverlayIp")] string? OverlayIp,
    [property: JsonPropertyName("Subnet")] string? Subnet,
    [property: JsonPropertyName("Peers")] CachedPeer[] Peers);

internal static class MeshDirectoryCache
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // Completed writes per full path — the write-count seam the outage-cache tests observe (spec #321 item 9). One entry
    // per cache path a process ever saves to (production: exactly one), so it stays bounded.
    private static readonly ConcurrentDictionary<string, int> Writes = new(StringComparer.Ordinal);

    /// <summary>How many times <see cref="Save"/> has completed a write to <paramref name="path"/> in this process.</summary>
    internal static int WriteCount(string path) => Writes.TryGetValue(Path.GetFullPath(path), out var n) ? n : 0;

    /// <summary>Load the cache — missing, corrupt, or unreadable returns null: an outage cache must never keep a node from
    /// starting (the real directory re-arrives with the next registration anyway).</summary>
    public static CachedDirectory? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<CachedDirectory>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Persist atomically: a reader (this or a future process) never sees a half-written file, and the file holds
    /// network topology claims, so it gets owner-only 0600 — same convention as every other client secret-adjacent store.</summary>
    public static void Save(string path, CachedDirectory directory)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null)
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(directory, Json));
        if (!OperatingSystem.IsWindows()) // modes do not exist on Windows — the guard both skips the call there (CA1416) and keeps the best-effort catch for POSIX only, same posture as ServiceFiles.TightenSecretMode
        {
            try
            {
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // best effort — a POSIX filesystem may refuse the mode; the write still lands
            }
        }

        File.Move(tmp, path, overwrite: true); // rename is atomic on POSIX
        Writes.AddOrUpdate(Path.GetFullPath(path), 1, (_, n) => n + 1);
    }
}

/// <summary>Sliding-minute token bucket for answering handshakes that arrived on the raw LAN line during an outage
/// (plan lan-direct #178): a fixed budget per source and globally, so a same-subnet attacker cannot flood the
/// responder with handshakes; a denied frame is dropped silently, exactly like every other unsolicited direct frame.</summary>
internal sealed class LanHandshakeBudget(int perSourcePerMinute, int globalPerMinute)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTime>> _sources = new();
    private readonly Queue<DateTime> _global = new();
    private const int MaxTrackedSources = 64; // the per-source map is bounded: a churn of sources clears the whole map rather than growing it

    /// <summary>One permit for <paramref name="source"/> at <paramref name="now"/>, or false — both windows must have room.</summary>
    public bool TryAllow(string source, DateTime now)
    {
        lock (_gate)
        {
            Trim(_global, now);
            if (_global.Count >= globalPerMinute)
            {
                return false;
            }

            if (!_sources.TryGetValue(source, out var q))
            {
                if (_sources.Count >= MaxTrackedSources)
                {
                    _sources.Clear(); // burst of distinct sources: forget old windows, stay bounded
                }

                q = _sources[source] = new Queue<DateTime>();
            }

            Trim(q, now);
            if (q.Count >= perSourcePerMinute)
            {
                return false;
            }

            q.Enqueue(now);
            _global.Enqueue(now);
            return true;
        }
    }

    private static void Trim(Queue<DateTime> q, DateTime now)
    {
        while (q.TryPeek(out var t) && now - t >= TimeSpan.FromMinutes(1))
        {
            q.Dequeue();
        }
    }
}
