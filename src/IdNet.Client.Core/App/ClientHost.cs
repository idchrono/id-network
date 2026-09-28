using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core.Coordination;
using IdNet.Core.Net;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Client.Web;
using IdNet.Core;

namespace IdNet.Client.App;

/// <summary>What a platform binary tells <see cref="ClientHost"/> about itself: its name (used in the one-shot
/// commands' messages), its own usage text, and the OS layer the tunnel engine drives.</summary>
public sealed record ClientHostOptions(string Binary, string Usage, IClientPlatform Platform)
{
    /// <summary>Optional desktop integration, started once the web UI is up and disposed at shutdown (e.g. a system-tray
    /// icon). Null = this platform provides none (the app runs on the web UI alone).</summary>
    public Func<ClientHostContext, IDisposable?>? DesktopIntegration { get; init; }
}

/// <summary>The live process handed to <see cref="ClientHostOptions.DesktopIntegration"/>.</summary>
public sealed class ClientHostContext
{
    public required DesktopApp App { get; init; }
    public required StartOptions Options { get; init; }

    /// <summary>The web UI's base URL — empty when it is off or failed to start.</summary>
    public required string WebUrl { get; init; }

    /// <summary>The token that guards the web UI (null when the UI is off).</summary>
    public required string? WebToken { get; init; }

    /// <summary>Stop the client and let the process exit (a platform's desktop-integration quit hook calls this).</summary>
    public required Action Shutdown { get; init; }
}

/// <summary>The client binary itself, minus the operating system: one-shot commands, the single-instance control
/// socket and its <c>idnet://</c> hand-off, service mode (<c>--config FILE|URL</c>), the embedded web UI, signal
/// handling and shutdown. Every platform client (<c>idnet-client-linux</c>, <c>idnet-client-mac</c>) is a
/// <see cref="IClientPlatform"/> implementation plus a <c>Program.cs</c> that calls this — so the two binaries
/// cannot drift in anything but the OS layer.</summary>
public static class ClientHost
{
    public static async Task<int> RunAsync(string[] args, ClientHostOptions o)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(o.Usage);
            return 0;
        }

        switch (args[0])
        {
            case "cleanup-routing":
                o.Platform.CleanupRouting();
                Console.WriteLine("full-tunnel routing rules and any system-DNS redirection left behind removed.");
                return 0;

            // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) -----------------
            // One-shot commands: `peers` reads the RUNNING instance's web API, `access-rules` edits the shared rule
            // file directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms.

            case "peers": return await PeersCommand.RunAsync(args, o.Binary);
            case "access-rules": return AccessRulesCommand.Run(args, o.Binary);

            case "-h":
            case "--help":
                Console.WriteLine(o.Usage);
                return 0;
            case "-v":
            case "--version":
                Console.WriteLine($"{o.Binary} v{AppVersion.Current}");
                return 0;
        }

        var (opts, parseError) = CliOptions.Parse(args, o.Usage);
        if (parseError is not null || opts is null) { Console.Error.WriteLine(parseError!); return 2; }

        // ---- single instance (plan join-links) ---------------------------------------------------------------
        // The idnet:// URL-scheme handler spawns a second process, so exactly one process may own the app: the owner
        // binds the control socket. A second process that carries a URL (deep link / --config URL) hands it off over
        // the socket and exits 0 (the running instance imports it — never auto-connects, it must not yank a live
        // session); a second process without a URL exits with a clear error instead of a TUN/port clash.
        var instance = new InstanceSocket();
        instance.TryBind();
        if (!instance.OwnsInstance)
        {
            if (opts.ConfigPath is not null && CliOptions.IsConfigUrl(opts.ConfigPath))
            {
                try
                {
                    InstanceSocket.SendUrl(instance.SocketPath, opts.ConfigPath);
                    Console.WriteLine($"profile import handed to the running {o.Binary} instance (it shows up in that web ui's log)");
                    return 0;
                }
                catch (Exception ex)
                { Console.Error.WriteLine($"error: the running {o.Binary} instance did not accept the import: {ex.Message}"); return 1; }
            }
            Console.Error.WriteLine($"error: {o.Binary} is already running — one instance per machine (open its web ui, or stop it and start again)");
            return 1;
        }

        AppLog.Add($"{o.Binary} v{AppVersion.Current} starting on {o.Platform.Name}");
        var app = new DesktopApp(platform: o.Platform);
        app.ExitNode = opts.ExitNode || Environment.GetEnvironmentVariable("IDNET_EXIT_NODE") == "1";

        // The running instance's side of a deep link: fetch + import only (no auto-connect), and the AppLog line is
        // visible live in the web ui's log tail over SSE.
        instance.UrlReceived += url => _ = Task.Run(async () =>
        {
            try
            {
                var cfg = await ClientConfig.FetchAsync(url);
                var profile = app.ImportConfig(cfg.ToJson());
                AppLog.Add($"deep link: imported '{profile.Name}' (a running instance only imports — press Connect in the web ui to switch)");
            }
            catch (Exception e) { AppLog.Add($"deep link: import failed: {e.Message}"); }
        });

        // ---- service mode: --config FILE|URL — import + connect immediately --------------------
        // A URL (plan join-links) is the server's one-time join link — the config is fetched over HTTP (the server
        // burns the link on this fetch); a FILE path keeps the offline / old-server fallback.
        if (opts.ConfigPath is not null)
        {
            ClientConfig cfg;
            var isUrl = CliOptions.IsConfigUrl(opts.ConfigPath);
            try { cfg = isUrl ? await ClientConfig.FetchAsync(opts.ConfigPath) : ClientConfig.LoadFile(opts.ConfigPath); }
            catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{opts.ConfigPath}': {ex.Message}"); return 2; }

            var profile = app.ImportConfig(cfg.ToJson());
            if (opts.Stealth)
                profile = app.UpsertProfile(profile with { Stealth = true });

            // --full-tunnel picks the mode for this connection (and persists it as the selected mode); the profile
            // itself no longer carries a mode.
            var err = app.RequestConnect(profile, fullTunnel: opts.FullTunnel);
            if (err is not null)
            {
                // Stay up: the web UI can fix the profile (bad PSK/host) and retry without restarting the service.
                AppLog.Add($"initial connect failed: {err} (staying up — fix it in the web ui)");
                Console.Error.WriteLine($"initial connect failed: {err} (staying up — fix it in the web ui)");
            }
        }

        // ---- web control plane (same pattern as the server's admin UI) -------------------------
        ClientWebServer? web = null;
        string url = "";
        var webToken = opts.WebToken;
        if (!opts.WebOff)
        {
            webToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            try
            {
                web = new ClientWebServer(new WebOptions(opts.WebHost, opts.WebPort, webToken!, app));
                web.Start();
                url = web.BaseUrl;
                Console.WriteLine($"web ui    : {url}   token: {webToken}");
                Console.WriteLine($"open      : {url}/?token={webToken}   (SSH-tunnel in from another machine, like the server ui)");
            }
            catch (Exception ex)
            {
                AppLog.Add($"web ui failed to start: {ex.Message}");
                Console.Error.WriteLine($"web ui failed to start: {ex.Message}");
            }
        }

        // ---- run until signalled (declared early: the desktop integration closes over Shutdown) --------
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Shutdown()
        {
            AppLog.Add("shutting down…");
            app.Engine.Shutdown();
            app.Stats.FinalFlush(); // the session-end flush races the async teardown; the force-write is the backstop
            app.Dispose();          // stop the access-rules file watcher (plan mesh-inter-device-access)
            instance.Dispose();     // stop the control listener + unlink the socket (the next start re-probes either way)
            done.TrySetResult();
        }

        // ---- optional desktop integration (a platform-provided hook, e.g. a system-tray icon) ------------------
        IDisposable? desktop = null;
        if (o.DesktopIntegration is { } integrate)
        {
            try
            {
                desktop = integrate(new ClientHostContext
                {
                    App = app,
                    Options = opts,
                    WebUrl = url,
                    WebToken = webToken,
                    Shutdown = Shutdown,
                });
            }
            catch (Exception ex) { AppLog.Add($"desktop integration unavailable: {ex.Message} — web ui only"); }
        }

        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; AppLog.Add("SIGINT received"); Shutdown(); });
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; AppLog.Add("SIGTERM received"); Shutdown(); });
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };

        await done.Task;

        try { web?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* shutting down anyway */ }
        desktop?.Dispose();
        Console.WriteLine("stopped.");
        return 0;
    }
}
