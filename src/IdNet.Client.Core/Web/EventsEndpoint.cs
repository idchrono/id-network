using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using IdNet.Core.Protocol;
using Microsoft.AspNetCore.Http;
using IdNet.Client.App;
using IdNet.Client.Storage;

namespace IdNet.Client.Web;

/// <summary>The SSE stream: state + presence/peers + log lines + stats, with a 15 s ping so proxies don't drop idle
/// streams. EventSource cannot set headers — auth is ?token=.</summary>
internal static class EventsEndpoint
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // ---- SSE stream: state + presence + log lines ---------------------------------------
        app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // reverse proxies must not buffer the stream
            var gate = new SemaphoreSlim(1, 1);
            Action<string, string> onFrame = (name, data) => _ = Push(ctx, gate, name, data);
            var onState = new Action(() => onFrame("state", StateJson(o.App)));
            // Presence change -> push the fresh peer list itself (plan mesh-inter-device-access): subscribers render it
            // directly instead of re-fetching /api/state. The "presence" frame stays for log/summary consumers.
            var onPresence = new Action<MeshPresence>(p =>
            {
                onFrame("peers", PeersJson(o.App));
                onFrame("presence", JsonSerializer.SerializeToElement(p, ApiResults.Json).GetRawText());
            });
            o.App.StateChanged += onState;
            o.App.PresenceChanged += onPresence;
            var onLog = new Action(() => onFrame("log", LogFrameJson()));
            AppLog.Changed += onLog;
            var onStats = new Action<StatsSnapshot>(s => onFrame("stats", JsonSerializer.SerializeToElement(s, ApiResults.Json).GetRawText()));
            o.App.Stats.Updated += onStats;
            // Update state changed (offer landed / error set-cleared / reset) — push the GET /api/update snapshot as a named
            // "update" frame so the Updates card refetches immediately instead of waiting for its 10 s poll (plan update-push-on-publish).
            var onUpdate = new Action(() => onFrame("update", JsonSerializer.SerializeToElement(UpdatesEndpoints.Snapshot(o), ApiResults.Json).GetRawText()));
            o.App.Updates.StateChanged += onUpdate;
            try
            {
                await Raw(ctx, gate, ": connected\n\n"); // flush headers immediately so the stream opens visibly
                await Raw(ctx, gate, $"event: state\ndata: {StateJson(o.App)}\n\n"); // initial snapshot
                await Raw(ctx, gate, $"event: peers\ndata: {PeersJson(o.App)}\n\n");  // same list as a dedicated event (plan mesh-inter-device-access)
                await Raw(ctx, gate, $"event: stats\ndata: {JsonSerializer.SerializeToElement(o.App.Stats.Snapshot(), ApiResults.Json).GetRawText()}\n\n");
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(15_000, ctx.RequestAborted); // the contract pins a 15 s ping so proxies don't drop idle streams
                    await Raw(ctx, gate, ": ping\n\n");
                }
            }
            catch (OperationCanceledException) { /* client disconnected — the normal path */ }
            catch (IOException) { /* client socket died mid-write */ }
            finally
            {
                o.App.StateChanged -= onState;
                o.App.PresenceChanged -= onPresence;
                AppLog.Changed -= onLog;
                o.App.Stats.Updated -= onStats;
                o.App.Updates.StateChanged -= onUpdate;
            }

            // The "log" frame is additive (plan file-logging-incident-analysis): `line` keeps today's legacy rendering so the
            // existing store code and tests keep working; `level` + `tsUtc` carry the newest entry's severity and canonical UTC
            // timestamp for incident tooling. An empty buffer sends `{ "line": "" }`, exactly like before levels existed.
            static string LogFrameJson()
            {
                var last = AppLog.Last();
                object payload = last is null
                    ? new { line = "" }
                    : new { line = last.Value.LegacyLine, level = last.Value.Entry.Level, tsUtc = ApiResults.IsoUtc(last.Value.Entry.TimestampUtc) };
                return JsonSerializer.SerializeToElement(payload, ApiResults.Json).GetRawText();
            }
        });

        static async Task Raw(HttpContext ctx, SemaphoreSlim gate, string text)
        {
            await gate.WaitAsync();
            try { await ctx.Response.WriteAsync(text); await ctx.Response.Body.FlushAsync(); }
            finally { gate.Release(); }
        }

        static async Task Push(HttpContext ctx, SemaphoreSlim gate, string name, string data)
        {
            try { await Raw(ctx, gate, $"event: {name}\ndata: {data}\n\n"); }
            catch { /* connection already dead; the keepalive loop's catch winds the handler down */ }
        }

        static string StateJson(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetState(), ApiResults.Json).GetRawText();

        static string PeersJson(DesktopApp app) => JsonSerializer.SerializeToElement(app.GetPeers(), ApiResults.Json).GetRawText();
    }
}
