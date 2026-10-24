using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Updates;

namespace IdNet.Client.Web;

/// <summary>The self-update area (plan client-auto-update): GET /api/update mirrors the engine-fed
/// <see cref="UpdateService"/> state for the Updates card, POST /api/update/run executes the full pipeline — download +
/// SHA-256 verification against the authenticated announcement via UpdateService, then install + restart through
/// <c>IClientPlatform.InstallSelfUpdateAsync</c>. One run at a time: a repeat call while one is in flight gets an
/// immediate 409 (the ApiResults conflict convention), never a queued second download. On success the process replaces
/// its own binary and restarts, so that HTTP response may or may not reach the caller — the SPA toasts accordingly.
/// POST /api/update/settings persists the autoUpdate switch to update-settings.json ONLY (a CLI/env override still wins
/// at runtime) and answers with the stored state.</summary>
internal static class UpdatesEndpoints
{
    public static void Map(WebApplication app, WebOptions o)
    {
        // One pipeline per web surface at a time (per-Map closure: two servers over one DesktopApp stay independent).
        var runGate = new SemaphoreSlim(1, 1);

        // GET /api/update — the card's snapshot: current stamp, server's latest, state line (+ offer/error details).
        app.MapGet("/api/update", (HttpContext ctx) => ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, Snapshot(o)) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        // POST /api/update/settings { "autoUpdate": bool } — the card's toggle: persists to update-settings.json and answers
        // with the stored state. A CLI/env override (service deploy) still wins at runtime — the file is written regardless,
        // so flipping it here never fights a pinned deployment; GET reports the effective value either way.
        app.MapPost("/api/update/settings", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            JsonObject body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(ApiResults.Json) ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); } // garbage JSON — same 400 contract as the routing PUT

            if (body["autoUpdate"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                return ApiResults.Err(ctx, "autoUpdate must be a boolean", StatusCodes.Status400BadRequest); // absent key / wrong type — nothing persisted
            }

            var enable = body["autoUpdate"]!.GetValue<bool>();
            o.App.UpdateSettings.SetAutoUpdate(enable);
            if (enable)
            {
                o.App.Updates.TryStartAutoApply(); // task 12: flipping auto-update ON over a live offer applies it right away — "enabled + UpdateAvailable" must not wait for the next reconnect to act
            }

            return ApiResults.Ok(ctx, new { autoUpdate = o.App.UpdateSettings.AutoUpdate }); // the stored state as it now stands on disk
        });

        // POST /api/update/run — download → verify against the ANNOUNCEMENT hash → install + restart. Errors ride
        // { error } verbatim (they are already actionable); no request cancellation token: a closed browser tab must not
        // abort a half-applied update mid-install (the download stage carries its own bounded budget inside UpdateService).
        app.MapPost("/api/update/run", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (!await runGate.WaitAsync(0)) // never queue a second pipeline — the caller gets the in-progress answer and polls GET /api/update
            {
                return ApiResults.Err(ctx, "an update is already being applied — wait for it to finish", StatusCodes.Status409Conflict);
            }

            try
            {
                if (o.App.Updates.Update is null) // no offer stands on this machine: refuse before the state machine turns a press into an Error
                {
                    return ApiResults.Err(ctx, "no update available — nothing to apply", StatusCodes.Status409Conflict);
                }

                var staged = await o.App.Updates.DownloadAsync(); // hash mismatch / HTTP failure → null with the service in Error state and an actionable message
                if (staged is null)
                {
                    return ApiResults.Err(ctx, o.App.Updates.Error ?? "update download failed", StatusCodes.Status502BadGateway); // upstream fetch/verification failure
                }

                var installErr = await o.App.ApplyStagedUpdateAsync(staged); // installs + restarts via the platform (service manager or re-exec) — null = ok; non-null is actionable text surfaced verbatim (restart restoration is desired state's job, plan client-desired-state-reconnect)
                return installErr is null ? ApiResults.Ok(ctx, new { ok = true }) : ApiResults.Err(ctx, installErr, StatusCodes.Status500InternalServerError);
            }
            catch (Exception e)
            {
                // The 2026-10-18 06:01 press vanished between two log lines with no catch anywhere on the chain: the
                // exception reached Kestrel's generic 500 and a service's stderr goes nowhere — undiagnosable. Log it
                // into AppLog (the one place the live log captures) — full ToString: stack + inner exceptions, the
                // 06:15 press's single-frame line still hid the true throw site.
                AppLog.Error($"update: the press failed with {e}");
                AppLog.Error($"update: the press failed (summary) with {e.GetType().Name}: {e.Message}");
                return ApiResults.Err(ctx, e.Message, StatusCodes.Status500InternalServerError);
            }
            finally
            {
                runGate.Release(); // a successful install restarts the process anyway; every other path frees the gate for a retry
            }
        });
    }

    /// <summary>The GET /api/update projection of the service state. States are kebab-case wire strings (the UI compares them verbatim); version/url describe the live offer — they survive an Error so the card still shows what was being applied. Internal: EventsEndpoint serializes THE SAME snapshot into its SSE "update" frame (plan update-push-on-publish).</summary>
    internal static object Snapshot(WebOptions o)
    {
        var u = o.App.Updates;
        return new
        {
            currentVersion = u.CurrentVersion,
            latestVersion = u.LatestVersion, // newest announced stamp — null (omitted) until a live session announces one
            state = u.State switch
            {
                UpdateService.Status.UpdateAvailable => "update-available",
                UpdateService.Status.Error => "error",
                _ => "up-to-date",
            },
            version = u.Update?.Version, // the offer for THIS machine (announcement stamp) — omitted when none is known
            url = u.Update?.Url,         // where a run would fetch it from
            error = u.Error,             // actionable message while in Error state
            autoUpdate = o.App.IsAutoUpdateEnabled, // effective switch (CLI/env override > file): the card's toggle reads this and writes the FILE via POST /api/update/settings
        };
    }
}
