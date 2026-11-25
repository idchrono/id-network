using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client.App;
using IdNet.Client.Updates;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral self-update area (plan client-auto-update, task 03): GET /api/update mirrors the engine-fed
/// <see cref="UpdateService"/> state for the Updates card. Since spec #237 S1 the manual flow is TWO steps:
/// POST /api/update/download runs the fetch half — download + SHA-256 verification against the announcement hash via
/// UpdateService, staging the artifact and answering the snapshot with <c>staged:true</c>; POST /api/update/run is install-only —
/// it hands the staged artifact to <c>IClientPlatform.InstallSelfUpdateAsync</c> and refuses (409) until one stands. One pipeline
/// at a time per <see cref="UpdateService"/> (spec #316: both routes and the unattended auto-update run share its apply gate): a
/// press while any pipeline is in flight gets an immediate 409 (the ApiResults conflict convention), never a queued second one. On success the process replaces
/// its own binary and restarts, so that HTTP response may or may not reach the caller — the SPA toasts accordingly.
/// POST /api/update/settings persists the autoUpdate switch to update-settings.json ONLY (a CLI/env override still wins
/// at runtime) and answers with the stored state. POST /api/update/check (plan #28) runs one immediate off-mesh check when
/// allowed and answers the GET snapshot. The snapshot carries the ONE update source (<c>source</c> / <c>sourceInsecure</c>) —
/// plan #53 retires the source-editing routes; the source becomes the connected server's announcement.</summary>
internal static class UpdatesApi
{
    private const string InProgress = "an update is already being applied — wait for it to finish"; // the apply gate's 409 (spec #316) — one wording for every route it turns away

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // GET /api/update — the card's snapshot: current stamp, server's latest, state line (+ offer/error details).
        new("GET", "/api/update", (_, app) => Task.FromResult(ApiResponse.Ok(app.UpdateHost is { } host ? host.GetSnapshot(app) : Snapshot(app)))),

        // POST /api/update/check — the card's "check now" (plan #28): runs ONE immediate check of the update source's manifest (plan #38:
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

        // POST /api/update/download — the fetch half of the two-step flow (spec #237 S1): downloads the offer + verifies it against
        // the ANNOUNCEMENT hash and stages the artifact; installs nothing — that is the /run press. Answers the GET snapshot verbatim,
        // now with staged:true / stagedBytes. Single-flight inside UpdateService (a repeat press reads the staged artifact back, no
        // second fetch); UpdateService's apply gate (spec #316) turns a press colliding with a running pipeline — another press or the
        // unattended run — into the same immediate 409. A download whose offer was withdrawn or replaced while it streamed stages
        // nothing and is a 409 too (the state is already what the reject / reset / new offer set); 502 stays for real failures.
        new("POST", "/api/update/download", async (_, app) =>
        {
            if (!app.Updates.TryEnterPipeline()) // never queue a second pipeline — the caller gets the in-progress answer and polls GET /api/update
            {
                return ApiResponse.Err(InProgress, ApiStatus.Conflict);
            }

            try
            {
                var staged = await app.Updates.DownloadAsync(); // no request cancellation token: a closed browser tab must not abort a half-received artifact mid-stream (the fetch carries its own bounded budget inside UpdateService)
                if (staged is null && app.Updates.LastDownloadDiscarded) // read under the gate: no other pipeline can start a download in between
                {
                    return ApiResponse.Err("the update offer was withdrawn or replaced during the download — nothing was staged", ApiStatus.Conflict);
                }

                return staged is null
                    ? ApiResponse.Err(app.Updates.Error ?? "update download failed", ApiStatus.BadGateway) // upstream fetch/verification failure, actionable message verbatim
                    : ApiResponse.Ok(Snapshot(app)); // staged:true — the card swaps the Download button for Install
            }
            catch (Exception e)
            {
                AppLog.Error($"update: the download press failed with {e}");
                AppLog.Error($"update: the download press failed (summary) with {e.GetType().Name}: {e.Message}");
                return ApiResponse.Err(e.Message, ApiStatus.InternalServerError);
            }
            finally
            {
                app.Updates.ExitPipeline(); // exactly once per entered press — and with auto-update on, an offer that landed meanwhile gets its unattended run now
            }
        }),

        // POST /api/update/run — install-only since spec #237 S1: applies the staged artifact the /download press left on disk and
        // restarts. Nothing is fetched here; without a staged artifact the press is a 409 naming the missing step, so the state
        // machine never turns an early press into an Error. Errors ride { error } verbatim (they are already actionable); no
        // request cancellation token: a closed browser tab must not abort a half-applied update mid-install.
        new("POST", "/api/update/run", async (req, app) =>
        {
            if (!app.Updates.TryEnterPipeline()) // never queue a second pipeline (spec #316: an unattended install in flight included) — the caller gets the in-progress answer and polls GET /api/update
            {
                return ApiResponse.Err(InProgress, ApiStatus.Conflict);
            }

            var installed = false; // set on the install-success path only — that exit must not re-kick the unattended run over the still-standing offer
            try
            {
                // Host capability override (plan android-web-ui-parity task 09): on Android "apply" hands the hash-verified staged
                // APK to the system package-installer prompt — there is no running executable to replace. Same response contract:
                // { ok:true } when the install flow started, an actionable error otherwise; the apply gate above still serializes it.
                if (app.UpdateHost is { } updateHost)
                {
                    return await updateHost.RunAsync(app);
                }

                if (app.Updates.StagedFile is not { } staged) // nothing downloaded (or the last artifact was consumed/invalidated): refuse — the fetch half is the Download press
                {
                    return ApiResponse.Err("no downloaded update — press Download first", ApiStatus.Conflict);
                }

                if (!File.Exists(staged)) // the artifact went missing under us (cleaner, manual rm): re-download, never install a ghost
                {
                    return ApiResponse.Err("the downloaded update is gone — download it again", ApiStatus.Conflict);
                }

                var installErr = await app.ApplyStagedUpdateAsync(staged); // installs + restarts via the platform (service manager or re-exec) — null = ok; non-null is actionable text surfaced verbatim (restart restoration is desired state's job, plan client-desired-state-reconnect)
                if (installErr is not null)
                {
                    return ApiResponse.Err(installErr, ApiStatus.InternalServerError);
                }

                app.Updates.ClearStagedFile(); // consumed — the snapshot must stop reporting staged even though the offer stands (the new binary takes over from here)
                installed = true;
                return ApiResponse.Ok(new { ok = true });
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
                app.Updates.ExitPipeline(rekick: !installed); // a successful install restarts the process anyway (spec #316: and must not re-kick an unattended re-install of the standing offer); every other path frees the gate for a retry and re-kicks
            }
        }),
    ];

    /// <summary>The GET /api/update projection of the service state. States are kebab-case wire strings (the UI compares them verbatim); version/url describe the live offer — they survive an Error so the card still shows what was being applied. Spec #237 S1 adds the two-step phases: <c>staged</c>/<c>stagedBytes</c> (a verified artifact stands on disk — Install applies it) and <c>downloading</c>/<c>downloadedBytes</c> (a fetch is in flight); the byte fields ride only while their phase does. Spec #301 adds <c>lastCheck</c> — the recorded outcome of the last check (stamp, outcome arm, optional detail) so "nothing newer" is told apart from "the check never reached the source"; it is omitted until a check recorded one. Internal: EventStreams serializes THE SAME snapshot into its SSE "update" frame (plan update-push-on-publish).</summary>
    internal static object Snapshot(DesktopApp app)
    {
        var u = app.Updates;
        var source = app.UpdateSettings.Source; // the ONE update source — null (omitted) when no server has ever announced one
        var stagedPath = u.StagedFile;
        var downloading = u.IsDownloading;
        long? stagedBytes = null; // the staged artifact's size while it stands — vanished under us: omitted, the run press answers that case exactly
        if (stagedPath is not null)
        {
            try { stagedBytes = new FileInfo(stagedPath).Length; } catch { /* gone — read as no bytes line */ }
        }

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
            // Spec #301: the outcome of the LAST check — additive to the pre-#301 shape (the key is absent until a check recorded
            // one, and detail is absent when the outcome needs no wording), so the card can say "nothing found — and why" without
            // State ever turning Error. The property is typed object only because a conditional with an anonymous type needs it;
            // the serializer still writes the runtime shape (ApiJson drops the nulls inside it).
            lastCheck = u.LastCheck is { } lc
                ? (object)new { atUtc = lc.AtUtc, outcome = lc.Outcome, detail = lc.Detail }
                : null,
            autoUpdate = app.IsAutoUpdateEnabled, // effective switch (CLI/env override > file): the card's toggle reads this and writes the FILE via POST /api/update/settings
            // The deploy pin behind that effective value (issue #183): --auto-update / IDNET_AUTO_UPDATE resolved into
            // AutoUpdateOverride. Omitted unless a pin stands (ApiJson drops nulls), so the unpinned golden is unchanged and
            // the desktop panel can disable its switch instead of writing a file value the deploy would overrule.
            autoUpdatePinned = app.AutoUpdateOverride is null ? (bool?)null : true,
            source,                                // the single update source (omitted with none) — the card reads it read-only, plan #53
            sourceInsecure = source?.StartsWith("http://", StringComparison.Ordinal), // nullable on purpose: only rides with a source; normalized urls carry a lower-case scheme — the card's "not protected by TLS" badge
            staged = stagedPath is not null,       // spec #237 S1: the card's swap signal — Download until this flips, then Install
            downloading,                           // a fetch is in flight (the button reads "downloading…", Install stays off until staged)
            stagedBytes,                           // the staged artifact's size — only while staged
            downloadedBytes = downloading ? u.DownloadedBytes : (long?)null, // progress of the in-flight fetch — only while downloading
        };
    }
}
