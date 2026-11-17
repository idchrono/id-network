using System.Net;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Client.Cli;

/// <summary>Start-up options for a client binary — everything after the one-shot command dispatch
/// (<c>cleanup-routing</c>, <c>peers</c>, <c>access-rules</c>, <c>port-forwards</c>, help/version).</summary>
public sealed record StartOptions(
    string? ConfigPath, int WebPort, bool WebOff, string WebHost, string? WebToken,
    bool ExitNode,
    // Plan client-auto-update: the EFFECTIVE autoUpdate precedence is explicit --auto-update flag > env IDNET_AUTO_UPDATE
    // (both resolved here) > persisted ~/.config/idnet/update-settings.json — this slot carries only the first two;
    // null means neither was set and the file decides.
    bool? AutoUpdate = null,
    // Plan tcp-data-transport: --transport udp|tcp overrides routing.json's machine-wide choice for this run (any role,
    // exit node included); null = not given, so routing.json decides at each connect.
    DataTransport? Transport = null,
    // Plan lan-direct #178: --direct off|lan overrides routing.json's machine-wide LAN direct policy for this run;
    // null = not given, so routing.json decides at each connect.
    bool? Direct = null,
    // Plan log-levels-serilog: file/ring/UI minimum — explicit --log-level beats env IDNET_LOG_LEVEL (both resolved here); the built-in
    // fallback is the client's own debug default (AppLog.ClientDefaultLevel — spec #236 moved only the SERVER's default to warn).
    LogLevel LogLevel = AppLog.ClientDefaultLevel,
    // Plan sqlite-storage-and-server-dashboard task 13: the RAW --log-level value when the flag was given (null when absent) — ClientHost's
    // startup precedence (flag > env > settings.json > default, see App.StartupLogLevel) needs the raw presence signal that the resolved
    // LogLevel above cannot express. opts.LogLevel stays the effective flag > env > default answer for every other reader.
    string? LogLevelFlag = null,
    // Plan silent-state-traps task 04: true when ConfigPath came from a BARE `idnet://` argument (the URL-scheme handler's payload),
    // false for `--config FILE|URL`. ClientHost uses the difference to refuse a deep link with "no running client instance" when no
    // instance was reachable, while an explicit --config run keeps its service-mode semantics (that run IS the instance).
    bool ConfigFromDeepLink = false,
    // Plan #211: true when the web token came from the --web-token FLAG (env IDNET_WEB_TOKEN is not the argv channel and leaves this
    // false). ClientHost logs one leveled Warn for it — argv is world-readable via ps/proc; the value itself is never echoed.
    bool WebTokenFromArgs = false,
    // Plan #220: true when the transport guard's escape hatch is on — the --allow-insecure-config-url flag (or env
    // IDNET_ALLOW_INSECURE_CONFIG_URL). FetchAsync then fetches plain http to public addresses anyway; ClientHost logs
    // one Warn per fetch it lets through. The desktop web UI import and Android have no override — the flag's absence is the refusal there.
    bool AllowInsecureConfigUrl = false);

/// <summary>The CLI's argument parsing, shared by every platform client binary. One-shot commands are dispatched
/// before this runs; errors come back as a message to print and exit 2 with (the exact strings the binary has
/// always printed). The usage text itself is per-binary (the flags a platform honours differ) and is passed in.</summary>
internal static class CliOptions
{
    public const int DefaultWebPort = 8788;

    /// <summary>Parses the start-up arguments. Returns the options, or an error message (printed verbatim by the
    /// caller). <paramref name="usage"/> is the calling binary's own help text, appended to an unknown-option error.
    /// <paramref name="getEnv"/> replaces the process environment for the env fallbacks (test seam — env vars are
    /// process-wide and the suite runs in parallel).</summary>
    public static (StartOptions? Options, string? Error) Parse(string[] args, string usage, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        string? configPath = null;
        var configFromDeepLink = false; // plan silent-state-traps task 04: set when the bare arg IS the idnet:// deep link (see StartOptions.ConfigFromDeepLink)
        var webPort = DefaultWebPort;
        var webOff = false;
        var webHost = "127.0.0.1";
        string? webToken = null;
        var webTokenFromArgs = false; // plan #211: flag-vs-env origin for the argv Warn
        var exitNodeFlag = false;
        var allowInsecureConfig = false; // plan #220: explicit operator override for the plain-http transport guard (flag > env IDNET_ALLOW_INSECURE_CONFIG_URL)
        bool? autoUpdateFlag = null; // plan client-auto-update: explicit --auto-update on|off — wins over IDNET_AUTO_UPDATE, which wins over update-settings.json
        DataTransport? transport = null; // plan tcp-data-transport: explicit --transport udp|tcp — wins over routing.json for this run
        bool? direct = null; // plan lan-direct #178: explicit --direct off|lan — wins over routing.json for this run
        string? logLevelFlag = null; // plan log-levels-serilog: explicit --log-level — wins over IDNET_LOG_LEVEL

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config":
                    if (++i >= args.Length)
                    {
                        return (null, "error: --config needs a FILE argument");
                    }

                    configPath = args[i];
                    configFromDeepLink = false; // an explicit --config always wins over an earlier bare deep link
                    break;
                case "--web":
                    // plan manage-running-client #73 task 05: a following non-flag argument IS the value — `--web abc`
                    // used to read as bare --web and then swallowed `abc` as the config path; now it is a usage error.
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        var value = args[++i];
                        if (value == "off") { webOff = true; }
                        else if (int.TryParse(value, out var port)) { webPort = port; }
                        else { return (null, $"error: bad --web port '{value}'"); }
                    }
                    break; // bare --web, or --web followed by another flag, = default port
                case "--web-host":
                    if (++i >= args.Length)
                    {
                        return (null, "error: --web-host needs a HOST argument");
                    }

                    webHost = args[i];
                    break;
                case "--web-token":
                    if (++i >= args.Length)
                    {
                        return (null, "error: --web-token needs a TOKEN argument");
                    }

                    webToken = args[i];
                    webTokenFromArgs = true; // #211: flag ≠ env — only this channel earns the ps/proc Warn
                    break;
                case "--exit-node": exitNodeFlag = true; break;
                case "--allow-insecure-config-url": allowInsecureConfig = true; break; // plan #220: bare switch — env resolves below
                case "--auto-update": // plan client-auto-update: service installs opt in at deploy time; precedence flag > env IDNET_AUTO_UPDATE > update-settings.json (documented on StartOptions.AutoUpdate)
                    if (++i >= args.Length)
                    {
                        return (null, "error: --auto-update needs 'on' or 'off'");
                    }

                    autoUpdateFlag = ParseBoolFlag(args[i]);
                    if (autoUpdateFlag is null)
                    {
                        return (null, $"error: --auto-update '{args[i]}' is not 'on' or 'off'");
                    }

                    break;
                case "--transport": // plan tcp-data-transport: data-plane transport for this run; routing.json keeps its own value
                    if (++i >= args.Length)
                    {
                        return (null, "error: --transport needs 'udp' or 'tcp'");
                    }

                    transport = IdNet.Client.Storage.RoutingSettings.ParseTransport(args[i]);
                    if (transport is null)
                    {
                        return (null, $"error: --transport '{args[i]}' is not 'udp' or 'tcp'");
                    }

                    break;
                case "--direct": // plan lan-direct #178: LAN direct policy for this run; routing.json keeps its own value
                    if (++i >= args.Length)
                    {
                        return (null, "error: --direct needs 'off' or 'lan'");
                    }

                    direct = (args[i]).Trim().ToLowerInvariant() switch
                    {
                        "off" => false,
                        "lan" => true,
                        _ => (bool?)null,
                    };
                    if (direct is null)
                    {
                        return (null, $"error: --direct '{args[i]}' is not 'off' or 'lan'");
                    }

                    break;
                case "--log-level": // plan log-levels-serilog: file/ring/UI minimum for this run; validated below together with the env fallback
                    if (++i >= args.Length)
                    {
                        return (null, $"error: --log-level needs {IdNetLogging.LevelTokens}");
                    }

                    logLevelFlag = args[i];
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        return (null, $"error: unknown option: {args[i]}\n{usage}");
                    }

                    if (configPath is null)
                    {
                        configPath = args[i]; // a bare path = the config file
                        configFromDeepLink = configPath.StartsWith("idnet://", StringComparison.OrdinalIgnoreCase); // the scheme handler's payload (ClientHost refuses it without a running instance)
                    }

                    break;
            }
        }

        try { _ = IPAddress.Parse(webHost); } catch { return (null, $"error: --web-host '{webHost}' is not an IP address"); }

        // ---- deep link (plan join-links): idnet://join?url=<config url> — the URL-scheme handler's payload -----
        // A bare idnet:// argument (what the join page's "Open in idnet app" button fires) carries the config URL as
        // its `url` query param; rewrite it so the rest of start-up treats it exactly like --config URL.
        if (configPath is not null && configPath.StartsWith("idnet://", StringComparison.OrdinalIgnoreCase))
        {
            var deepLinkUrl = DeepLink.ConfigUrl(configPath);
            if (deepLinkUrl is null)
            {
                return (null, $"error: cannot parse the deep link '{configPath}' (want idnet://join?url=<config url>)");
            }

            configPath = deepLinkUrl;
        }

        // Plan client-auto-update precedence: explicit flag > env IDNET_AUTO_UPDATE (an unrecognized value reads as unset,
        // like the exit-node env) > persisted file — null here means "the file decides" (DesktopApp.IsAutoUpdateEnabled).
        var autoUpdate = autoUpdateFlag ?? ParseBoolFlag(getEnv("IDNET_AUTO_UPDATE"));

        // Plan #220 precedence: explicit --allow-insecure-config-url > env IDNET_ALLOW_INSECURE_CONFIG_URL (on/1/true;
        // anything else reads as unset, the lenient idiom above — a typo must not silently open the transport).
        allowInsecureConfig = allowInsecureConfig || ParseBoolFlag(getEnv("IDNET_ALLOW_INSECURE_CONFIG_URL")) == true;

        // Plan deploy-scripts-token-and-trust-proxy precedence: explicit --web-token > env IDNET_WEB_TOKEN (a blank read is
        // unset, so auto-generate stays possible) > generated at start. Lets service units keep the token out of argv via a
        // systemd EnvironmentFile; a non-null WebToken here is exactly what a flag produced, so ClientHost treats it as
        // operator-pinned (no TokenFile write) with no further change.
        var envWebToken = getEnv("IDNET_WEB_TOKEN");
        webToken ??= string.IsNullOrWhiteSpace(envWebToken) ? null : envWebToken.Trim();

        // Plan log-levels-serilog precedence: explicit --log-level > env IDNET_LOG_LEVEL > default debug; an invalid value in the
        // deciding source is a usage error (exit 2), unlike the lenient bool envs above — a typo must not silently log everything.
        var (logLevel, logLevelError) = IdNetLogging.ResolveLevel(logLevelFlag, getEnv(IdNetLogging.LevelEnvVar));
        if (logLevelError is not null)
        {
            return (null, $"{logLevelError}\n{usage}");
        }

        return (new StartOptions(configPath, webPort, webOff, webHost, webToken, exitNodeFlag, autoUpdate, transport, direct, logLevel, logLevelFlag, configFromDeepLink, webTokenFromArgs, allowInsecureConfig), null);
    }

    /// <summary>Tri-state boolean flag value shared by the --auto-update argument and the IDNET_AUTO_UPDATE env var:
    /// on/1/true vs off/0/false (case-insensitive); null when unset or unrecognized.</summary>
    internal static bool? ParseBoolFlag(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "on" or "1" or "true" => true,
        "off" or "0" or "false" => false,
        _ => null,
    };

    /// <summary>True when the value is an http(s) URL — a one-time join link to fetch, not a config file path.</summary>
    public static bool IsConfigUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
