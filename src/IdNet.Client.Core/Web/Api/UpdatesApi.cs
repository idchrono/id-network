using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Updates;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral self-update area (plan client-auto-update, task 03): GET /api/update mirrors the engine-fed
/// <see cref="UpdateService"/> state for the Updates card, POST /api/update/run executes the full pipeline — download +
/// SHA-256 verification against the authenticated announcement via UpdateService, then install + restart through
/// <c>IClientPlatform.InstallSelfUpdateAsync</c>. One run at a time per <see cref="DesktopApp"/>: a repeat call while one is in flight
/// gets an immediate 409 (the ApiResults conflict convention), never a queued second download. On success the process replaces
/// its own binary and restarts, so that HTTP response may or may not reach the caller — the SPA toasts accordingly.
/// POST /api/update/settings persists the autoUpdate switch to update-settings.json ONLY (a CLI/env override still wins
/// at runtime) and answers with the stored state. POST /api/update/check (plan #28) runs one immediate off-mesh check when
/// allowed and answers the GET snapshot. POST /api/update/sources[/select|/remove] { url } (plan #38) edit the persisted update-source
/// list behind the snapshot's <c>sources</c> / <c>selectedSource</c> and answer the same snapshot.</summary>
internal static class UpdatesApi
{
    // One pipeline per DesktopApp at a time. Pre-migration this was a closure inside UpdatesEndpoints.Map ("per-server" gate); with the
    // route table now built once, the gate lives here keyed by app instance — strictly safer than before: two surfaces over ONE app used
    // to be able to start two pipelines against the same UpdateService, which is exactly what the gate exists to prevent. Distinct apps in
    // one process (test fixtures) stay independent.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DesktopApp, SemaphoreSlim> RunGates = new();

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // GET /api/update — the card's snapshot: current stamp, server's latest, state line (+ offer/error details).
        new("GET", "/api/update", (_, app) => Task.FromResult(ApiResponse.Ok(app.UpdateHost is { } host ? host.GetSnapshot(app) : Snapshot(app)))),

        // POST /api/update/check — the card's "check now" (plan #28): runs ONE immediate check of the selected source's manifest (plan #38:
        // whether or not a session is live) and answers with the SAME snapshot body as GET above, so the SPA sets its state straight from
        // the reply. A check already running is a silent no-op (DesktopApp.CheckForUpdatesNowAsync) that still returns the CURRENT snapshot
        // rather than an error: honest shape, silence is the check's contract. Bounded by UpdateService's own short manifest-fetch budget.
        new("POST", "/api/update/check", async (_, app) =>
        {
            await app.CheckForUpdatesNowAsync();
            return ApiResponse.Ok(app.UpdateHost is { } host ? host.GetSnapshot(app) : Snapshot(app));
        }),

        // POST /api/update/settings { "autoUpdate": bool } — the card's toggle: persists to update-settings.json and answers
        // with the stored state. A CLI/env override (service deploy) still wins at runtime — the file is written regardless,
        // so flipping it here never fights a pinned deployment; GET reports the effective value either way.
        new("POST", "/api/update/settings", async (req, app) =>
        {
            JsonObject body;
            try { body = await req.BindAsync<JsonObject>() ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); } // garbage JSON — same 400 contract as the routing PUT

            if (body["autoUpdate"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                return ApiResponse.Err("autoUpdate must be a boolean", ApiStatus.BadRequest); // absent key / wrong type — nothing persisted
            }

            var enable = body["autoUpdate"]!.GetValue<bool>();
            app.UpdateSettings.SetAutoUpdate(enable);
            if (enable)
            {
                app.Updates.TryStartAutoApply(); // task 12: flipping auto-update ON over a live offer applies it right away — "enabled + UpdateAvailable" must not wait for the next reconnect to act
            }

            return ApiResponse.Ok(new { autoUpdate = app.UpdateSettings.AutoUpdate }); // the stored state as it now stands on disk
        })
        { ConsumesJson = true },

        // POST /api/update/sources { "url": … } — the card's "add" (plan client-update-sources #38): a manual source, normalized and
        // persisted; the first one becomes selected (its check then runs on the loop's wake). Not an absolute http(s) URL / a duplicate
        // after normalization / bad body → 400, nothing persisted. Answers with the GET snapshot.
        new("POST", "/api/update/sources", (req, app) => WithSourceUrl(req, app, url => { app.UpdateSettings.Add(url); return Task.CompletedTask; })) { ConsumesJson = true },

        // POST /api/update/sources/select { "url": … } — switches the selected source (the only origin of new versions) and answers
        // AFTER a check of it, like /api/update/check, so the reply already carries the new source's offer. Unknown url → 400.
        new("POST", "/api/update/sources/select", (req, app) => WithSourceUrl(req, app, app.SelectUpdateSourceAsync)) { ConsumesJson = true },

        // POST /api/update/sources/remove { "url": … } — deletes an entry; removing the selected one leaves no selection (no check fetches
        // anything until another is picked). Unknown url → 400.
        new("POST", "/api/update/sources/remove", (req, app) => WithSourceUrl(req, app, url => { app.UpdateSettings.Remove(url); return Task.CompletedTask; })) { ConsumesJson = true },

        // POST /api/update/run — download → verify against the ANNOUNCEMENT hash → install + restart. Errors ride
        // { error } verbatim (they are already actionable); no request cancellation token: a closed browser tab must not
        // abort a half-applied update mid-install (the download stage carries its own bounded budget inside UpdateService).
        new("POST", "/api/update/run", async (req, app) =>
        {
            var runGate = RunGates.GetValue(app, _ => new SemaphoreSlim(1, 1));
            if (!await runGate.WaitAsync(0)) // never queue a second pipeline — the caller gets the in-progress answer and polls GET /api/update
            {
                return ApiResponse.Err("an update is already being applied — wait for it to finish", ApiStatus.Conflict);
            }

            try
            {
                // Host capability override (plan android-web-ui-parity task 09): on Android "apply" hands the hash-verified staged
                // APK to the system package-installer prompt — there is no running executable to replace. Same response contract:
                // { ok:true } when the install flow started, an actionable error otherwise; the run gate above still serializes presses.
                if (app.UpdateHost is { } updateHost)
                {
                    return await updateHost.RunAsync(app);
                }

                if (app.Updates.Update is null) // no offer stands on this machine: refuse before the state machine turns a press into an Error
                {
                    return ApiResponse.Err("no update available — nothing to apply", ApiStatus.Conflict);
                }

                var staged = await app.Updates.DownloadAsync(); // hash mismatch / HTTP failure → null with the service in Error state and an actionable message
                if (staged is null)
                {
                    return ApiResponse.Err(app.Updates.Error ?? "update download failed", ApiStatus.BadGateway); // upstream fetch/verification failure
                }

                var installErr = await app.ApplyStagedUpdateAsync(staged); // installs + restarts via the platform (service manager or re-exec) — null = ok; non-null is actionable text surfaced verbatim (restart restoration is desired state's job, plan client-desired-state-reconnect)
                return installErr is null ? ApiResponse.Ok(new { ok = true }) : ApiResponse.Err(installErr, ApiStatus.InternalServerError);
            }
            catch (Exception e)
            {
                // The 2026-10-18 06:01 press vanished between two log lines with no catch anywhere on the chain: the
                // exception reached Kestrel's generic 500 and a service's stderr goes nowhere — undiagnosable. Log it
                // into AppLog (the one place the live log captures) — full ToString: stack + inner exceptions, the
                // 06:15 press's single-frame line still hid the true throw site.
                AppLog.Error($"update: the press failed with {e}");
                AppLog.Error($"update: the press failed (summary) with {e.GetType().Name}: {e.Message}");
                return ApiResponse.Err(e.Message, ApiStatus.InternalServerError);
            }
            finally
            {
                runGate.Release(); // a successful install restarts the process anyway; every other path frees the gate for a retry
            }
        }),
    ];

    /// <summary>The shared body of the three source routes: reads <c>{ "url": string }</c>, applies <paramref name="change"/> and answers
    /// the GET snapshot. Garbage JSON, a missing/non-string url, or the store's <see cref="ArgumentException"/> (invalid, duplicate,
    /// unknown url) → 400 with the message, nothing persisted.</summary>
    private static async Task<ApiResponse> WithSourceUrl(ApiRequest req, DesktopApp app, Func<string, Task> change)
    {
        JsonObject body;
        try { body = await req.BindAsync<JsonObject>() ?? throw new JsonException("body is required"); }
        catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); }

        if (body["url"]?.GetValueKind() is not JsonValueKind.String)
        {
            return ApiResponse.Err("url must be a string", ApiStatus.BadRequest);
        }

        try { await change(body["url"]!.GetValue<string>()); }
        catch (ArgumentException e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); }

        return ApiResponse.Ok(app.UpdateHost is { } host ? host.GetSnapshot(app) : Snapshot(app));
    }

    /// <summary>The GET /api/update projection of the service state. States are kebab-case wire strings (the UI compares them verbatim); version/url describe the live offer — they survive an Error so the card still shows what was being applied. Internal: EventStreams serializes THE SAME snapshot into its SSE "update" frame (plan update-push-on-publish).</summary>
    internal static object Snapshot(DesktopApp app)
    {
        var u = app.Updates;
        return new
        {
            currentVersion = u.CurrentVersion,
            latestVersion = u.LatestVersion, // newest stamp in the selected source's manifest — null (omitted) until one was read
            state = u.State switch
            {
                UpdateService.Status.UpdateAvailable => "update-available",
                UpdateService.Status.Error => "error",
                _ => "up-to-date",
            },
            version = u.Update?.Version, // the offer for THIS machine (announcement stamp) — omitted when none is known
            url = u.Update?.Url,         // where a run would fetch it from
            error = u.Error,             // actionable message while in Error state
            autoUpdate = app.IsAutoUpdateEnabled, // effective switch (CLI/env override > file): the card's toggle reads this and writes the FILE via POST /api/update/settings
            sources = app.UpdateSettings.Sources.Select(s => new
            {
                url = s.Url,
                kind = s.Kind == UpdateSourceKind.Server ? "server" : "manual",
                insecure = s.Url.StartsWith("http://", StringComparison.Ordinal), // normalized urls carry a lower-case scheme — the card's "not protected by TLS" badge
            }),
            selectedSource = app.UpdateSettings.SelectedSource, // null (omitted) when nothing is selected — the card says so
        };
    }
}
