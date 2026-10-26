using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Web;

/// <summary>The SSE stream: state + presence/peers + log lines + stats, with a 15 s ping so proxies don't drop idle
/// streams. EventSource cannot set headers — auth is ?token=. Task 03 factored the frame SOURCES (subscriptions over
/// DesktopApp/AppLog/stats/update-service and their JSON payloads) into the OS-neutral <see cref="EventStreams"/> shared
/// with the future Android host; what stays here is purely the HTTP text/event-stream transport Kestrel needs.</summary>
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
            using var subscription = EventStreams.Subscribe(o.App, onFrame);
            try
            {
                await Raw(ctx, gate, ": connected\n\n"); // flush headers immediately so the stream opens visibly
                foreach (var (name, data) in EventStreams.InitialFrames(o.App))
                {
                    await Raw(ctx, gate, $"event: {name}\ndata: {data}\n\n"); // initial snapshots: state, peers, stats — same order as ever
                }

                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(EventStreams.PingIntervalMs, ctx.RequestAborted); // the contract pins a 15 s ping so proxies don't drop idle streams
                    await Raw(ctx, gate, ": ping\n\n");
                }
            }
            catch (OperationCanceledException) { /* client disconnected — the normal path */ }
            catch (IOException) { /* client socket died mid-write */ }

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
        });
    }
}
