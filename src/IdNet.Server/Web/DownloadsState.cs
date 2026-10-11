namespace IdNet.Server.Web;

/// <summary>Mutable catalog holder (plan release-upload-web-ui task 03): the ONE instance Program.cs resolves when
/// downloads are enabled, shared by the public endpoint, the admin card AND the registration announcement — so the
/// single-instance-sharing invariant of the one-shot load survives as sharing of a <em>holder</em>. A successful
/// publish/delete calls <see cref="Reload"/>, which re-runs <see cref="DownloadsCatalog.Load"/> (the only Load call
/// site in the server), swaps <see cref="Current"/> and raises <see cref="Changed"/>; readers never take a lock.</summary>
/// <remarks>Thread model: publishes reload on request threads while registrations and requests read — <c>Current</c> is
/// a volatile reference to an immutable snapshot, so a reader sees either the old or the new catalog, never a torn
/// one. Load never throws (missing/corrupt → empty), so Reload cannot leave <c>Current</c> null or stale-fail.</remarks>
public sealed class DownloadsState
{
    private readonly string _downloadsDir;
    private volatile DownloadsCatalog _current;

    /// <summary>Resolves the dir and loads the initial catalog — the single Load every surface then shares.</summary>
    public DownloadsState(string downloadsDir)
    {
        _downloadsDir = downloadsDir;
        _current = DownloadsCatalog.Load(downloadsDir);
    }

    /// <summary>The catalog as of the last load/reload — read per request (announcement, cards, public index).</summary>
    public DownloadsCatalog Current => _current;

    /// <summary>Re-reads the dir from disk, swaps <see cref="Current"/>, then raises <see cref="Changed"/>. Fired by
    /// the <see cref="ReleasePublisher"/> after a successful publish/delete — never after a rejected one.</summary>
    public void Reload()
    {
        _current = DownloadsCatalog.Load(_downloadsDir);
        Changed?.Invoke();
    }

    /// <summary>Raised once per successful reload (publish/delete) — feeds the SSE <c>downloads</c> event so the UI
    /// refetches; subscribers are the per-connection handlers of <c>EventsEndpoint</c>, exactly like the address/backup events.</summary>
    public event Action? Changed;
}
