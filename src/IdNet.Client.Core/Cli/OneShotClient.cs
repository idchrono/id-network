using System.Text;
using IdNet.Client.App;

namespace IdNet.Client.Cli;

/// <summary>Shared plumbing for every one-shot command that talks to the RUNNING instance's web api: the
/// <c>[--web-port N] [--web-token T]</c> flag parsing, the env fallback, the token-file fallback and the
/// unreachable/unauthorized error wording <see cref="PeersCommand"/> and <see cref="DiagCommand"/> established
/// (plan manage-running-client task 10 routed those two through here too — task 03's status/connect/disconnect
/// established it); after flag and env the token falls back to <c>&lt;config dir&gt;/web-token</c>, the file the
/// generated-token persistence of the same plan (task 04) writes; it may not exist yet and every read failure reads
/// as unset (flag/env stay the explicit sources). A null send result means the established message already went to
/// stderr; <see cref="ReportFailure"/> is the same contract for a response that came back not-success.</summary>
internal sealed class OneShotClient : IDisposable
{
    private readonly HttpClient _http;

    public int Port { get; }
    public string Binary { get; }

    private OneShotClient(HttpClient http, int port, string binary)
    {
        _http = http;
        Port = port;
        Binary = binary;
    }

    /// <summary>Scans the flags from index 1 on (index 0 is the command name) and collects what is left — commands
    /// with positional arguments read the profile name from there, doctor its <c>--json</c>. A bad flag value exits
    /// 2 with the established wording; there is no other failure — unreachability surfaces per request, like peers.
    /// <paramref name="timeout"/> sizes the request window: the default 5 s fits the quick reads/writes, the doctor
    /// run passes 25 s because it awaits the server-side suite (~20 s global cap) synchronously.</summary>
    public static (OneShotClient? Client, int Exit, IReadOnlyList<string> Positional) Open(string[] args, string binary, TimeSpan? timeout = null)
    {
        var port = CliOptions.DefaultWebPort;
        string? token = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--web-port")
            {
                if (++i >= args.Length) { Console.Error.WriteLine("error: --web-port needs a port number"); return (null, 2, positional); }
                if (!int.TryParse(args[i], out port)) { Console.Error.WriteLine($"error: bad --web-port '{args[i]}'"); return (null, 2, positional); }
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

        if (string.IsNullOrEmpty(token))
        {
            token = ReadTokenFile();
        }

        var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(5) }; // a quick read/write of the local api, like peers
        if (!string.IsNullOrEmpty(token))
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return (new OneShotClient(http, port, binary), 0, positional);
    }

    /// <summary>A GET; null after the established "cannot reach … start the client first" line went to stderr.</summary>
    public Task<HttpResponseMessage?> GetAsync(string path) => SendAsync(HttpMethod.Get, path, json: null);

    /// <summary>A POST (null json = no body, like the doctor run); null on the same unreachable contract.</summary>
    public Task<HttpResponseMessage?> PostAsync(string path, string? json) => SendAsync(HttpMethod.Post, path, json);

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string? json)
    {
        try
        {
            var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}")
            {
                Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"), // the JSON-consuming routes answer 415 without the content type
            };
            return await _http.SendAsync(request);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: cannot reach the running {Binary} web ui at 127.0.0.1:{Port}: {ex.Message} — start the client first (or pass --web-port PORT)");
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
    // ClientHost.TokenFileToken — the token is the LAST non-empty line, so the {url}\n{token} file the host
    // persists authenticates exactly like a bare token-only file.
    private static string? ReadTokenFile()
    {
        try
        {
            var path = ConfigPaths.File("web-token");
            return File.Exists(path) ? ClientHost.TokenFileToken(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }
}
