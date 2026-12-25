using System.Net;
using System.Text;
using IdNet.Client.App;

namespace IdNet.Client.Cli;

/// <summary>Shared plumbing for every one-shot command that talks to the RUNNING instance's web api: the
/// <c>[--web-port N] [--web-host IP] [--web-token T]</c> flag parsing, the env fallback, the token-file fallback and the
/// unreachable/unauthorized error wording <see cref="PeersCommand"/> and <see cref="DiagCommand"/> established
/// (plan manage-running-client task 10 routed those two through here too — task 03's status/connect/disconnect
/// established it); after flag and env the token falls back to <c>&lt;config dir&gt;/web-token</c>, the file the
/// generated-token persistence of the same plan (task 04) writes; it may not exist yet and every read failure reads
/// as unset (flag/env stay the explicit sources). The target host/port resolve off the same two sources (#447):
/// <c>--web-host</c>/<c>--web-port</c> flags, else the URL line of that token file, else <c>127.0.0.1</c>/8788 — the
/// running client records where it listens there, so a non-loopback bind stays reachable without a flag. A null send
/// result means the established message already went to stderr; <see cref="ReportFailure"/> is the same contract for a
/// response that came back not-success.</summary>
internal sealed class OneShotClient : IDisposable
{
    private readonly HttpClient _http;

    /// <summary>The resolved target of this run (#447) — see <see cref="ResolveBaseUrl"/> for the rule.</summary>
    public Uri BaseUrl { get; }
    public string Binary { get; }

    /// <summary>The resolved target without the trailing slash a <see cref="Uri"/> carries — the shape the status
    /// echo and the connect note print.</summary>
    public string DisplayUrl => BaseUrl.ToString().TrimEnd('/');

    private OneShotClient(HttpClient http, Uri baseUrl, string binary)
    {
        _http = http;
        BaseUrl = baseUrl;
        Binary = binary;
    }

    /// <summary>Scans the flags from index 1 on (index 0 is the command name) and collects what is left — commands
    /// with positional arguments read the profile name from there, doctor its <c>--json</c>. A bad flag value exits
    /// 2 with the established wording; there is no other failure — unreachability surfaces per request, like peers.
    /// <paramref name="timeout"/> sizes the request window: the default 5 s fits the quick reads/writes, the doctor
    /// run passes 25 s because it awaits the server-side suite (~20 s global cap) synchronously.</summary>
    public static (OneShotClient? Client, int Exit, IReadOnlyList<string> Positional) Open(string[] args, string binary, TimeSpan? timeout = null)
    {
        int? port = null;
        string? host = null;
        string? token = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--web-port")
            {
                if (++i >= args.Length) { Console.Error.WriteLine("error: --web-port needs a port number"); return (null, 2, positional); }
                if (!int.TryParse(args[i], out var parsedPort)) { Console.Error.WriteLine($"error: bad --web-port '{args[i]}'"); return (null, 2, positional); }
                port = parsedPort;
            }
            else if (args[i] == "--web-host")
            {
                if (++i >= args.Length) { Console.Error.WriteLine("error: --web-host needs a HOST argument"); return (null, 2, positional); }
                if (!IPAddress.TryParse(args[i], out _)) { Console.Error.WriteLine($"error: --web-host '{args[i]}' is not an IP address"); return (null, 2, positional); }
                host = args[i];
            }
            else if (args[i] == "--web-token")
            {
                if (++i >= args.Length) { Console.Error.WriteLine("error: --web-token needs a token"); return (null, 2, positional); }
                token = args[i];
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        // The token file is read once and serves both fallbacks: its LAST non-empty line is the token (the
        // ClientHost contract) and its URL line — when the writer's {url}\n{token} shape is there — the target (#447).
        var tokenFileText = ReadTokenFileText();
        if (string.IsNullOrEmpty(token))
        {
            token = ClientHost.TokenFileToken(tokenFileText);
        }

        var baseUrl = ResolveBaseUrl(host, port, tokenFileText);
        var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(5) }; // a quick read/write of the local api, like peers
        if (!string.IsNullOrEmpty(token))
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return (new OneShotClient(http, baseUrl, binary), 0, positional);
    }

    /// <summary>#447: the one-shot target, pure so the precedence is unit-asserted without a filesystem or a
    /// listener. Host: <c>--web-host</c> flag &gt; the token file's URL line &gt; <c>127.0.0.1</c>; port:
    /// <c>--web-port</c> flag &gt; the URL line's port &gt; <see cref="CliOptions.DefaultWebPort"/>. The URL line
    /// counts only in the writer's <c>{url}\n{token}</c> shape — two or more non-empty lines — and only as
    /// <c>http://&lt;IP literal&gt;:&lt;port&gt;</c> with an explicit port and no path; anything else is ignored and
    /// the loopback default stands. An unspecified bind address is not a reachable target: <c>0.0.0.0</c> and
    /// <c>::</c> map to loopback, where the daemon that bound them actually listens.</summary>
    internal static Uri ResolveBaseUrl(string? hostFlag, int? portFlag, string? tokenFileText)
    {
        var host = hostFlag;
        var port = portFlag;
        if (TryReadTokenFileUrl(tokenFileText, out var fileUrl))
        {
            host ??= fileUrl.Host;
            port ??= fileUrl.Port;
        }

        host ??= "127.0.0.1";
        port ??= CliOptions.DefaultWebPort;
        if (IPAddress.TryParse(host, out var address))
        {
            host = address.Equals(IPAddress.Any) ? "127.0.0.1" : address.Equals(IPAddress.IPv6Any) ? "::1" : host;
        }

        return new UriBuilder { Scheme = Uri.UriSchemeHttp, Host = host, Port = port.Value }.Uri; // UriBuilder brackets an IPv6 host
    }

    /// <summary>A GET; null after the established "cannot reach … start the client first" line went to stderr.</summary>
    public Task<HttpResponseMessage?> GetAsync(string path) => SendAsync(HttpMethod.Get, path, json: null);

    /// <summary>A POST (null json = no body, like the doctor run); null on the same unreachable contract.</summary>
    public Task<HttpResponseMessage?> PostAsync(string path, string? json) => SendAsync(HttpMethod.Post, path, json);

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string? json)
    {
        try
        {
            var request = new HttpRequestMessage(method, new Uri(BaseUrl, path))
            {
                Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"), // the JSON-consuming routes answer 415 without the content type
            };
            return await _http.SendAsync(request);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: cannot reach the running {Binary} web ui at {BaseUrl.Authority}: {ex.Message} — start the client first (or pass --web-host IP / --web-port PORT)");
            return null;
        }
    }

    /// <summary>The established not-success report for a response the caller does not handle itself: 401 gets the
    /// token guidance — the three real sources of the token, naming the actual token-file path — anything else the
    /// "{path} returned N" line. Returns the exit code (1, mirroring peers).</summary>
    public int ReportFailure(HttpResponseMessage response, string path)
    {
        Console.Error.WriteLine(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            ? $"error: unauthorized — pass --web-token TOKEN, set IDNET_WEB_TOKEN, or put the token in {ConfigPaths.File("web-token")}"
            : $"error: {path} returned {(int)response.StatusCode}");
        return 1;
    }

    public void Dispose() => _http.Dispose();

    // The task-04 token file — read defensively: an absent file (until it lands, and whenever the token was
    // operator-supplied), an unreadable or empty one all read as unset. One content contract with the writer:
    // ClientHost.TokenFileToken / WriteTokenFile — the token is the LAST non-empty line and the URL line (when the
    // {url}\n{token} shape is there) is the one-shot target fallback (#447), so reader and writer cannot drift.
    private static string? ReadTokenFileText()
    {
        try
        {
            var path = ConfigPaths.File("web-token");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The token file's URL line — <see cref="ClientHost.WriteTokenFile"/>'s <c>{url}\n{token}</c> shape
    /// only: two or more non-empty lines (a one-line file is a bare token), the first line an absolute
    /// <c>http://&lt;IP literal&gt;:&lt;port&gt;</c> URL with an explicit port and no path. Anything else reads as
    /// "no URL line" — the caller keeps its flag/default target.</summary>
    private static bool TryReadTokenFileUrl(string? tokenFileText, out Uri url)
    {
        url = null!;
        if (string.IsNullOrWhiteSpace(tokenFileText))
        {
            return false;
        }

        var nonEmpty = tokenFileText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (nonEmpty.Length < 2 || !Uri.TryCreate(nonEmpty[0], UriKind.Absolute, out var parsed))
        {
            return false;
        }

        url = parsed;
        return parsed.Scheme == Uri.UriSchemeHttp &&
            (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) &&
            !parsed.IsDefaultPort &&
            parsed.AbsolutePath == "/" && parsed.Query.Length == 0 && parsed.Fragment.Length == 0 && parsed.UserInfo.Length == 0;
    }
}
