// The live-event transport of the native shell (plan android-web-ui-parity task 08, promoted from the task-04 spike).
// Task-04's on-device A/B verdict: Chromium 155 delivers an intercepted WebResourceResponse body only when the stream
// CLOSES — a text/event-stream InputStream never reaches the page incrementally. So events ride the JS bridge instead:
//   page → native: GET /__idnet/es-open?id=N (+url) and /__idnet/es-close?id=N through request interception;
//   native → page: window.__idnetEsDeliver(id, name, data) evaluated on the UI thread per frame.
// The SPA-side half lives in Web/ui/src/transport.ts (BridgeEventStream): "__open"/"__closed" pseudo-frames map to
// open/error there, with the shim's 3 s auto-reconnect mirroring Chromium's SSE retry cadence. Frames come from the
// SAME EventStreams sources the desktop Kestrel endpoint subscribes to — byte-identical payloads, different last hop.
using System.Collections.Concurrent;
using System.Text.Json;
using Android.Webkit;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Droid;

internal static class EventBridge
{
    private sealed record Session(WebView Owner, CancellationTokenSource Cts);

    // Keyed by (owning WebView, page-local id): EVERY shell instance hosting the SPA numbers its streams from 1, so
    // an int alone would collide across instances — and deliveries must land on the view that opened them anyway.
    private static readonly ConcurrentDictionary<(WebView, int), Session> Sessions = new();

    /// <summary>Shell going away or restarting: wind down exactly this view's sessions so no subscription outlives its page.</summary>
    public static void CloseAll(WebView owner)
    {
        foreach (var key in Sessions.Keys.ToArray())
            if (ReferenceEquals(key.Item1, owner))
                Close(owner, key.Item2);
    }

    /// <summary>Page opened a stream (bridge transport): mirror desktop EventsEndpoint semantics over pushed frames.</summary>
    public static void Open(WebView owner, int id, string url)
    {
        Close(owner, id); // a reconnect reusing an id replaces the old session rather than double-subscribing
        var cts = new CancellationTokenSource();
        Sessions[(owner, id)] = new Session(owner, cts);
        ApiDispatcher.Log($"* bridge session open id={id} url={url}");
        _ = Task.Run(() => PumpAsync(owner, id, cts.Token));
    }

    /// <summary>Page closed its stream (or reloaded): dispose the subscription — the disconnect contract.</summary>
    public static void Close(WebView owner, int id)
    {
        if (Sessions.TryRemove((owner, id), out var s))
            s.Cts.Cancel();
    }

    private static async Task PumpAsync(WebView web, int id, CancellationToken token)
    {
        var openedUtc = DateTime.UtcNow;
        IDisposable? subscription = null;
        try
        {
            Deliver(web, id, "__open", "");
            subscription = EventStreams.Subscribe(AppHost.App, (name, data) => Deliver(web, id, name, data));
            foreach (var (name, data) in EventStreams.InitialFrames(AppHost.App)) // state, peers, stats — same order as desktop
                Deliver(web, id, name, data);

            await Task.Delay(Timeout.Infinite, token); // live until es-close / shell teardown; frames arrive via the subscription
        }
        catch (OperationCanceledException)
        {
            // expected on close
        }
        finally
        {
            subscription?.Dispose(); // unsubscribes every source — no leak on close
            Sessions.TryRemove((web, id), out _);
            Deliver(web, id, "__closed", ""); // the bridge shim turns this into an error event (+ 3 s reconnect unless user-closed)
            ApiDispatcher.Log($"* bridge session closed id={id} after {(DateTime.UtcNow - openedUtc).TotalSeconds:F1}s");
        }
    }

    /// <summary>Pushes one frame to its page. EvaluateJavascript must run on the UI thread → Post onto that WebView.</summary>
    private static void Deliver(WebView web, int id, string name, string data)
    {
        var script = $"window.__idnetEsDeliver({id},{JsonSerializer.Serialize(name)},{JsonSerializer.Serialize(data)})";
        try
        {
            web.Post(() =>
            {
                try { web.EvaluateJavascript(script, null!); }
                catch (Exception e) { ApiDispatcher.Log($"! bridge deliver eval failed: {e.GetType().Name}"); }
            });
        }
        catch (Exception e)
        {
            ApiDispatcher.Log($"! bridge post failed (view gone?): {e.GetType().Name}");
            return;
        }

        if (name is not ("__open" or "__closed"))
            ApiDispatcher.Log($"+ bridge frame id={id} event={name} ({data.Length}B)"); // per-frame evidence — NEVER via AppLog (that would fan out as a log frame and feed itself)
    }
}
