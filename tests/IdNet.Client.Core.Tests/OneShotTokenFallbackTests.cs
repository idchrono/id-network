using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 10 — <c>peers</c> and <c>doctor</c> authenticate through the SAME
/// OneShotClient token chain status/connect/disconnect established: <c>--web-token</c> &gt; env
/// <c>IDNET_WEB_TOKEN</c> &gt; the token file <c>&lt;config dir&gt;/web-token</c> — the exact chain the generated
/// usage table advertises. Driven through the real command entry points (<see cref="PeersCommand"/>,
/// <see cref="DiagCommand"/>, which ClientHost dispatches to verbatim) against a live stub of the running instance:
/// a real <see cref="ClientWebServer"/> on port 0 over a temp-path <see cref="DesktopApp"/> (the ManageCliTests
/// fixture pattern), so the Bearer header, the token comparison and the 401 are all production code. The token file
/// is staged by redirecting <see cref="ConfigPaths.OverrideDirectory"/> at the fixture's temp dir for the duration
/// of one command (save/restore like CliHelpTests; env writes save/restore like UnixTokenFileTests — process-global
/// state, hence the serialized engine-shared collection). The idle app never connects, so NoClientPlatform — the
/// DesktopApp default — is never asked for a TUN.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class OneShotTokenFallbackTests : IAsyncLifetime, IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string EnvVar = "IDNET_WEB_TOKEN";
    private const string ServerToken = "one-shot-fallback-test-token";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-token-fallback-").FullName;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private ClientWebServer _web2 = null!; // #447: the non-loopback bind the token file's URL line names
    private int _port;
    private int _port2;

    public OneShotTokenFallbackTests()
    {
        // Every store path explicit (the ManageCliTests discipline): the fixture never reads or writes the real config dir.
        _app = TestClientApp.Create(Path.Combine(_dir, "profiles.json"), Path.Combine(_dir, "stats.json"),
            Path.Combine(_dir, "routing.json"),
            updateSettingsPath: Path.Combine(_dir, "update-settings.json"),
            connectionStatePath: Path.Combine(_dir, "connection-state.json"));
    }

    public ValueTask InitializeAsync()
    {
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, ServerToken, _app));
        _web.Start();
        _port = new Uri(_web.BaseUrl).Port;
        // #447: the SAME app on a second loopback alias — every OS routes 127/8 to loopback (the reliance
        // ClientDnsModesTests places), so the one-shot target can be proven to FOLLOW a non-127.0.0.1 bind.
        _web2 = new ClientWebServer(new WebOptions("127.0.0.2", 0, ServerToken, _app));
        _web2.Start();
        _port2 = new Uri(_web2.BaseUrl).Port;
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        await _web2.DisposeAsync();
        _app.Engine.Shutdown(); // nothing outlives the fixture
        _app.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    public void Dispose()
    {
        // Disposal runs through DisposeAsync (IAsyncLifetime); nothing sync to release.
    }

    // ---- AC 1: token file only, no flag, no env ----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Peers_Authenticates_From_The_Token_File_With_No_Flag_Or_Env()
    {
        var (output, error, code) = await RunWithTokenChainAsync(
            () => PeersCommand.RunAsync(["peers", "--web-port", _port.ToString()], Binary),
            envToken: null, fileToken: ServerToken);

        Assert.Equal(0, code);
        Assert.Contains("no other devices connected.", output); // the idle stub's real /api/peers answer
        Assert.DoesNotContain("unauthorized", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doctor_Authenticates_From_The_Token_File_With_No_Flag_Or_Env()
    {
        // The file rides in the exact shape task 04's persistence writes — {url}\n{token} — so the one-shot reader
        // is proven against the real file, not a convenient bare-token stand-in.
        var (output, error, code) = await RunWithTokenChainAsync(
            () => DiagCommand.RunAsync(["doctor", "--web-port", _port.ToString()], Binary),
            envToken: null, fileToken: $"http://127.0.0.1:{_port}\n{ServerToken}");

        Assert.True(code is 0 or 1, $"doctor exit {code}, stderr: {error}"); // verdict decides 0/1; auth decides neither here
        Assert.Contains("LAYER", output); // the 200 report rendered as the checklist table — never a 401
        Assert.DoesNotContain("unauthorized", error);
    }

    // ---- AC 1: precedence — flag beats env, env beats file ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Flag_Beats_Env_And_Token_File()
    {
        var (output, error, code) = await RunWithTokenChainAsync(
            () => PeersCommand.RunAsync(["peers", "--web-port", _port.ToString(), "--web-token", ServerToken], Binary),
            envToken: "wrong-env-token", fileToken: "wrong-file-token");

        Assert.Equal(0, code);
        Assert.Contains("no other devices connected.", output);
        Assert.DoesNotContain("unauthorized", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Env_Beats_Token_File()
    {
        var (output, error, code) = await RunWithTokenChainAsync(
            () => PeersCommand.RunAsync(["peers", "--web-port", _port.ToString()], Binary),
            envToken: ServerToken, fileToken: "wrong-file-token");

        Assert.Equal(0, code);
        Assert.Contains("no other devices connected.", output);
        Assert.DoesNotContain("unauthorized", error);
    }

    // ---- AC 2: the unauthorized hint names the three real sources (peers' own entry point) ------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Peers_With_No_Token_Names_The_Three_Real_Token_Sources()
    {
        var (_, error, code) = await RunWithTokenChainAsync(
            () => PeersCommand.RunAsync(["peers", "--web-port", _port.ToString()], Binary),
            envToken: null, fileToken: null); // nothing to fall back to → the stub answers 401

        Assert.Equal(1, code);
        // No "printed when … started" — a generated token has never been printed since task 04; the hint names the
        // real file path the fallback read (the token lives 0600 there, so catting it is the operator's way in).
        // The path is the overridden config dir the staged run saw — not ConfigPaths.File() re-evaluated here,
        // after the helper restored the override.
        Assert.Contains($"error: unauthorized — pass --web-token TOKEN, set IDNET_WEB_TOKEN, or put the token in {Path.Combine(_dir, "web-token")}", error);
    }

    // ---- #447: the target follows the bind address, not a hard-coded 127.0.0.1 ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Follows_The_Bind_Address_Recorded_In_The_Token_File()
    {
        // No flags at all: host, port and token all come from the {url}\n{token} file the running client writes —
        // the pre-#447 hard-coded 127.0.0.1 target fails here with "cannot reach … at 127.0.0.1:<port>".
        var (output, error, code) = await RunWithTokenChainAsync(
            () => StatusCommand.RunAsync(["status"], Binary),
            envToken: null, fileToken: $"http://127.0.0.2:{_port2}\n{ServerToken}");

        Assert.Equal(0, code);
        Assert.Contains("state      : idle", output);
        Assert.Contains($"web ui     : http://127.0.0.2:{_port2}", output); // the echo follows the bind too
        Assert.DoesNotContain("unauthorized", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Web_Host_Flag_Reaches_A_Non_Loopback_Bind()
    {
        var (output, error, code) = await RunWithTokenChainAsync(
            () => PeersCommand.RunAsync(["peers", "--web-host", "127.0.0.2", "--web-port", _port2.ToString(), "--web-token", ServerToken], Binary),
            envToken: null, fileToken: null); // no token file — every source is a flag

        Assert.Equal(0, code);
        Assert.Contains("no other devices connected.", output); // the idle stub's real /api/peers answer
        Assert.DoesNotContain("unauthorized", error);
    }

    // ---- harness -----------------------------------------------------------------------------------------------

    /// <summary>Runs one command with the token-chain preconditions staged for exactly its duration: the config dir
    /// redirected at the fixture temp dir (token file present, or absent when <paramref name="fileToken"/> is null),
    /// the env set to <paramref name="envToken"/> (null = explicitly unset, an env token would mask the file
    /// fallback), and both consoles captured. Process-global state, all restored in <c>finally</c> — the
    /// CliHelpTests/UnixTokenFileTests save/restore discipline.</summary>
    private async Task<(string Out, string Error, int Code)> RunWithTokenChainAsync(Func<Task<int>> run, string? envToken, string? fileToken)
    {
        var prevDir = ConfigPaths.OverrideDirectory;
        var prevEnv = Environment.GetEnvironmentVariable(EnvVar);
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            ConfigPaths.OverrideDirectory = _dir;
            var tokenPath = ConfigPaths.File("web-token");
            if (fileToken is null)
            {
                if (File.Exists(tokenPath))
                {
                    File.Delete(tokenPath);
                }
            }
            else
            {
                File.WriteAllText(tokenPath, fileToken);
            }

            Environment.SetEnvironmentVariable(EnvVar, envToken);
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await run();
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
            Environment.SetEnvironmentVariable(EnvVar, prevEnv);
            ConfigPaths.OverrideDirectory = prevDir;
        }
    }
}
