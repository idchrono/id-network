using System.Text.Json;
using IdNet.Server.Backup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The /api/backups area (plan container-deploy): the whole management surface of the in-server backup
/// service — configure (enabled / interval / retention / spec #638 opt-in passphrase encryption), create now (the
/// create request carries the optional passphrase field), list, download, delete. A backup is a FULL
/// CREDENTIAL DUMP (the server static key + all client records): every response here is Bearer-gated and downloads
/// are no-store.</summary>
internal static class BackupsEndpoints
{
    // Partial backup config: nulls keep the current values; the service throws ArgumentException out of range,
    // which the endpoint maps to 400. The encryption block is the spec #638 opt-in setting (enabled + KDF
    // iterations, floor 600 000) — the PASSPHRASE never rides it: it comes with the create request only.
    private sealed record BackupConfigBody(bool? Enabled, int? IntervalHours, int? Keep, string? Directory, BackupEncryptionBody? Encryption);
    private sealed record BackupEncryptionBody(bool? Enabled, int? Iterations);

    // Spec #638: the create request's optional passphrase — the web UI's Backups-card field. It rides this JSON
    // body only (never a query parameter, never a log line, never argv); the IDNET_BACKUP_PASSPHRASE env seam
    // answers when the field is absent. A missing or malformed body reads as "no passphrase" — the env seam may
    // still answer, and the service's 400 names the real reason when nothing does.
    private sealed record CreateBackupBody(string? Passphrase);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/backups", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Backups is not { } b)
            {
                return ApiResults.Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            // #412: directoryProblem is additive — null (omitted by the serializer's null-ignoring contract) while the
            // effective backup dir is fine; the operator text when a configured dir is missing or unmarked.
            return ApiResults.Ok(ctx, new { config = b.Config, running = b.Running, backups = b.List(), directoryProblem = b.DirectoryProblem });
        });

        app.MapPatch("/api/backups/config", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Backups is not { } b)
            {
                return ApiResults.Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            BackupConfigBody? body;
            try { body = await ctx.Request.ReadFromJsonAsync<BackupConfigBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; } // missing Content-Type reads as "no body" → the existing 400 below, not a 500
            if (body is null)
            {
                return ApiResults.Err(ctx, "a JSON body with the backup settings is required", StatusCodes.Status400BadRequest);
            }

            try { return ApiResults.Ok(ctx, new { config = b.UpdateConfig(body.Enabled, body.IntervalHours, body.Keep, body.Directory, body.Encryption is null ? null : new BackupEncryptionPatch(body.Encryption.Enabled, body.Encryption.Iterations)) }); }
            catch (ArgumentException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }
        });

        // Create now: blocks until the snapshot is done (201 with the row) or 409 while one is already running
        // (the single-flight gate), when the persisted backup dir breaks the directory rules (spec #315), when the
        // configured backup dir is unavailable — missing or unmarked, an unmounted disk (#412), or — spec #638 —
        // when encryption is enabled and no passphrase was supplied (400, nothing written). Large data dirs take a
        // while — the UI keeps its button disabled for the round trip.
        app.MapPost("/api/backups", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Backups is not { } b)
            {
                return ApiResults.Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            if (b.Running)
            {
                return ApiResults.Err(ctx, "a backup is already running", StatusCodes.Status409Conflict);
            }

            // spec #638: the passphrase rides this request's JSON body only — never logged (the body is not a log
            // source), never argv. A bodyless request (no Content-Type, empty stream) or a malformed one reads as
            // "no passphrase": the env seam may still answer, and the service's 400 names the real reason then.
            CreateBackupBody? body = null;
            try { body = await ctx.Request.ReadFromJsonAsync<CreateBackupBody>(ApiResults.Json); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { body = null; }

            try { return ApiResults.Ok(ctx, new { backup = await b.CreateAsync(ctx.RequestAborted, body?.Passphrase) }, StatusCodes.Status201Created); }
            catch (InvalidOperationException) { return ApiResults.Err(ctx, "a backup is already running", StatusCodes.Status409Conflict); }
            catch (BackupDirectoryRejectedException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status409Conflict); } // spec #315 / #412: a persisted backup dir the directory rules forbid, or an unavailable one — nothing was written; any other failure stays a 500
            catch (BackupPassphraseRequiredException e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); } // spec #638: encryption on, no passphrase anywhere — the run refused before any write; any other failure stays a 500
            catch (OperationCanceledException) { throw; } // client went away — ASP.NET handles the abort
        });

        app.MapGet("/api/backups/{fileName}", (HttpContext ctx, string fileName) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Backups is not { } b)
            {
                return ApiResults.Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            if (b.Find(fileName) is not { } info)
            {
                return ApiResults.Err(ctx, $"unknown backup '{fileName}'", StatusCodes.Status404NotFound);
            }

            ctx.Response.Headers.CacheControl = "no-store"; // a credential dump must never sit in a cache
            // The fileName is server-generated (idnet-backup-<digits>.tar.gz[.idnetenc]) — safe to quote verbatim.
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{info.FileName}\"";
            // spec #638: the extension carries the format — a sealed .idnetenc archive is not gzip to the wire;
            // a plaintext one keeps today's application/gzip byte-for-byte.
            var contentType = info.FileName.EndsWith(EncryptedBackupArchive.FileSuffix, StringComparison.Ordinal) ? "application/octet-stream" : "application/gzip";
            return Results.File(
                new FileStream(Path.Combine(b.EffectiveDirectoryPath, info.FileName), FileMode.Open, FileAccess.Read, FileShare.Read), // #412: the side-effect-free path — a download never creates the backup dir
                contentType);
        });

        app.MapDelete("/api/backups/{fileName}", (HttpContext ctx, string fileName) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            if (o.Backups is not { } b)
            {
                return ApiResults.Err(ctx, "backups are not wired on this server", StatusCodes.Status503ServiceUnavailable);
            }

            return b.Delete(fileName) ? Results.NoContent() : ApiResults.Err(ctx, $"unknown backup '{fileName}'", StatusCodes.Status404NotFound);
        });
    }
}
