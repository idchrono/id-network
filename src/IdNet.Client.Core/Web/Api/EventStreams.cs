using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Core.Protocol;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral SSE frame SOURCES behind <c>GET /api/events</c> (plan android-web-ui-parity task 03): the state/presence/log/stats/update
/// subscriptions over DesktopApp + Engine + AppLog + UpdateService and their JSON payload builders, factored out of the desktop
/// <c>EventsEndpoint</c> so both hosts push identical frames — Kestrel writes them into a text/event-stream response today, the Android
/// interceptor pipes the very same frames through its own transport once task 04 picks it. The endpoint itself (headers, ping cadence,
/// client-disconnect handling) stays host-side by design; only where frames come FROM and how they render is shared here.</summary>
public static class EventStreams
{
    /// <summary>The contract's keepalive cadence: proxies must not drop idle streams (pinned by the SPA-facing docs).</summary>
    public const int PingIntervalMs = 15_000;

    /// <summary>Subscribes to every source and pushes each change as an (event name, data) frame through <paramref name="onFrame"/>;
    /// disposing the return value unsubscribes everything exactly in the order the old EventsEndpoint lambda did. Presence change ->
    /// pushes the fresh peer list itself (plan mesh-inter-device-access): subscribers render it directly instead of re-fetching
    /// /api/state. The "presence" frame stays for log/summary consumers.</summary>
    public static IDisposable Subscribe(DesktopApp app, Action<string, string> onFrame)
    {
        var onState = new Action(() => onFrame("state", StateJson(app)));
        var onPresence = new Action<MeshPresence>(p =>
        {
            onFrame("peers", PeersJson(app));
            onFrame("presence", JsonSerializer.SerializeToElement(p, ApiJson.Options).GetRawText());
        });
        app.StateChanged += onState;
        app.PresenceChanged += onPresence;
        var onLog = new Action(() => onFrame("log", LogFrameJson()));
        AppLog.Changed += onLog;
        var onStats = new Action<StatsSnapshot>(s => onFrame("stats", StatsJson(s)));
        app.Stats.Updated += onStats;
        // Update state changed (offer landed / error set-cleared / reset) — push the GET /api/update snapshot as a named
        // "update" frame so the Updates card refetches immediately instead of waiting for its 10 s poll (plan update-push-on-publish).
        var onUpdate = new Action(() => onFrame("update", UpdateJson(app)));
        app.Updates.StateChanged += onUpdate;
        // Host-side update-state source (plan android-web-ui-parity task 09): Android's APK offer lives in its own flow and never
        // moves UpdateService — without this hook its "update" frames would never fire. Null host (desktop) subscribes nothing extra.
        var hostUpdateSub = app.UpdateHost?.SubscribeChanged(onUpdate);
        return new Subscription(() =>
        {
            app.StateChanged -= onState;
            app.PresenceChanged -= onPresence;
            AppLog.Changed -= onLog;
            app.Stats.Updated -= onStats;
            app.Updates.StateChanged -= onUpdate;
            hostUpdateSub?.Dispose();
        });
    }

    /// <summary>The initial-snapshot frames a fresh stream sends before any change fires, in the historical order: state, peers, stats.</summary>
    public static IEnumerable<(string Name, string Data)> InitialFrames(DesktopApp app) =>
    [
        ("state", StateJson(app)),
        ("peers", PeersJson(app)),
        ("stats", StatsJson(app.Stats.Snapshot())),
    ];

    public static string StateJson(DesktopApp app) => Serialize(app.GetState());

    public static string PeersJson(DesktopApp app) => Serialize(app.GetPeers());

    public static string StatsJson(StatsSnapshot snapshot) => Serialize(snapshot);

    public static string UpdateJson(DesktopApp app) => Serialize(UpdatesApi.Snapshot(app));

    // The "log" frame is additive (plan file-logging-incident-analysis): `line` keeps today's legacy rendering so the
    // existing store code and tests keep working; `level` + `tsUtc` carry the newest entry's severity and canonical UTC
    // timestamp for incident tooling. An empty buffer sends `{ "line": "" }`, exactly like before levels existed.
    public static string LogFrameJson()
    {
        var last = AppLog.Last();
        object payload = last is null
            ? new { line = "" }
            : new { line = last.Value.LegacyLine, level = last.Value.Entry.Level, tsUtc = Wire.IsoUtc(last.Value.Entry.TimestampUtc) };
        return Serialize(payload);
    }

    private static string Serialize(object payload) => JsonSerializer.SerializeToElement(payload, ApiJson.Options).GetRawText();

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
