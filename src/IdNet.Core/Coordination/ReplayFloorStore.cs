using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Core.Crypto;
using IdNet.Core.Install;

namespace IdNet.Core.Coordination;

/// <summary>The per-node handshake replay table on disk (spec #637): one JSON document at `<data>/replay-floor.json`,
/// shape `{ "&lt;nodeIdHex&gt;": { "floor": "&lt;tai64n-hex&gt;", "seen": ["&lt;tai64n-hex&gt;", …] } }`, written through
/// <see cref="ServiceFiles.WriteSecretFile"/> (0600, atomic tmp+move — the <c>ServerKeyStore</c>/<c>ClientStore</c>
/// pattern). The coordination server loads it at startup — before the control port accepts — seeds its in-memory
/// <see cref="Tai64NReplayFloor"/> tables from it, marks a node dirty on every admission and flushes the dirty
/// marks on a throttle (plus once on clean shutdown); the file is always written FROM the live tables, never merged
/// with an older document, and pruned on save (stamps at or older than <c>floor − window</c> dropped — the window
/// rule refuses them anyway). Load-tolerant like its sibling stores (the <c>SettingsStore</c> #412 pattern): a missing
/// file is an empty table; an unreadable or corrupt one is quarantined to `<path>.corrupt` and read as empty — never
/// a startup refusal. Not the live membership: a restart still forces re-registration (unchanged semantics).</summary>
public sealed class ReplayFloorStore
{
    /// <summary>The file name under the data dir.</summary>
    public const string FileName = "replay-floor.json";

    /// <summary>The default flush throttle (#637): how often the dirty stamps ride to disk while the server runs —
    /// seconds, not per admission (a write per handshake is write amplification for no security gain). The
    /// coordination server exposes it as <c>ReplayFlushInterval</c>; the clean-shutdown flush rides regardless.</summary>
    public static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions DiskJson = new() { WriteIndented = true }; // the human-readable style of networks.json / settings.json

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Action<string, string> _writer;
    private readonly Dictionary<string, Tai64NReplayFloor> _loaded;
    private readonly HashSet<string> _dirty = [];
    private string? _pending; // the last serialized snapshot that owes a write: replaced by a newer one, cleared only on a successful write

    private ReplayFloorStore(string path, Dictionary<string, Tai64NReplayFloor> loaded, bool recovered, Action<string, string>? writer)
    {
        _path = path;
        _loaded = loaded;
        RecoveredFromCorruptFile = recovered;
        _writer = writer ?? ServiceFiles.WriteSecretFile; // the #637 write-counter seam: a test counts writes through it, production keeps the secret writer
    }

    /// <summary>True when <see cref="Open"/> found bytes it could not read as a replay-floor document: the table
    /// started empty and the bad file was moved to `<path>.corrupt`. The host surfaces this once at startup (the
    /// coordination server Warns through its log channel).</summary>
    public bool RecoveredFromCorruptFile { get; }

    /// <summary>The document's path — what the flush writes and the quarantine preserves.</summary>
    public string Path => _path;

    /// <summary>Loads the document at `path`: a missing file simply means an empty table. An unreadable or corrupt
    /// one also reads as empty instead of throwing — a restart must never be bricked over this file — but its bytes
    /// are NOT silently destroyed: they are renamed to `<path>.corrupt` right away, so forensics survive and the next
    /// atomic save can never overwrite the evidence (the <c>SettingsStore</c> #412 pattern, stance for stance). A
    /// document of the wrong shape — a valid JSON value that is not the pinned object-of-tables — counts as corrupt
    /// just the same: a partially trusted table would reopen replay windows the file claims are closed.</summary>
    /// <param name="writer">The write seam (<paramref name="path"/> , content): defaults to
    /// <see cref="ServiceFiles.WriteSecretFile"/> — 0600, atomic. A test injects a counter around it.</param>
    public static ReplayFloorStore Open(string path, Action<string, string>? writer = null)
    {
        var loaded = new Dictionary<string, Tai64NReplayFloor>();
        var recovered = false;
        try
        {
            if (File.Exists(path))
            {
                var root = JsonNode.Parse(File.ReadAllText(path));
                if (root is not JsonObject obj)
                {
                    throw new InvalidDataException("not a JSON object"); // valid JSON of the wrong shape counts as corrupt just the same
                }

                foreach (var (nodeIdHex, node) in obj)
                {
                    if (node is not JsonObject entry)
                    {
                        throw new InvalidDataException($"the table of node '{nodeIdHex}' is not an object");
                    }

                    var floor = DecodeStamp(entry["floor"]);
                    if (entry["seen"] is not JsonArray stamps)
                    {
                        throw new InvalidDataException($"the table of node '{nodeIdHex}' has no seen list");
                    }

                    var seen = new List<byte[]>();
                    foreach (var stamp in stamps)
                    {
                        if (stamp is null)
                        {
                            throw new InvalidDataException($"the seen list of node '{nodeIdHex}' holds a null");
                        }

                        seen.Add(DecodeStamp(stamp));
                    }

                    loaded[nodeIdHex] = new Tai64NReplayFloor(floor, seen);
                }
            }
        }
        // note: File.ReadAllText decodes leniently, so even undecodable bytes arrive as junk chars that fail the parse above.
        // A permission-denied read (wrong owner, restrictive ACL/mode) is UnauthorizedAccessException, not an IOException, and is
        // just as "unreadable" — it takes the same path instead of escaping and bricking the restart
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            recovered = true;
            loaded.Clear();
            TryPreserveCorrupt(path);
        }

        return new ReplayFloorStore(path, loaded, recovered, writer);
    }

    /// <summary>Hands the loaded tables to the coordination server's live table at construction: the server owns them
    /// from there on (admissions advance them under its gate) and every flush serializes them back — the store keeps
    /// the references only as the record of what it loaded.</summary>
    internal void Seed(Dictionary<string, Tai64NReplayFloor> target)
    {
        foreach (var (nodeIdHex, table) in _loaded)
        {
            target[nodeIdHex] = table;
        }
    }

    /// <summary>Marks a node's table dirty after an admission changed it: the mark is what owes the next flush a
    /// write — the admission itself never touches the disk (the throttle's whole point).</summary>
    internal void MarkDirty(string nodeIdHex)
    {
        lock (_gate)
        {
            _dirty.Add(nodeIdHex);
        }
    }

    /// <summary>One flush pass, first half: with any node dirty (or a previous write still owed), serializes the
    /// WHOLE live document — pruned view — and records it as the snapshot that owes a write; with nothing dirty
    /// this is null (a no-op pass). The caller holds the coordination gate, so the tables are stable while they
    /// are read (a <see cref="Tai64NReplayFloor"/> is not thread-safe); marks made before the snapshot are cleared
    /// with it — admissions after it re-mark and the next pass carries them.</summary>
    internal string? SnapshotIfDirty(IReadOnlyDictionary<string, Tai64NReplayFloor> live)
    {
        lock (_gate)
        {
            if (_dirty.Count == 0 && _pending is null)
            {
                return null; // nothing admitted since the last successful write
            }

            var json = Serialize(live);
            _pending = json;
            _dirty.Clear(); // the snapshot carries every mark made before this point
            return json;
        }
    }

    /// <summary>One flush pass, second half: writes the snapshot <see cref="SnapshotIfDirty"/> produced — outside
    /// any lock, so a slow disk stalls neither admission nor the registry (the #432 stance). A failed write keeps
    /// the snapshot owed: memory stays authoritative and the next pass retries the whole document.</summary>
    internal void WriteSnapshot(string? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        try
        {
            _writer(_path, snapshot);
        }
        catch
        {
            return; // disk problem — the snapshot stays owed; the next pass retries
        }

        lock (_gate)
        {
            if (_pending == snapshot)
            {
                _pending = null; // a newer snapshot may have replaced it — that one stays owed
            }
        }
    }

    // ---- internals ---------------------------------------------------------------------------------------------

    /// <summary>The whole document from the live tables: every node's floor plus its seen stamps as lowercase
    /// TAI64N hex, pruned on save — a stamp at or older than <c>floor − window</c> is dropped (the windowed
    /// comparison refuses it anyway, so the prune never reopens a replay). The floor itself is always kept.</summary>
    private static string Serialize(IReadOnlyDictionary<string, Tai64NReplayFloor> live)
    {
        var doc = new JsonObject();
        foreach (var (nodeIdHex, table) in live)
        {
            var entry = new JsonObject { ["floor"] = Hex(table.Floor) };
            var seen = new JsonArray();
            var floorDecodes = Tai64N.TryDecode(table.Floor, out var floorUtc); // the floor always decodes — admission checked it; a hand-edited one that does not keeps every stamp
            foreach (var stamp in table.Seen)
            {
                if (floorDecodes && Tai64N.TryDecode(stamp, out var utc) && floorUtc - utc >= Tai64N.MaxFutureSkew)
                {
                    continue; // left the window: dead weight the admission rule refuses anyway
                }

                seen.Add(Hex(stamp));
            }

            entry["seen"] = seen;
            doc[nodeIdHex] = entry;
        }

        return doc.ToJsonString(DiskJson) + "\n";
    }

    private static string Hex(ReadOnlySpan<byte> stamp) => Convert.ToHexString(stamp).ToLowerInvariant();

    private static byte[] DecodeStamp(JsonNode? node)
    {
        if (node is not JsonValue { } value || !value.TryGetValue<string>(out var hex))
        {
            throw new InvalidDataException("a stamp is not a string");
        }

        var bytes = Convert.FromHexString(hex); // FormatException on a non-hex string: the document is corrupt
        if (bytes.Length != Tai64N.Length)
        {
            throw new InvalidDataException($"a stamp is {bytes.Length} bytes — TAI64N stamps are {Tai64N.Length}");
        }

        return bytes;
    }

    private static void TryPreserveCorrupt(string path)
    {
        try
        {
            File.Move(path, path + ".corrupt", overwrite: true); // best effort: forensics are nice-to-have, the restart is not
        }
        catch (Exception) { /* unwritable directory or vanished file — the empty table stands either way */ }
    }
}
