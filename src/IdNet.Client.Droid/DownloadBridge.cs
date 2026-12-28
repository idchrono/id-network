namespace IdNet.Client.Droid;

/// <summary>Pure (Android-free) half of the Android blob-download bridge — issue #99 task 05. The WebView drops the SPA's
/// `blob:` downloads, so the web side (task 01's transport) hands bytes as intercepted GETs
/// <c>/__idnet/dl-open|dl-chunk|dl-commit|dl-abort</c> — payloads ride the query string base64-chunked because request
/// bodies are unreliable on this WebView build (ApiDispatcher header, task-04 gotcha 3). This file is the session store
/// behind those routes and deliberately stays free of any Android type so it compiles into the host test project too
/// (tests/IdNet.Client.Droid.Tests links this file — the <see cref="ApkUpdate"/> pattern): one source of truth compiled for both
/// targets, real use cases (open/append/commit/abort with realistic chunk sequences) running on the host test runner.
/// The HTTP half — query parsing off the plan-#2 V3 RequestSnapshot, base64 decode, 200/400 JSON answers — lives in
/// <c>ApiDispatcher.Download</c>; the bytes land here already decoded.</summary>
public static class DownloadBridge
{
    // Contract constants (canonical text in the #99 task file — task 01's JS side ships against the same values).
    public const long DefaultMaxTotalBytes = 256L * 1024 * 1024;  // total size cap: over-cap → 400 and discard the session
    public const long MaxChunkBytes = 49152;                      // chunk definition: ≤ 48 KiB raw (≤ 64 KiB base64) — a sender-side rule; a longer chunk is harmless here, the total cap is what guards memory
    public const int MaxNameLength = 200;                         // sanitized name cap
    public const string DefaultFileName = "idnet-download";       // fallback when the page sends no usable name
    public const string DefaultMime = "application/octet-stream"; // empty/absent mime

    /// <summary>Injectable so tests drive over-cap rejection with a small synthetic cap — production keeps 256 MiB.
    /// Written only between runs (no session in flight), read under <see cref="_gate"/>.</summary>
    internal static long MaxTotalBytes = DefaultMaxTotalBytes;

    /// <summary>Idle time after which <see cref="Open"/> drops a session. Injectable like the cap (a negative value makes
    /// every live session stale — how the collection test drives it); production default is 5 minutes.</summary>
    internal static TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>Log seam: an Android-free file cannot call Logcat, so ApiDispatcher wires this to its own
    /// <c>Log</c> at static-init. Tests capture lines here to assert the loss/drop logs.</summary>
    internal static Action<string>? Logger;

    /// <summary>The save seam: (name, mime, bytes) — MainActivity's SAF save dialog (task 06) sets this once per process.
    /// When null, a successful commit logs <c>! download: no save handler wired</c> and drops the bytes: the intercepted
    /// request already answered 200 and Chromium cannot be failed after that, so the log names the loss.</summary>
    internal static Func<string, string, byte[], Task>? CommitHook;

    private static readonly Dictionary<int, Session> _sessions = new();
    private static readonly object _gate = new();

    /// <summary>One in-flight download: the sanitized save identity, the received chunks in seq order (chunk k is always
    /// at index k — <see cref="Append"/> admits strictly increasing 0,1,2…), the running size and the last activity
    /// stamp that staleness collection reads. Mutated only under <see cref="_gate"/>.</summary>
    internal sealed record Session(string Name, string Mime)
    {
        internal readonly List<byte[]> Chunks = new();
        internal long Size;
        internal DateTime TouchedUtc = DateTime.UtcNow;
    }

    /// <summary>GET <c>/__idnet/dl-open?id&amp;name&amp;mime</c> — start a page-local session. Null = accepted (the route
    /// answers 200); a message = rejected (400). Re-opening a live id replaces that session: page-local ids only collide
    /// after a dl-abort the page never sent, and a fresh buffer beats a poisoned stale one. Every open first collects
    /// sessions idle past <see cref="StaleAfter"/> — an abandoned page must not pin a 256 MiB buffer until process death,
    /// and Open is the one route a page that moved on still produces.</summary>
    public static string? Open(int id, string? name, string? mime)
    {
        var session = new Session(SanitizeName(name), string.IsNullOrWhiteSpace(mime) ? DefaultMime : mime);
        lock (_gate)
        {
            CollectStaleLocked();
            if (_sessions.TryGetValue(id, out var live))
            {
                Log($"~ download: id {id} re-opened — replacing the live session ({live.Size} B received)");
                _sessions.Remove(id);
            }
            _sessions[id] = session;
        }
        return null;
    }

    /// <summary>GET <c>/__idnet/dl-chunk?id&amp;seq&amp;b64</c> — append one decoded chunk (base64 already decoded by the
    /// route). Null = accepted; a message = the 400 reason: unknown id, seq out of order (must equal the received count)
    /// or over cap — an oversized download is garbage, so the whole session is discarded rather than half-applied.</summary>
    public static string? Append(int id, int seq, byte[] bytes)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var s))
            {
                Log($"~ download: chunk for unknown session {id}");
                return $"unknown download session {id}";
            }
            if (seq != s.Chunks.Count)
            {
                Log($"~ download: chunk out of order for session {id}: expected {s.Chunks.Count}, got {seq}");
                return $"chunk out of order for session {id}: expected {s.Chunks.Count}, got {seq}";
            }
            if (bytes.Length > MaxTotalBytes - s.Size)
            {
                _sessions.Remove(id);
                Log($"~ download: session {id} passed the {MaxTotalBytes} B cap at {s.Size} B — discarded");
                return $"download exceeds the {MaxTotalBytes} B cap — session discarded";
            }
            s.Chunks.Add(bytes);
            s.Size += bytes.Length;
            s.TouchedUtc = DateTime.UtcNow;
            return null;
        }
    }

    /// <summary>GET <c>/__idnet/dl-commit?id&amp;seq</c> — finish: seq must equal the total chunk count received. True =
    /// accepted (the session is consumed and the bytes handed to <see cref="CommitHook"/> fire-and-forget — the WebView
    /// interceptor thread must not block on a save dialog the user may take a minute over); false = the 400 reason
    /// (unknown id or count mismatch). A failed commit leaves the session alone so the page can retry or abort.</summary>
    public static bool Commit(int id, int seq)
    {
        string name, mime;
        byte[] bytes;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var s))
            {
                Log($"~ download: commit for unknown session {id}");
                return false;
            }
            if (seq != s.Chunks.Count)
            {
                Log($"~ download: commit for session {id} claims {seq} chunks, {s.Chunks.Count} received");
                return false;
            }
            _sessions.Remove(id); // consumed: late chunks or a second commit hit the unknown-id path
            name = s.Name;
            mime = s.Mime;
            bytes = new byte[s.Size];
            for (int at = 0, i = 0; i < s.Chunks.Count; i++)
            {
                Buffer.BlockCopy(s.Chunks[i], 0, bytes, at, s.Chunks[i].Length);
                at += s.Chunks[i].Length;
            }
        }

        var hook = CommitHook;
        if (hook is null)
        {
            Log($"! download: no save handler wired — dropping {name} ({bytes.Length} B)");
            return true; // the route already decided 200 — Chromium cannot be failed after that; the log names the loss
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await hook(name, mime, bytes).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log($"!! download: saving {name} failed — {e.GetType().Name}: {e.Message}");
            }
        });
        return true;
    }

    /// <summary>GET <c>/__idnet/dl-abort?id</c> — discard the session. Idempotent: an unknown id is not an error, the
    /// contract answers 200 unconditionally.</summary>
    public static void Abort(int id)
    {
        lock (_gate)
        {
            if (_sessions.Remove(id))
            {
                Log($"~ download: session {id} aborted by the page");
            }
        }
    }

    /// <summary>Test seam — clears every session and restores the injectable knobs (cap, stale window, log, hook) to
    /// production values. Only ever called where no download is in flight (the host test runner).</summary>
    internal static void ResetAll()
    {
        lock (_gate)
        {
            _sessions.Clear();
        }
        MaxTotalBytes = DefaultMaxTotalBytes;
        StaleAfter = TimeSpan.FromMinutes(5);
        Logger = null;
        CommitHook = null;
    }

    /// <summary>Contract sanitize — strip path separators and control chars, trim, cap 200, default "idnet-download":
    /// a page-supplied name must never escape a single path element on its way to the save dialog.</summary>
    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DefaultFileName;
        }
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (!char.IsControl(c) && c != '/' && c != '\\')
            {
                sb.Append(c);
            }
        }
        var clean = sb.ToString().Trim();
        if (clean.Length == 0)
        {
            return DefaultFileName;
        }
        return clean.Length <= MaxNameLength ? clean : clean[..MaxNameLength];
    }

    /// <summary>Drops sessions with no open/append/commit activity for <see cref="StaleAfter"/> — the abandoned-page
    /// guard. Runs on each Open (see its comment); caller holds <see cref="_gate"/>.</summary>
    private static void CollectStaleLocked()
    {
        var cutoff = DateTime.UtcNow - StaleAfter;
        List<int>? dead = null;
        foreach (var (id, s) in _sessions)
        {
            if (s.TouchedUtc <= cutoff)
            {
                (dead ??= new List<int>()).Add(id);
            }
        }
        if (dead is null)
        {
            return;
        }
        foreach (var id in dead)
        {
            var s = _sessions[id];
            _sessions.Remove(id);
            Log($"~ download: dropped stale session {id} ({s.Chunks.Count} chunks, {s.Size} B idle)");
        }
    }

    private static void Log(string message) => Logger?.Invoke(message);
}
