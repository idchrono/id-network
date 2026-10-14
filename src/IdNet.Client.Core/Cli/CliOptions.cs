using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Client.Cli;

/// <summary>Start-up options for a client binary — everything after the one-shot command dispatch
/// (<c>cleanup-routing</c>, <c>peers</c>, <c>access-rules</c>, help/version).</summary>
public sealed record StartOptions(
    string? ConfigPath, int WebPort, bool WebOff, string WebHost, string? WebToken,
    bool Stealth, bool ExitNode, bool NoDns = false, string? DohUrl = null,
    // Plan client-auto-update: the EFFECTIVE autoUpdate precedence is explicit --auto-update flag > env IDNET_AUTO_UPDATE
    // (both resolved here) > persisted ~/.config/idnet/update-settings.json — this slot carries only the first two;
    // null means neither was set and the file decides.
    bool? AutoUpdate = null,
    // Plan tcp-data-transport: --transport udp|tcp overrides routing.json's machine-wide choice for this run (any role,
    // exit node included); null = not given, so routing.json decides at each connect.
    DataTransport? Transport = null);

/// <summary>The CLI's argument parsing, shared by every platform client binary. One-shot commands are dispatched
/// before this runs; errors come back as a message to print and exit 2 with (the exact strings the binary has
/// always printed). The usage text itself is per-binary (the flags a platform honours differ) and is passed in.</summary>
internal static class CliOptions
{
    public const int DefaultWebPort = 8788;

    /// <summary>Parses the start-up arguments. Returns the options, or an error message (printed verbatim by the
    /// caller). <paramref name="usage"/> is the calling binary's own help text, appended to an unknown-option error.</summary>
    public static (StartOptions? Options, string? Error) Parse(string[] args, string usage)
    {
        string? configPath = null;
        var webPort = DefaultWebPort;
        var webOff = false;
        var webHost = "127.0.0.1";
        string? webToken = null;
        var stealthFlag = false;
        var exitNodeFlag = false;
        var noDnsFlag = false; // plan gateway-doh-dns: opt out of serving mesh DNS in the exit role (on by default)
        string? dohUrl = null;  // plan gateway-doh-dns: DoH provider preset name or https URL for the exit node's foreign-name egress
        bool? autoUpdateFlag = null; // plan client-auto-update: explicit --auto-update on|off — wins over IDNET_AUTO_UPDATE, which wins over update-settings.json
        DataTransport? transport = null; // plan tcp-data-transport: explicit --transport udp|tcp — wins over routing.json for this run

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
                    break;
                case "--web":
                    if (i + 1 < args.Length && (args[i + 1] == "off" || int.TryParse(args[i + 1], out _)))
                    {
                        if (args[i + 1] == "off") { webOff = true; i++; }
                        else { webPort = int.Parse(args[i + 1]); i++; }
                    }
                    break; // bare --web = default port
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
                    break;
                case "--stealth": stealthFlag = true; break;
                case "--exit-node": exitNodeFlag = true; break;
                case "--no-dns": noDnsFlag = true; break; // plan gateway-doh-dns: this machine will not serve mesh DNS as an exit node
                case "--doh-url":
                    if (++i >= args.Length)
                    {
                        return (null, "error: --doh-url needs a PROVIDER argument");
                    }

                    dohUrl = args[i];
                    break;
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
                default:
                    if (args[i].StartsWith('-'))
                    {
                        return (null, $"unknown option: {args[i]}\n{usage}");
                    }

                    configPath ??= args[i]; // a bare path = the config file
                    break;
            }
        }

        try { _ = IPAddress.Parse(webHost); } catch { return (null, $"error: --web-host '{webHost}' is not an IP address"); }

        // Plan gateway-doh-dns: the provider value must resolve to a real endpoint NOW — a typo should fail at start-up, not mid-session.
        if (dohUrl is not null && IdNet.Client.Storage.GatewayDnsSettings.Resolve(dohUrl) is null)
        {
            return (null, $"error: --doh-url '{dohUrl}' is not a provider preset or an http(s) URL (presets: cloudflare, google, adguard)");
        }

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
        var autoUpdate = autoUpdateFlag ?? ParseBoolFlag(Environment.GetEnvironmentVariable("IDNET_AUTO_UPDATE"));

        return (new StartOptions(configPath, webPort, webOff, webHost, webToken, stealthFlag, exitNodeFlag, noDnsFlag, dohUrl, autoUpdate, transport), null);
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
