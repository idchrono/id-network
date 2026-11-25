using System.Text.Json;
using IdNet.Core.Updates;
using IdNet.Server.Logging;

namespace IdNet.Server.Web;

/// <summary>Read-only view of a downloads dir for client artifacts (plan client-auto-update): the root manifest cross-checked against what is actually on disk. Feeds both the public /downloads endpoint and the admin GET /api/downloads — deliberately free of ASP.NET so tests can drive it directly from a temp dir.</summary>
/// <remarks>Versions are exposed newest-first by stamp name (stamps are lexicographically sortable). Latest resolution: manifest.Latest wins when that version survives the disk cross-check; otherwise the catalog falls back to the newest surviving stamp. A missing/corrupt manifest or an unreadable dir yields an empty catalog — Load never throws.</remarks>
public sealed class DownloadsCatalog
{
    private static readonly DownloadsCatalog Empty = new(Array.Empty<DownloadVersionEntry>(), null);

    /// <summary>No published versions survived (no dir, no manifest, corrupt manifest, nothing on disk).</summary>
    public bool IsEmpty => Versions.Count == 0;

    /// <summary>Versions newest-first by stamp name. Only entries whose version dir exists and artifacts that exist as files — the rest of the manifest is dropped.</summary>
    public IReadOnlyList<DownloadVersionEntry> Versions { get; }

    /// <summary>The release to offer for updates (see class docs for the rule), or null when nothing is published.</summary>
    public DownloadVersionEntry? Latest { get; }

    private DownloadsCatalog(IReadOnlyList<DownloadVersionEntry> versions, DownloadVersionEntry? latest)
    {
        Versions = versions;
        Latest = latest;
    }

    /// <summary>Scans the downloads dir. Missing/corrupt manifest or unreadable dir → empty catalog — never throws.
    /// Spec #278: the whole body sits under a catch-all because boot constructs the catalog OUTSIDE any try/catch —
    /// any shape a hand-edited manifest takes must degrade to empty, never kill or boot-loop the process.</summary>
    public static DownloadsCatalog Load(string downloadsDir)
    {
        try
        {
            return LoadCore(downloadsDir);
        }
        catch (Exception e)
        {
            ServerLog.Warn($"downloads: catalog scan failed — {e.Message}; serving an empty catalog");
            return Empty;
        }
    }

    /// <summary><see cref="Load"/> without the Warn — the public artifact route's per-request fallback (spec #315). That path
    /// runs on every unlisted anonymous request, so a scan failure (e.g. an unreadable manifest.json) must not write a log
    /// line per request; the watcher-driven <see cref="Load"/> still reports it. Never throws.</summary>
    internal static DownloadsCatalog LoadQuiet(string downloadsDir)
    {
        try
        {
            return LoadCore(downloadsDir);
        }
        catch (Exception)
        {
            return Empty;
        }
    }

    private static DownloadsCatalog LoadCore(string downloadsDir)
    {
        var manifest = TryReadManifest(downloadsDir);
        if (manifest is null)
        {
            return Empty;
        }

        // Newest first by stamp name: stamps are lexicographically sortable, so ordinal order IS chronological.
        // Spec #278: System.Text.Json surfaces null items and null lists silently — filter before touching the entry.
        var effective = new List<DownloadVersionEntry>();
        foreach (var entry in (manifest.Versions ?? []).Where(v => v is not null).OrderByDescending(v => v!.Version, StringComparer.Ordinal))
        {
            if (!IsSafeName(entry.Version) || !Directory.Exists(Path.Combine(downloadsDir, entry.Version)))
            {
                continue; // listed but absent on disk → not part of the effective catalog
            }

            var artifacts = new List<DownloadArtifact>();
            foreach (var a in entry.Artifacts ?? [])
            {
                if (a is null || !IsSafeName(a.File))
                {
                    continue;
                }

                try
                {
                    if (File.Exists(Path.Combine(downloadsDir, entry.Version, a.File)))
                    {
                        artifacts.Add(a); // sha256/size are surfaced verbatim from the manifest — not recomputed here
                    }
                }
                catch (IOException)
                {
                    // unreadable dir → treat the artifact as absent rather than fail the whole scan
                }
            }

            if (artifacts.Count > 0)
            {
                effective.Add(new DownloadVersionEntry { Version = entry.Version, Artifacts = artifacts });
            }
        }

        if (effective.Count == 0)
        {
            return Empty;
        }

        // Latest: manifest.Latest wins when that version survived the cross-check; otherwise fall back to newest stamp.
        DownloadVersionEntry? latest = null;
        if (!string.IsNullOrEmpty(manifest.Latest))
        {
            foreach (var v in effective)
            {
                if (v.Version == manifest.Latest)
                {
                    latest = v;
                    break;
                }
            }
        }

        return new DownloadsCatalog(effective, latest ?? effective[0]);
    }

    /// <summary>Reads and parses the root manifest. Null when the dir/file is missing or unreadable, or the document is corrupt.</summary>
    private static DownloadsManifest? TryReadManifest(string downloadsDir)
    {
        if (string.IsNullOrWhiteSpace(downloadsDir))
        {
            return null;
        }

        try
        {
            var path = Path.Combine(downloadsDir, "manifest.json");
            if (!File.Exists(path))
            {
                return null; // no manifest → nothing published yet
            }

            return DownloadsManifest.Parse(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return null; // unreadable dir/file → empty catalog rather than a crash at startup/endpoint time
        }
        catch (JsonException)
        {
            return null; // corrupt manifest (bad JSON or missing required fields) → same degradation
        }
    }

    /// <summary>Manifest names are untrusted input — a corrupt or hostile manifest must not be able to point outside the downloads dir. A usable name is one that cannot contain path separators, traversal segments, or other invalid file-name characters. Shared with <see cref="ReleasePublisher"/> for its upload whitelist.</summary>
    public static bool IsSafeName(string name) =>
        !string.IsNullOrEmpty(name) &&
        name != "." &&
        name != ".." &&
        name.IndexOf('/') < 0 &&
        name.IndexOf('\\') < 0 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
