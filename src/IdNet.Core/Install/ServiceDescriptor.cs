namespace IdNet.Core.Install;

/// <summary>Platform-neutral description of a long-running idnet service — the ONE input both renderers take, so the
/// client and the server build their systemd unit / LaunchDaemon from the same shape (spec #215: "one uniform
/// install model"). Fields a renderer does not use are simply ignored (launchd fields for a systemd unit and vice
/// versa), which keeps the two installers honest about what they actually configure.</summary>
/// <remarks>No long-lived token or other secret belongs here: #211 closed the "admin token parked in a 0644 plist / argv"
/// leak, and the installers persist the client's token in its own 0600 file instead. The one exception is the transient
/// <c>--config</c> join link of a first service install (#205) — a single-use, 10-minute-TTL token: the artifact that
/// renders it is created 0600 / SYSTEM+Administrators-only and the argument is scrubbed after the first successful
/// bootstrap import (#277), so it never sits world-readable.</remarks>
public sealed record ServiceDescriptor
{
    /// <summary>Unit / LaunchDaemon label / SCM service name (e.g. <c>idnet-client-linux</c>, <c>network.idnet.mac</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Human description — systemd <c>Description=</c>; launchd carries no equivalent.</summary>
    public required string Description { get; init; }

    /// <summary>Absolute path of the installed executable.</summary>
    public required string ExecPath { get; init; }

    /// <summary>The arguments after the executable (the client's <c>--web</c>, the server's <c>--tcp …</c>).</summary>
    public IReadOnlyList<string> ExecArgs { get; init; } = [];

    /// <summary>Run-as user (systemd <c>User=</c>; root for the desktop client, the service account for the server).</summary>
    public string User { get; init; } = "root";

    /// <summary>Run-as group (systemd <c>Group=</c>).</summary>
    public string Group { get; init; } = "root";

    /// <summary>Literal <c>Environment=</c> lines (already <c>K=V</c>).</summary>
    public IReadOnlyList<string> Environment { get; init; } = [];

    /// <summary>Optional <c>EnvironmentFile=</c> path — rendered with the <c>-</c> prefix so a missing file never blocks a start.</summary>
    public string? EnvironmentFile { get; init; }

    /// <summary><c>Wants=</c> targets.</summary>
    public IReadOnlyList<string> Wants { get; init; } = ["network-online.target"];

    /// <summary><c>After=</c> targets.</summary>
    public IReadOnlyList<string> After { get; init; } = ["network-online.target", "network.target"];

    /// <summary>systemd <c>Restart=</c>.</summary>
    public string Restart { get; init; } = "always";

    /// <summary>systemd <c>RestartSec=</c>.</summary>
    public int RestartSec { get; init; } = 3;

    /// <summary>Optional <c>AmbientCapabilities=</c> (the server node needs <c>CAP_NET_ADMIN</c>).</summary>
    public string? AmbientCapabilities { get; init; }

    /// <summary>Optional <c>CapabilityBoundingSet=</c> (paired with <see cref="AmbientCapabilities"/>).</summary>
    public string? CapabilityBoundingSet { get; init; }

    /// <summary>Optional <c>DeviceAllow=</c> (e.g. <c>/dev/net/tun rw</c>).</summary>
    public string? DeviceAllow { get; init; }

    /// <summary>Render <c>NoNewPrivileges=true</c>.</summary>
    public bool NoNewPrivileges { get; init; }

    /// <summary>Render <c>ProtectSystem=full</c>.</summary>
    public bool ProtectSystemFull { get; init; }

    /// <summary>Render <c>ProtectHome=true</c>.</summary>
    public bool ProtectHome { get; init; }

    /// <summary>Optional <c>ReadWritePaths=</c> (spec #461: the root server unit's one write exception under
    /// <c>ProtectSystem=full</c> — the binary's directory); rendered only when set, so every other unit is unchanged.</summary>
    public string? ReadWritePaths { get; init; }

    /// <summary>Optional <c>KillSignal=</c> (the clients and the server shut down gracefully on SIGINT).</summary>
    public string? KillSignal { get; init; }

    /// <summary>Optional <c>TimeoutStopSec=</c>.</summary>
    public int? TimeoutStopSec { get; init; }

    /// <summary>Optional <c>ExecStopPost=</c> command line (the client's <c>cleanup-routing</c> safety net).</summary>
    public string? ExecStopPost { get; init; }

    // ---- launchd (macOS) --------------------------------------------------------------------------------------

    /// <summary>launchd <c>StandardOutPath</c>.</summary>
    public string? StandardOutPath { get; init; }

    /// <summary>launchd <c>StandardErrorPath</c> (where a root daemon prints its generated web token).</summary>
    public string? StandardErrorPath { get; init; }

    /// <summary>launchd <c>ExitTimeOut</c> (seconds) — omitted when null.</summary>
    public int? ExitTimeOut { get; init; }

    /// <summary>launchd <c>KeepAlive</c> (default true: a daemon that dies is restarted).</summary>
    public bool KeepAlive { get; init; } = true;

    /// <summary>launchd <c>RunAtLoad</c> (default true).</summary>
    public bool RunAtLoad { get; init; } = true;
}
