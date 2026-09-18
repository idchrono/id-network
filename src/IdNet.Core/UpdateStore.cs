using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Core;

/// <summary>One uploaded client-update artifact — the row in updates.json and the payload of the management UI.
/// Metadata only: the bytes live in <c>&lt;data&gt;/updates/&lt;id&gt;_&lt;fileName&gt;</c> (or in memory when the
/// store was constructed without a data dir, i.e. tests). NOT a wire message — nodes only ever see
/// <see cref="UpdateOffer"/>, which the server derives from this.</summary>
public sealed record UpdateInfo(string Id, string Platform, string Version, string FileName, long Size, string Sha256, DateTime UploadedAtUtc);

/// <summary>Management plane for client-update artifacts (the web UI's "client updates" section): upload, list,
/// delete. The wire side (what registering clients see) is <see cref="IUpdateSource"/>.</summary>
public interface IUpdateAdmin
{
    /// <summary>Upload an artifact. Computes size + SHA-256 while copying, stores the file, persists the manifest.
    /// Throws ArgumentException on a bad platform/version, an over-limit size, or a duplicate (platform, version).</summary>
    UpdateInfo Add(string platform, string version, string fileName, Stream data);

    IReadOnlyList<UpdateInfo> List();

    /// <summary>Delete an artifact (file + manifest row). False when unknown.</summary>
    bool Remove(string id);
}

/// <summary>The server's read side for the control plane: offer a newer build at registration
/// (<see cref="LatestNewer"/>) and stream an artifact on request (<see cref="OpenRead"/>). Implemented by
/// <see cref="UpdateStore"/>; CoordinationServer takes this so tests can stub it.</summary>
public interface IUpdateSource
{
    /// <summary>The latest uploaded artifact for a platform by <see cref="AppVersion.Compare"/> order, or null.</summary>
    UpdateInfo? Latest(string platform);

    /// <summary>The latest artifact for a platform when it is NEWER than <paramref name="currentVersion"/>
    /// (null/empty current = always newer), else null — the value Registered.LatestUpdate carries.</summary>
    UpdateInfo? LatestNewer(string platform, string? currentVersion);

    UpdateInfo? Find(string id); // null = unknown id -> the caller answers UpdateError

    /// <summary>Opens the artifact's bytes for streaming. Throws KeyNotFoundException on an unknown id; the
    /// caller owns the returned stream.</summary>
    Stream OpenRead(string id);
}

/// <summary>Persisted registry of client-update artifacts (the updates.json file) plus the artifact files next to
/// it. Mirrors <see cref="ClientStore"/>: one lock, atomic tmp+move manifest rewrites when a data dir was given
/// (null data dir = in-memory only, for tests). A build is (platform, version) — uploading the same pair twice is
/// rejected (delete first), so an operator can always see exactly what each platform would be offered.</summary>
public sealed class UpdateStore : IUpdateAdmin, IUpdateSource
{
    /// <summary>Hard upload limit: a single-file client binary or APK is tens of MB, never GBs.</summary>
    public const long MaxArtifactBytes = 512L * 1024 * 1024;

    /// <summary>Platforms the build pipeline produces (and clients report in Register.Platform). Kept open-ended
    /// in the wire (any string) but validated here so a typo can't create an artifact nobody can ever match.</summary>
    public static readonly string[] Platforms = ["android", "darwin", "linux", "windows"];

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Platform { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        public DateTime UploadedAtUtc { get; set; }
        // In-memory convenience view; never persisted as an object — the file stores the flat row.
        [JsonIgnore] public UpdateInfo Info => new(Id, Platform, Version, FileName, Size, Sha256, UploadedAtUtc);
    }

    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private readonly string? _dataDir;          // null = in-memory (tests)
    private readonly string? _filesDir;         // <data>/updates
    private readonly Dictionary<string, byte[]> _memFiles = new(); // in-memory artifact bytes (tests)

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <param name="dataDir">Where to persist: updates.json + an updates/ file dir (the server's data dir).
    /// null keeps everything in memory (tests).</param>
    public UpdateStore(string? dataDir)
    {
        if (dataDir is not null)
        {
            _dataDir = dataDir;
            _filesDir = Path.Combine(dataDir, "updates");
            Directory.CreateDirectory(_filesDir);
            var manifest = Path.Combine(dataDir, "updates.json");
            lock (_gate)
            {
                if (File.Exists(manifest))
                {
                    var file = JsonSerializer.Deserialize<StoredFile>(File.ReadAllText(manifest), Json) ?? throw new InvalidDataException("updates file is empty");
                    _rows.AddRange(file.Updates);
                }
                ValidateAllLocked();
            }
        }
    }

    // ---- IUpdateAdmin ------------------------------------------------------------------

    public UpdateInfo Add(string platform, string version, string fileName, Stream data)
    {
        platform = (platform ?? "").Trim().ToLowerInvariant();
        if (!Platforms.Contains(platform))
            throw new ArgumentException($"unknown platform '{platform}' (want one of: {string.Join(", ", Platforms)})");
        version = (version ?? "").Trim();
        if (version.Length is < 1 or > 64 || version.Any(c => !char.IsLetterOrDigit(c) && c is not '.' and not '-' and not '+'))
            throw new ArgumentException("'version' must be 1..64 chars of letters, digits, '.', '-' or '+' (the build stamp)");
        fileName = Path.GetFileName(fileName ?? "") ?? ""; // display-only; never trust a path from the uploader
        if (fileName.Length == 0) fileName = "artifact";

        lock (_gate)
        {
            var dup = _rows.FirstOrDefault(r => r.Platform == platform && r.Version == version);
            if (dup is not null)
                throw new ArgumentException($"an update for {platform} version {version} already exists ({dup.Id}) — delete it first");

            var id = NewIdLocked();
            var hash = SHA256.Create();
            long size = 0;
            try
            {
                if (_dataDir is null)
                {
                    using var ms = new MemoryStream();
                    CopyHashed(data, ms, hash, ref size);
                    _memFiles[id] = ms.ToArray();
                }
                else
                {
                    var tmp = Path.Combine(_filesDir!, id + ".tmp");
                    try
                    {
                        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                            CopyHashed(data, fs, hash, ref size);
                        File.Move(tmp, Path.Combine(_filesDir!, id + "_" + fileName), overwrite: false); // atomic: a crash leaves no half-file registered
                    }
                    catch { try { File.Delete(tmp); } catch { /* already gone */ } throw; }
                }
            }
            catch { _memFiles.Remove(id); throw; }

            var row = new Row
            {
                Id = id, Platform = platform, Version = version, FileName = fileName,
                Size = size, Sha256 = Convert.ToHexString(hash.Hash!).ToLowerInvariant(), UploadedAtUtc = DateTime.UtcNow,
            };
            _rows.Add(row);
            PersistLocked();
            return row.Info;
        }
    }

    public IReadOnlyList<UpdateInfo> List()
    {
        lock (_gate) return _rows.Select(r => r.Info).ToArray();
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var i = _rows.FindIndex(r => r.Id == id);
            if (i < 0) return false;
            var r = _rows[i];
            _rows.RemoveAt(i);
            if (_dataDir is null)
            {
                _memFiles.Remove(id);
            }
            else
            {
                try { File.Delete(Path.Combine(_filesDir!, r.Id + "_" + r.FileName)); }
                catch { /* the file may already be gone; the manifest row is what matters */ }
            }
            PersistLocked();
            return true;
        }
    }

    // ---- IUpdateSource -----------------------------------------------------------------

    public UpdateInfo? Latest(string platform)
    {
        var p = (platform ?? "").ToLowerInvariant();
        lock (_gate)
        {
            UpdateInfo? best = null;
            foreach (var r in _rows)
                if (r.Platform == p && (best is null || AppVersion.Compare(r.Version, best.Version) > 0))
                    best = r.Info;
            return best;
        }
    }

    public UpdateInfo? LatestNewer(string platform, string? currentVersion)
    {
        var latest = Latest(platform);
        return latest is not null && AppVersion.Compare(latest.Version, currentVersion) > 0 ? latest : null;
    }

    public UpdateInfo? Find(string id)
    {
        lock (_gate) return _rows.FirstOrDefault(r => r.Id == id)?.Info;
    }

    public Stream OpenRead(string id)
    {
        lock (_gate)
        {
            if (_rows.FirstOrDefault(r => r.Id == id) is not { } r)
                throw new KeyNotFoundException($"unknown update '{id}'");
            if (_dataDir is null)
                return new MemoryStream(_memFiles[id], writable: false);
            var path = Path.Combine(_filesDir!, r.Id + "_" + r.FileName);
            if (!File.Exists(path)) throw new InvalidDataException($"update file missing: {path}");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        }
    }

    // ---- internals (callers hold _gate unless noted) ------------------------------------

    private sealed class StoredFile { public List<Row> Updates { get; set; } = []; }

    private string NewIdLocked()
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var id = "u-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant(); // "u-" + 6 hex
            if (_rows.All(r => r.Id != id)) return id;
        }
        throw new InvalidOperationException("could not allocate a unique update id");
    }

    /// <summary>Copy + hash in one pass, enforcing the size cap as we go (a huge upload must not fill the disk).</summary>
    private static void CopyHashed(Stream src, Stream dst, SHA256 hash, ref long size)
    {
        var buf = new byte[256 * 1024];
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            size += n;
            if (size > MaxArtifactBytes)
                throw new ArgumentException($"artifact is larger than the {MaxArtifactBytes / (1024 * 1024)} MB limit");
            dst.Write(buf, 0, n);
            hash.TransformBlock(buf, 0, n, null!, 0);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
    }

    private void ValidateAllLocked()
    {
        var seenIds = new HashSet<string>();
        foreach (var r in _rows)
        {
            if (!seenIds.Add(r.Id)) throw new InvalidDataException($"updates file: duplicate update id '{r.Id}'");
            if (!Platforms.Contains(r.Platform)) throw new InvalidDataException($"updates file: unknown platform '{r.Platform}'");
            if (r.Version.Length is < 1 or > 64) throw new InvalidDataException($"updates file: bad version for '{r.Id}'");
            if (Convert.FromHexString(r.Sha256).Length != 32) throw new InvalidDataException($"updates file: bad sha256 for '{r.Id}'");
            if (r.Size < 0) throw new InvalidDataException($"updates file: negative size for '{r.Id}'");
        }
    }

    private void PersistLocked()
    {
        if (_dataDir is null) return;
        var manifest = Path.Combine(_dataDir, "updates.json");
        var tmp = manifest + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new StoredFile { Updates = [.. _rows] }, Json) + "\n");
        File.Move(tmp, manifest, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
    }
}
