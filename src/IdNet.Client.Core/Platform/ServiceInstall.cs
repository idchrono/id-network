namespace IdNet.Client.Platform;

/// <summary>What the client's <c>install-service</c> verb asks the platform to install (spec #215): the same knobs the
/// deleted <c>scripts/install-service-*</c> took, minus everything dev-only (<c>--bin</c>, <c>--run-as</c>) and minus
/// <c>--web-token</c> — the service generates/persists its own token in a 0600 file (#211).</summary>
public sealed record ServiceInstallOptions
{
    /// <summary>Directory the executable is installed into; null = the platform's canonical default
    /// (<c>/usr/local/bin</c> on Linux/macOS, <c>C:\Program Files\idnet</c> on Windows).</summary>
    public string? Prefix { get; init; }

    /// <summary>Unit/label name override; null = the canonical per-platform name derived from the installed binary.</summary>
    public string? UnitOverride { get; init; }

    /// <summary>Embedded web UI port; null = the UI is disabled (<c>--web off</c>). The default keeps today's 8788.</summary>
    public int? WebPort { get; init; } = 8788;

    /// <summary>Web UI bind address; null/127.0.0.1 = loopback (the shipped default).</summary>
    public string? WebHost { get; init; }

    /// <summary>Optional join link / config file for THIS first install (#205: a later update never re-imports it).</summary>
    public string? Join { get; init; }

    /// <summary>Start the client in the exit-node role.</summary>
    public bool ExitNode { get; init; }

    /// <summary><c>on</c>/<c>off</c> for the unattended auto-update switch; null = leave the persisted file in charge.</summary>
    public string? AutoUpdate { get; init; }

    /// <summary>Reinstall the same version / allow a downgrade.</summary>
    public bool Force { get; init; }

    /// <summary>Print the plan, change nothing.</summary>
    public bool DryRun { get; init; }
}

/// <summary>The <c>uninstall-service</c> knobs.</summary>
public sealed record ServiceUninstallOptions
{
    /// <summary>Directory the executable lives in; null = the platform's canonical default.</summary>
    public string? Prefix { get; init; }

    /// <summary>Unit/label name override; null = the canonical per-platform name.</summary>
    public string? UnitOverride { get; init; }

    /// <summary>Also delete the client's state (profiles, keys, logs) — off by default.</summary>
    public bool PurgeData { get; init; }

    /// <summary>Print the plan, change nothing.</summary>
    public bool DryRun { get; init; }
}

/// <summary>Outcome of an install/uninstall attempt: a non-null <see cref="Error"/> is the actionable failure line
/// (already worded for the terminal); <see cref="Lines"/> is what a successful run prints — the old installers' "done"
/// block, so an operator still sees status/logs/stop/remove hints.</summary>
/// <param name="Error">Null on success.</param>
/// <param name="Lines">Success output, printed verbatim by the CLI.</param>
public sealed record ServiceInstallResult(string? Error, IReadOnlyList<string> Lines)
{
    /// <summary>True when nothing refused the request.</summary>
    public bool Ok => Error is null;

    /// <summary>A failed result carrying one actionable line.</summary>
    public static ServiceInstallResult Fail(string error) => new(error, []);

    /// <summary>A successful result carrying its print-out.</summary>
    public static ServiceInstallResult Success(params string[] lines) => new(null, lines);
}

/// <summary>The client start-up arguments a service install hands the binary — built once so all three platforms write
/// exactly the same shape into a unit, a plist or <c>service-args.json</c> (spec #215: uniform install).</summary>
public static class ServiceInstallArgs
{
    /// <summary>Builds the arguments after the executable: <c>--config</c>, <c>--exit-node</c>, <c>--auto-update</c>,
    /// <c>--web PORT|off</c>, <c>--web-host</c> — the deleted installers' set, in the same order.</summary>
    public static IReadOnlyList<string> Build(ServiceInstallOptions o)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(o.Join))
        {
            args.Add("--config");
            args.Add(o.Join!);
        }

        if (o.ExitNode)
        {
            args.Add("--exit-node");
        }

        if (o.AutoUpdate is { } autoUpdate)
        {
            args.Add("--auto-update");
            args.Add(autoUpdate);
        }

        if (o.WebPort is { } port)
        {
            args.Add("--web");
            args.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            args.Add("--web");
            args.Add("off");
        }

        if (!string.IsNullOrWhiteSpace(o.WebHost) && o.WebHost != "127.0.0.1")
        {
            args.Add("--web-host");
            args.Add(o.WebHost!);
        }

        return args;
    }
}
