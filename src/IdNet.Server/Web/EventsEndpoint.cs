using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using IdNet.Core.Coordination;
using IdNet.Server.Backup;
using IdNet.Server.Tls; // TlsState of the built-in certificate service, bridged to the `tls` event (spec #233)
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/events SSE stream: bridges INetworkRegistry.PresenceChanged (plus the server-address, backup,
/// catalog-holder reload and TLS state-change events when those are wired) onto one text/event-stream. The contract pins
/// a 15 s ping so proxies don't drop idle streams.</summary>
internal static class EventsEndpoint
{
    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no"; // reverse proxies must not buffer the stream
            var gate = new SemaphoreSlim(1, 1); // event callbacks and the keepalive loop share this response
            Action<DeviceEvent> onPresence = e => _ = Push(ctx, gate, "presence", e);
            o.Registry.PresenceChanged += onPresence;
            var address = o.ServerAddress; // null in tests that don't wire the detector — no address events then
            Action? onAddress = address is null ? null
                : () => _ = Push(ctx, gate, "address", new { host = address.Current, source = address.Source });
            if (onAddress is not null)
            {
                address!.Changed += onAddress;
            }

            var backups = o.Backups; // null in tests that don't wire the service — no backup events then
            Action<BackupResult>? onBackup = backups is null ? null
                : r => _ = Push(ctx, gate, "backup", new { status = r.Status, fileName = r.FileName });
            if (onBackup is not null)
            {
                backups!.Completed += onBackup;
            }

            var dlState = o.DownloadsState; // null in tests / servers without the mutable catalog holder — no downloads events then
            Action? onDownloads = dlState is null ? null
                : () => _ = Push(ctx, gate, "downloads", new { versions = dlState.Current.Versions.Count, latest = dlState.Current.Latest?.Version });
            if (onDownloads is not null)
            {
                dlState!.Changed += onDownloads;
            }

            var tls = o.Tls; // null in tests / servers without the built-in certificate service — no tls events then
            Action<TlsState>? onTls = tls is null ? null
                : s => _ = Push(ctx, gate, "tls", TlsEndpoints.StatePayload(s));
            if (onTls is not null)
            {
                tls!.StateChanged += onTls;
            }

            try
            {
                await Raw(ctx, gate, ": connected\n\n"); // flush headers immediately so clients see the stream as open (not after the first 15 s ping)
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
                o.Registry.PresenceChanged -= onPresence;
                if (onAddress is not null)
                {
                    address!.Changed -= onAddress;
                }

                if (onBackup is not null)
                {
                    backups!.Completed -= onBackup;
                }

                if (onDownloads is not null)
                {
                    dlState!.Changed -= onDownloads;
                }

                if (onTls is not null)
                {
                    tls!.StateChanged -= onTls;
                }
            }
        });

        static async Task Raw(HttpContext ctx, SemaphoreSlim gate, string text)
        {
            await gate.WaitAsync();
            try { await ctx.Response.WriteAsync(text); await ctx.Response.Body.FlushAsync(); }
            finally { gate.Release(); }
        }

        static async Task Push(HttpContext ctx, SemaphoreSlim gate, string name, object payload)
        {
            try { await Raw(ctx, gate, $"event: {name}\ndata: {JsonSerializer.SerializeToElement(payload, ApiResults.Json).GetRawText()}\n\n"); }
            catch { /* connection already dead; the keepalive loop's catch winds the handler down */ }
        }
    }
}
