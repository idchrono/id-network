using System.Text.Json;

namespace IdNet.Server.Dns;

/// <summary>The server's DNS configuration (plan server-controlled-dns): the web UI is the sole source of truth
/// and it persists here (dns.json in the data dir). The server is the single DNS authority for the mesh — when
/// <see cref="Enabled"/> it listens on <see cref="Port"/> and answers <c>*.idnet</c> from the live directory;
/// foreign names go over DoH (<see cref="UseDoh"/>, <see cref="DohUrl"/>) with an optional plain-UDP fallback
/// (<see cref="PlainUpstream"/>, "ip" or "ip:port"), or straight to the plain upstream when DoH is off.</summary>
public sealed record DnsSettings(bool Enabled, int Port, bool UseDoh, string DohUrl, string? PlainUpstream)
{
    public static readonly DnsSettings Defaults = new(Enabled: true, Port: 5353, UseDoh: true, DohUrl: "https://cloudflare-dns.com/dns-query", PlainUpstream: null);
}

/// <summary>Persists <see cref="DnsSettings"/> (dns.json) with the NetworkStore conventions: one lock, atomic
/// temp-file + rename write, load-once at construction. A missing file means <see cref="DnsSettings.Defaults"/>;
/// a corrupt file throws (an operator error that must fail loud at startup, like networks.json). A null path keeps
/// everything in memory (tests).</summary>
public sealed class DnsStore
{
    private readonly object _gate = new();
    private readonly string? _path;
    private DnsSettings _current;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public DnsStore(string? path)
    {
        _path = path;
        lock (_gate)
        {
            if (path is not null && File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<DnsSettings>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException("dns file is empty");
                // The file may hold values the web API would reject (an old hand-edited file) — clamp to the
                // defaults instead of refusing to start: the operator fixes it in the UI, the mesh keeps working.
                _current = Sanitize(s);
            }
            else _current = DnsSettings.Defaults;
        }
    }

    /// <summary>The currently persisted settings (an immutable snapshot).</summary>
    public DnsSettings Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Persist the new settings. Validation is the web API's job — this only writes.</summary>
    public void Save(DnsSettings s)
    {
        lock (_gate)
        {
            _current = s;
            if (_path is null) return;
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json) + "\n");
            File.Move(tmp, _path, overwrite: true); // atomic on POSIX: a crash mid-write can't corrupt the live file
        }
    }

    private static DnsSettings Sanitize(DnsSettings s) => new(
        s.Enabled,
        s.Port is >= 1 and <= 65535 ? s.Port : DnsSettings.Defaults.Port,
        s.UseDoh,
        string.IsNullOrWhiteSpace(s.DohUrl) ? DnsSettings.Defaults.DohUrl : s.DohUrl,
        string.IsNullOrWhiteSpace(s.PlainUpstream) ? null : s.PlainUpstream);
}
