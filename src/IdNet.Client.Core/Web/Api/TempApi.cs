namespace IdNet.Client.Web.Api;

/// <summary>The temporary-files area (spec #237 S3): GET /api/temp renders the app's <c>TempFiles</c> inventory —
/// totals plus one row per debris class (id, label, root, bytes, count; the classes the client declares: downloaded
/// update artifacts, crashed-update binaries next to the exe, abandoned <c>*.tmp</c> settings writes) — and
/// POST /api/temp/clean reclaims the exact selection the report listed: the same scanner pass, live work (in-flight
/// downloads, the staged artifact) already skipped by the sources. What refuses deletion — another user's file under a
/// shared temp, the running image parked as <c>&lt;exe&gt;.old</c> — is reported per entry in <c>failed</c>, never
/// thrown. Both routes are pure disk walks: no gate, no background task; the SPA loads the panel on open and refreshes
/// it after a clean, it never polls. Auth is inherited from the host adapter like every other registry route.</summary>
internal static class TempApi
{
    /// <summary>This area's routes in their registration order (report first, then clean).</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // GET /api/temp — the panel's opener: { totalBytes, totalCount, items: [{ id, label, root, bytes, count }] }.
        // An empty items list means nothing to show AND nothing to clean — one selection drives both (S2 scanner).
        new("GET", "/api/temp", (_, app) =>
        {
            var report = app.TempFiles.Inspect();
            return Task.FromResult(ApiResponse.Ok(new
            {
                totalBytes = report.TotalBytes,
                totalCount = report.TotalCount,
                items = report.Items.Select(i => new { id = i.Id, label = i.Label, root = i.Root, bytes = i.Bytes, count = i.Count }).ToList(),
            }));
        }),

        // POST /api/temp/clean — { freedBytes, removed, failed: [{ path, error }] } over the very entries the report
        // counted; freedBytes uses the selection-time sizes, failed lists what stayed and why.
        new("POST", "/api/temp/clean", (_, app) =>
        {
            var result = app.TempFiles.Clean();
            return Task.FromResult(ApiResponse.Ok(new
            {
                freedBytes = result.FreedBytes,
                removed = result.Removed,
                failed = result.Failed.Select(f => new { path = f.Path, error = f.Error }).ToList(),
            }));
        }),
    ];
}
