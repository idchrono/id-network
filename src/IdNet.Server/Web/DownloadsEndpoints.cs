using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using IdNet.Core.Settings;
using IdNet.Core.Updates;

namespace IdNet.Server.Web;

/// <summary>The /api/downloads area (plan client-auto-update, write surface per plan release-upload-web-ui): a read
/// view of the published-artifact catalog — via the shared <see cref="DownloadsState"/> holder the CURRENT one, so a
/// publish appears without a restart — versions newest-first with per-artifact platform/file/sha256/size and the
/// latest marker, plus whether the public endpoint is on (<c>enabled</c>) and where its dir lives — and the admin
/// write surface for publishing uploads in-process: <c>PUT /api/downloads/artifact/{version}/{name}</c> streams one
/// artifact into <c>&lt;dl-dir&gt;/.staging-&lt;version&gt;/</c>, <c>POST /api/downloads/publish</c> finalizes a
/// staged release (atomic move + manifest merge + prune), <c>DELETE /api/downloads/{version}</c> rolls one back
/// (or, spec #236, deletes a version that exists only as an interrupted <c>.staging-&lt;version&gt;/</c> upload — still a 204, but a 409 while that version's upload or publish is running on this server).
/// Publishing happens from the web UI, from `idnet-server publish-release`, or by an external rsync. Every write route is Bearer-gated like all
/// other /api routes and answers 503 until a <see cref="ReleasePublisher"/> is wired (<see cref="WebOptions.DownloadsPublisher"/>);
/// the loopback bind of WebServer stays untouched and the public <c>/downloads</c> surface stays read-only.
/// Spec #236 task 02 adds <c>GET/PUT /api/downloads/config</c> — the LIVE enable/dir switch on the shared
/// <see cref="DownloadsRuntime"/> (404/503/announcement effects documented there); with a runtime wired, every read
/// above answers from it per request.</summary>
internal static class DownloadsEndpoints
{
    // Publish body: { version, manifest? } — manifest is the staged folder's own manifest.json text, optional; the
    // kernel cross-checks staged bytes against it when present, and a missing/empty field simply skips the cross-check.
    private sealed record PublishBody(string? Version, string? Manifest);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/downloads", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            // Spec #236 task 02: with a live runtime the card reads enabled/dir/CURRENT per request — a toggle or dir
            // switch appears here without a restart. Without one (bare test hosts) the boot-snapshot fields answer
            // exactly as before: the holder is null when the endpoint is off — nothing published to show. Otherwise the
            // card reads the holder's CURRENT snapshot per request (plan task 03), so a publish appears here without a
            // restart. The versions are newest-first and cross-checked against disk (a manifest entry without its files
            // on disk never appears), so this just reshapes them for the wire; sha256/size ride verbatim from the manifest.
            var dl = o.Downloads;
            var enabled = dl?.Enabled ?? o.DownloadsEnabled;
            var dir = dl?.Dir ?? o.DownloadsDir;
            var catalog = dl is not null
                ? enabled ? dl.State.Current : null // disabled ⇒ empty card regardless of what the dir holds
                : o.DownloadsState?.Current;
            var latest = catalog?.Latest?.Version; // null when off or nothing published — no version is marked then
            var versions = new List<object>();
            foreach (var v in catalog?.Versions ?? Array.Empty<DownloadVersionEntry>())
            {
                versions.Add(new
                {
                    version = v.Version,
                    latest = v.Version == latest,
                    artifacts = v.Artifacts.Select(a => new { platform = a.Platform, file = a.File, sha256 = a.Sha256, size = a.Size }),
                });
            }

            // Staging leftovers (plan #83 item 7): the bytes an interrupted upload leaves in <dl-dir>/.staging-* — invisible
            // to the version scan above, so they ride their own additive array (empty when nothing is left; consumers that
            // ignore the new field keep working). A static scan of the dir: this GET answers even with no publisher wired,
            // and a server that HAS one prunes anything older than 24 h at startup AND on the hourly sweep (spec #236).
            var staging = ReleasePublisher.EnumerateStaging(string.IsNullOrEmpty(dir) ? null : dir)
                .Select(s => new { version = s.Version, sizeBytes = s.SizeBytes });

            // Undeleted (spec #236, additive): paths a best-effort delete named but could not remove — the foreign-owner
            // artifact tree the retention pass cannot erase is listed here for the operator to clean by hand instead of
            // vanishing silently. The publisher records them against its own dir; a host without one wired has nothing to report.
            IReadOnlyList<string> undeleted = (o.Downloads?.Publisher ?? o.DownloadsPublisher) is { } pub ? pub.Undeleted : [];

            return ApiResults.Ok(ctx, new { enabled, dir = dir ?? "", versions, staging, undeleted });
        });

        // Stage one artifact: the body streams straight into ReleasePublisher.Stage (SHA-256 computed on the fly —
        // no EnableBuffering, no ReadToEndAsync; the only cap is Kestrel's global 100 MB limit in WebServer). The
        // version-stamp shape and the name whitelist live inside Stage and reject BEFORE any disk touch, so a hostile
        // path never reaches Path.Combine. Success echoes the integrity data for the client's own cross-check.
        app.MapPut("/api/downloads/artifact/{version}/{name}", (HttpContext ctx, string version, string name) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var p = o.Downloads?.Publisher ?? o.DownloadsPublisher; // spec #236: with a live runtime the publisher exists iff enabled
            if (p is null)
            {
                return ApiResults.Err(ctx,
                    o.Downloads is { Enabled: false } ? "downloads are disabled on this server" : "publishing is not wired on this server",
                    StatusCodes.Status503ServiceUnavailable);
            }

            // Stage reads the body with synchronous Stream.Read chunks (the kernel, by design); ASP.NET Core forbids
            // that per request unless opted in — the per-request flag, NOT EnableBuffering, so the artifact still
            // never sits in memory.
            if (ctx.Features.Get<IHttpBodyControlFeature>() is { } io)
            {
                io.AllowSynchronousIO = true;
            }

            try
            {
                var staged = p.Stage(version, name, ctx.Request.Body);
                return ApiResults.Ok(ctx, new { version, name, sha256 = staged.Sha256, size = staged.Size });
            }
            catch (PublishRejectedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
            catch (VersionAlreadyPublishedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); }
            catch (PublishStorageException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status500InternalServerError); } // the OS reason beats a bare 500 (permissions on the dl dir)
        });

        // Finalize a staged release. Error mapping (the kernel's typed exceptions): bad stamp / nothing staged /
        // cross-check mismatch → 400 — a mismatch is 400, not 422: the fix is client-side (re-upload or resend the
        // manifest), the message names the offending artifact, so a semantic-status distinction would carry no more
        // information; already published or a concurrent publish → 409. Success answers the published artifact table
        // in the same row shapes as the GET's versions[] entries (field shapes per web-api-contract conventions).
        app.MapPost("/api/downloads/publish", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var p = o.Downloads?.Publisher ?? o.DownloadsPublisher; // spec #236: with a live runtime the publisher exists iff enabled
            if (p is null)
            {
                return ApiResults.Err(ctx,
                    o.Downloads is { Enabled: false } ? "downloads are disabled on this server" : "publishing is not wired on this server",
                    StatusCodes.Status503ServiceUnavailable);
            }

            PublishBody? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<PublishBody>(ApiResults.Json, ctx.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) // InvalidOperationException = the content-type/empty-body guard; a bad body is a bad request, not a 500
            {
                return ApiResults.Err(ctx, $"invalid JSON body: {e.Message}", StatusCodes.Status400BadRequest);
            }

            if (body?.Version is not { } version)
            {
                return ApiResults.Err(ctx, "a JSON body with \"version\" is required", StatusCodes.Status400BadRequest);
            }

            if (p.Running)
            {
                return ApiResults.Err(ctx, "a publish is already running", StatusCodes.Status409Conflict); // the single-flight gate, up front like the backups create
            }

            try
            {
                var merged = p.Publish(version, body.Manifest);
                var entry = merged.Versions.First(v => v.Version == version); // Publish just wrote the entry — present by construction
                return ApiResults.Ok(ctx, new
                {
                    version = entry.Version,
                    latest = true, // the merge sets manifest.latest to the published version
                    artifacts = entry.Artifacts.Select(a => new { platform = a.Platform, file = a.File, sha256 = a.Sha256, size = a.Size }),
                });
            }
            catch (PublishRejectedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
            catch (VersionAlreadyPublishedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); }
            catch (VersionOlderThanPublishedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // plan #132: the fresh publish is the newest stamp, never an older one
            catch (NothingChangedToPublishException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // plan #132: identical bytes against the retained per-platform latest — nothing to publish
            catch (PublishInProgressException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); }
            catch (PublishStorageException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status500InternalServerError); } // the OS reason beats a bare 500 (permissions on the dl dir)
        });

        // Roll back a release: drop the version dir + its manifest entry. Unknown stamp → 404; refusing to remove
        // the only published release → 409 (≥1 must survive); a staging-only version whose upload/publish THIS server
        // is running right now → 409 (its bytes belong to the write in flight — spec #236 review); success is a
        // bodyless 204. latest is left for the catalog's newest-surviving fallback to re-announce (DownloadsCatalog).
        app.MapDelete("/api/downloads/{version}", (HttpContext ctx, string version) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var p = o.Downloads?.Publisher ?? o.DownloadsPublisher; // spec #236: with a live runtime the publisher exists iff enabled
            if (p is null)
            {
                return ApiResults.Err(ctx,
                    o.Downloads is { Enabled: false } ? "downloads are disabled on this server" : "publishing is not wired on this server",
                    StatusCodes.Status503ServiceUnavailable);
            }

            try
            {
                p.Delete(version);
                return Results.NoContent();
            }
            catch (PublishRejectedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
            catch (ReleaseNotFoundException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status404NotFound); }
            catch (LastReleaseDeleteException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); }
            catch (StagingInUseException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // the staging dir of the upload/publish in flight stays — the admin retries after it lands
            catch (PublishStorageException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status500InternalServerError); } // the OS reason beats a bare 500 — the live shape was an rsync-published tree the service user cannot delete
        });

        // The public update source (plan client-update-sources #38, task 08): the downloads root announced to clients as
        // BaseUrl. GET reads { publicUrl (the stored value, omitted when unset), effectiveBaseUrl (what clients get: pin >
        // stored > http://{ip}:{dl}/downloads/, omitted until resolvable), pinned }. PUT { "publicUrl": string | null } stores
        // the normalized root (null/blank clears) and answers the GET body; the store's Changed pushes update-notify to every
        // live member. 503 when downloads are off (no source wired), 409 while --public-url pins it.
        app.MapGet("/api/downloads/source", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var src = o.Downloads?.Source ?? o.DownloadsSource; // spec #236: the source exists whenever the web host runs — the runtime's ENABLED flag is what answers 503 now
            if (src is null || o.Downloads is { Enabled: false })
            {
                return ApiResults.Err(ctx, "downloads are disabled on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, SourceView(src));
        });

        app.MapPut("/api/downloads/source", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var src = o.Downloads?.Source ?? o.DownloadsSource; // spec #236: the source exists whenever the web host runs — the runtime's ENABLED flag is what answers 503 now
            if (src is null || o.Downloads is { Enabled: false })
            {
                return ApiResults.Err(ctx, "downloads are disabled on this server", StatusCodes.Status503ServiceUnavailable);
            }

            if (src.Pinned)
            {
                return ApiResults.Err(ctx, $"the public update source is pinned by {PublicDownloadsSource.Flag} / {PublicDownloadsSource.EnvVar}", StatusCodes.Status409Conflict);
            }

            // Parsed as a raw element so a missing key (or a non-string) is told apart from an explicit null (= clear).
            JsonElement body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ApiResults.Json, ctx.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) // bad JSON / missing Content-Type is the caller's error, not a 500
            {
                return ApiResults.Err(ctx, $"invalid JSON body: {e.Message}", StatusCodes.Status400BadRequest);
            }

            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("publicUrl", out var v)
                || v.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return ApiResults.Err(ctx, "a JSON body { \"publicUrl\": string | null } is required", StatusCodes.Status400BadRequest);
            }

            var url = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (!src.TrySetStored(url))
            {
                if (PublicDownloadsSource.LoopbackHost(url) is { } host)
                {
                    return ApiResults.Err(ctx, $"publicUrl '{url}' {PublicDownloadsSource.LoopbackReason(host)}", StatusCodes.Status400BadRequest);
                }

                return ApiResults.Err(ctx, $"publicUrl '{url}' is not an absolute http(s) URL without user info, query or fragment (e.g. https://vpn.example.com/downloads/)", StatusCodes.Status400BadRequest);
            }

            return ApiResults.Ok(ctx, SourceView(src));
        });

        // ---- live enable/dir switch (spec #236 task 02) ---------------------------------------------------
        // GET /api/downloads/config — the card state: { enabled, dir }. 503 without a wired runtime (a bare test host
        // has nothing to switch).
        app.MapGet("/api/downloads/config", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Downloads is not { } dl)
            {
                return ApiResults.Err(ctx, "downloads are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return ApiResults.Ok(ctx, new { enabled = dl.Enabled, dir = dl.Dir });
        });

        // PUT /api/downloads/config {"enabled": bool?, "dir": string?} — at least one field. LIVE effects, no restart:
        // enabling loads the catalog holder/publisher and the update-signing key (minted IF ABSENT — an existing or
        // corrupt file is never overwritten; a corrupt key answers a clear 500 and leaves downloads off), disabling
        // flips the gate (public 404, writes 503, announcements dropped), a dir switch re-reads the catalog. Everything
        // is validated before anything moves; each accepted field persists to settings.json for the next start (where
        // env IDNET_DL / IDNET_DL_DIR still hard-override). Dir applies BEFORE enable so the two-field body starts the
        // NEW dir's catalog. PARTIAL APPLICATION is the documented shape of the corrupt-key 500: by the time the enable
        // attempt fails, a dir field in the SAME body HAS already been applied and persisted (dir-before-enable) — the
        // operator fixes the key file and re-sends the toggle; the dir needs no re-apply. A dir the OS cannot name at
        // all (a NUL riding in the JSON string) is caught BEFORE anything moves: 400, store and live dir untouched; so is
        // a dir overlapping the data dir or the effective backup dir (spec #315).
        app.MapPut("/api/downloads/config", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Downloads is not { } dl)
            {
                return ApiResults.Err(ctx, "downloads are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            JsonElement body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ApiResults.Json, ctx.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) // bad JSON / missing content-type → 400, like every other PUT
            {
                return ApiResults.Err(ctx, $"invalid JSON body: {e.Message}", StatusCodes.Status400BadRequest);
            }

            if (body.ValueKind != JsonValueKind.Object
                || !(body.TryGetProperty("enabled", out var enabledEl) || body.TryGetProperty("dir", out _)))
            {
                return ApiResults.Err(ctx, "a JSON body with \"enabled\" (bool) and/or \"dir\" (string) is required", StatusCodes.Status400BadRequest);
            }

            bool? wantEnabled = null;
            if (body.TryGetProperty("enabled", out enabledEl))
            {
                if (enabledEl.ValueKind is JsonValueKind.True)
                {
                    wantEnabled = true;
                }
                else if (enabledEl.ValueKind is JsonValueKind.False)
                {
                    wantEnabled = false;
                }
                else
                {
                    return ApiResults.Err(ctx, "bad 'enabled' — expected true|false", StatusCodes.Status400BadRequest);
                }
            }

            string? wantDir = null;
            if (body.TryGetProperty("dir", out var dirEl))
            {
                if (dirEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(dirEl.GetString()))
                {
                    return ApiResults.Err(ctx, "bad 'dir' — expected a non-empty path string", StatusCodes.Status400BadRequest);
                }

                wantDir = dirEl.GetString()!.Trim();
            }

            // Apply + persist: dir first (a switch while enabled reloads the catalog in place), then the toggle.
            // GetFullPath rejects strings no path can hold (an embedded NUL in the JSON beats Path's own check) —
            // that is the caller's invalid input, answered 400 with the store and the live dir untouched.
            if (wantDir is not null)
            {
                string fullDir;
                try
                {
                    fullDir = System.IO.Path.GetFullPath(wantDir);
                }
                catch (ArgumentException)
                {
                    return ApiResults.Err(ctx, "bad 'dir' — not a valid path", StatusCodes.Status400BadRequest);
                }

                // spec #315 directory rules: a dir overlapping the data dir or the effective backup dir is refused
                // before SetDir or any settings write — store and live dir untouched.
                if (dl.CheckDir(fullDir) is { } overlap)
                {
                    return ApiResults.Err(ctx, $"bad 'dir' — {overlap}", StatusCodes.Status400BadRequest);
                }

                if (!string.Equals(fullDir, System.IO.Path.GetFullPath(dl.Dir), System.StringComparison.Ordinal))
                {
                    dl.SetDir(wantDir);
                    o.Settings?.Set(SettingsStore.DownloadsDirKey, wantDir);
                }
            }

            if (wantEnabled == true && !dl.Enabled)
            {
                try
                {
                    dl.Enable(); // mints update-sign-key.json when absent, NEVER overwrites; corrupt key → InvalidDataException below
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    return ApiResults.Err(ctx, $"cannot enable downloads: {e.Message}", StatusCodes.Status500InternalServerError);
                }

                o.Settings?.Set(SettingsStore.DownloadsEnabledKey, true);
            }
            else if (wantEnabled == false && dl.Enabled)
            {
                dl.Disable();
                o.Settings?.Set(SettingsStore.DownloadsEnabledKey, false);
            }

            return ApiResults.Ok(ctx, new { enabled = dl.Enabled, dir = dl.Dir });
        });
    }

    private static object SourceView(PublicDownloadsSource src) => new
    {
        publicUrl = src.Stored,
        effectiveBaseUrl = src.EffectiveBaseUrl,
        pinned = src.Pinned,
    };
}
