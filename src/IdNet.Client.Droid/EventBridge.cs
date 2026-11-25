// The live-event transport of the native shell (plan android-web-ui-parity task 08, promoted from the task-04 spike).
// Task-04's on-device A/B verdict: Chromium 155 delivers an intercepted WebResourceResponse body only when the stream
// CLOSES — a text/event-stream InputStream never reaches the page incrementally. So events ride the JS bridge instead:
//   page → native: GET /__idnet/es-open?id=N (+url) and /__idnet/es-close?id=N through request interception;
//   native → page: window.__idnetEsDeliver(id, name, data) evaluated on the UI thread per frame.
// The SPA-side half lives in Web/ui/src/transport.ts (BridgeEventStream): "__open"/"__closed" pseudo-frames map to
// open/error there, with the shim's 3 s auto-reconnect mirroring Chromium's SSE retry cadence. Frames come from the
// SAME EventStreams sources the desktop Kestrel endpoint subscribes to — byte-identical payloads, different last hop.
// Session-lifetime contract (plan #2 V3, session-GC half): sessions cannot be orphaned. Every wind-down goes through
// CloseSession — identity-guarded deregistration + cancel — so a failed delivery kills its OWN session instead of
// keep-pumping into a dead view, and MainActivity.OnDestroy's CloseAll(owner) deterministically drains one dying
// shell's registrations before it returns. Wire protocol and (WebView,int) keying are unchanged by all of this.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Android.Webkit;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Droid;

internal static class EventBridge
{
    /// <summary>One live stream: its page's view, that page's local id, the pump's lifetime token. Whoever winds the
    /// session down first records the reason shown in the close log line (es-close / shell teardown / dead view).</summary>
    private sealed record Session(WebView Owner, int Id, CancellationTokenSource Cts)
    {
        private string? _reason;
        public bool TrySetReason(string reason) => Interlocked.CompareExchange(ref _reason, reason, null) == null;
        public string Reason => Volatile.Read(ref _reason) ?? "unknown";
    }

    // All Sessions/ByOwner mutation happens under this lock. Opens/closes are stream-boundary events (never per-frame),
    // so contention is irrelevant, and it makes CloseAll(owner)'s drain provably complete: after it returns, nothing
    // for that owner is registered anymore — pumps only observe their cancellation and unwind on their own.
    private static readonly object Gate = new();

    // Keyed by (owning WebView, page-local id): EVERY shell instance hosting the SPA numbers its streams from 1, so
    // an int alone would collide across instances — and deliveries must land on the view that opened them anyway.
    // Identity comparers throughout: Java hashCode()/equals() proxy over JNI and can throw once a peer is disposed;
    // RuntimeHelpers' identity hash never does, and every call site passes the same wrapper reference.
    private static readonly Dictionary<(WebView Owner, int Id), Session> Sessions = new(KeyIdentity.Instance);

    // owner → its live ids: what lets CloseAll(owner) drain exactly one dying shell's sessions instead of scanning
    // other shells'. Kept in lockstep with Sessions under Gate (see CloseSession's identity guard).
    private static readonly Dictionary<WebView, HashSet<int>> ByOwner = new(ReferenceIdentity.Instance);

    /// <summary>Shell going away or restarting: wind down every session of this view; none stay registered past return.</summary>
    public static void CloseAll(WebView owner)
    {
        List<Session> doomed;
        lock (Gate)
        {
            if (!ByOwner.TryGetValue(owner, out var ids))
            {
                return;
            }

            doomed = [];
            foreach (var id in ids)
            {
                if (Sessions.TryGetValue((owner, id), out var s))
                {
                    doomed.Add(s);
                }
            }
        }
        foreach (var s in doomed)
        {
            CloseSession(s, "shell-teardown");
        }

        lock (Gate)
        {
            ApiDispatcher.Log($"* bridge close-all drained={doomed.Count} remaining-sessions={Sessions.Count}");
        }
    }

    /// <summary>Page opened a stream (bridge transport): mirror desktop EventsEndpoint semantics over pushed frames.</summary>
    public static void Open(WebView owner, int id, string url)
    {
        // A reconnect reusing an id replaces the old session rather than double-subscribing. Registering the newcomer
        // BEFORE cancelling the stale one is deliberate: CloseSession deregisters by identity only, so winding down the
        // predecessor can never evict this entry — and es-close racing a reconnect likewise can't kill a fresh session.
        var session = new Session(owner, id, new CancellationTokenSource());
        Session? replaced;
        lock (Gate)
        {
            Sessions.TryGetValue((owner, id), out replaced);
            Sessions[(owner, id)] = session;
            if (!ByOwner.TryGetValue(owner, out var ids))
            {
                ByOwner[owner] = ids = [];
            }

            ids.Add(id);
        }
        if (replaced is not null)
        {
            CloseSession(replaced, "replaced");
        }

        ApiDispatcher.Log($"* bridge session open id={id} url={url}");
        _ = Task.Run(() => PumpAsync(session));
    }

    /// <summary>Page closed its stream (or reloaded): dispose the subscription — the disconnect contract.</summary>
    public static void Close(WebView owner, int id)
    {
        Session? s;
        lock (Gate)
        {
            Sessions.TryGetValue((owner, id), out s);
        }

        if (s is not null)
        {
            CloseSession(s, "page");
        }
    }

    private static async Task PumpAsync(Session s)
    {
        var openedUtc = DateTime.UtcNow;
        IDisposable? subscription = null;
        try
        {
            Deliver(s, "__open", "");
            subscription = EventStreams.Subscribe(AppHost.App, (name, data) => Deliver(s, name, data));
            foreach (var (name, data) in EventStreams.InitialFrames(AppHost.App)) // state, peers, stats — same order as desktop
            {
                Deliver(s, name, data);
            }

            await Task.Delay(Timeout.Infinite, s.Cts.Token); // live until es-close / shell teardown / dead-view cancel; frames arrive via the subscription
        }
        catch (OperationCanceledException)
        {
            // expected on close
        }
        finally
        {
            subscription?.Dispose(); // unsubscribes every source — no leak on close
            CloseSession(s, "pump-exit"); // normally a no-op: whoever cancelled already deregistered this session
            Push(s, "__closed", ""); // the bridge shim turns this into an error event (+ 3 s reconnect unless user-closed)
            ApiDispatcher.Log($"* bridge session closed id={s.Id} reason={s.Reason} after {(DateTime.UtcNow - openedUtc).TotalSeconds:F1}s");
        }
    }

    /// <summary>Pushes one frame to its page. EvaluateJavascript must run on the UI thread → Post onto that WebView.</summary>
    private static void Deliver(Session s, string name, string data)
    {
        // Session winding down (es-close / CloseAll / earlier failure): stop touching what may be a destroyed view and
        // stop logging frames — this is what keeps a closing session's stream provably quiet from here on.
        if (s.Cts.IsCancellationRequested)
        {
            return;
        }

        Push(s, name, data);
    }

    /// <summary>The raw push. Any sign the view can't take the frame anymore cancels THIS session — a pump whose Post
    /// keeps failing has no right to keep running (plan #2 V3), and nothing may escape onto the UI thread.</summary>
    private static void Push(Session s, string name, string data)
    {
        var web = s.Owner;
        var script = $"window.__idnetEsDeliver({s.Id},{JsonSerializer.Serialize(name)},{JsonSerializer.Serialize(data)})";
        try
        {
            // View.post returns false when the view will never run the runnable again (destroyed) — as much a "view
            // gone" signal as throwing ObjectDisposedException/IllegalStateException out of Post or EvaluateJavascript.
            if (!web.Post(() =>
                {
                    try { web.EvaluateJavascript(script, null!); }
                    catch (Exception e) { CloseSession(s, $"view-gone(eval {e.GetType().Name})"); }
                }))
            {
                CloseSession(s, "view-gone(post refused)");
                return;
            }
        }
        catch (Exception e)
        {
            CloseSession(s, $"view-gone(post {e.GetType().Name})");
            return;
        }

        if (name is not ("__open" or "__closed"))
        {
            ApiDispatcher.Log($"+ bridge frame id={s.Id} event={name} ({data.Length}B)"); // per-frame evidence — NEVER via AppLog (that would fan out as a log frame and feed itself)
        }
    }

    /// <summary>Winds down exactly one session: deregister under Gate by identity (never evicting a newer session that
    /// reused the key), then cancel its pump. Idempotent — the first caller wins the reason in the close log line.</summary>
    private static void CloseSession(Session s, string reason)
    {
        if (!s.TrySetReason(reason))
        {
            return;
        }

        lock (Gate)
        {
            var key = (s.Owner, s.Id);
            if (Sessions.TryGetValue(key, out var cur) && ReferenceEquals(cur, s))
            {
                Sessions.Remove(key);
            }
            else if (cur is not null)
            {
                return; // a newer session owns this key now — leave both structures alone for it
            }

            if (ByOwner.TryGetValue(s.Owner, out var ids))
            {
                ids.Remove(s.Id);
                if (ids.Count == 0)
                {
                    ByOwner.Remove(s.Owner);
                }
            }
        }
        try { s.Cts.Cancel(); }
        catch (Exception e) { ApiDispatcher.Log($"! bridge session cancel id={s.Id}: {e.GetType().Name}"); }
    }

    /// <summary>WebView identity without JNI equals/hashCode round-trips (they throw once the Java peer is disposed).</summary>
    private sealed class ReferenceIdentity : IEqualityComparer<WebView>
    {
        public static readonly ReferenceIdentity Instance = new();
        public bool Equals(WebView? x, WebView? y) => ReferenceEquals(x, y);
        public int GetHashCode(WebView obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private sealed class KeyIdentity : IEqualityComparer<(WebView Owner, int Id)>
    {
        public static readonly KeyIdentity Instance = new();
        public bool Equals((WebView Owner, int Id) x, (WebView Owner, int Id) y) => ReferenceEquals(x.Owner, y.Owner) && x.Id == y.Id;
        public int GetHashCode((WebView Owner, int Id) key) => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Owner), key.Id);
    }
}
