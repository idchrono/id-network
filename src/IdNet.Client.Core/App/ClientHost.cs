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
public sealed record ClientHostOptions(string Binary, string Usage, IClientPlatform Platform);

/// <summary>The client binary itself, minus the operating system: one-shot commands, the single-instance control
/// channel (<see cref="InstanceChannels"/>) and its <c>idnet://</c> hand-off, service mode (<c>--config FILE|URL</c>),
/// the embedded web UI, signal handling and shutdown. Every platform client (<c>idnet-client-linux</c>,
/// <c>idnet-client-mac</c>, <c>idnet-client-win</c>) is a <see cref="IClientPlatform"/> implementation plus a
/// <c>Program.cs</c> that calls this — so the binaries cannot drift in anything but the OS layer.</summary>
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
            // Per-domain exit-node routing (plan exit-node-domain-rules): edits the shared routing file — a running instance hot-reloads it.
            case "exit-rules": return ExitRulesCommand.Run(args, o.Binary);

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
        // binds its control channel (AF_UNIX socket on Unix, named pipe + mutex on Windows — InstanceChannels picks).
        // A second process that carries a URL (deep link / --config URL) hands it off over the channel and exits 0
        // (the running instance imports it — never auto-connects, it must not yank a live session); a second process
        // without a URL exits with a clear error instead of an adapter/port clash.
        var instance = InstanceChannels.Create();
        instance.TryBind();
        if (!instance.OwnsInstance)
        {
            if (opts.ConfigPath is not null && CliOptions.IsConfigUrl(opts.ConfigPath))
            {
                try
                {
                    instance.SendUrl(opts.ConfigPath);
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
        // Plan gateway-doh-dns: the exit role's mesh-DNS overrides (the machine-local dns.json holds the defaults).
        app.ServeMeshDns = !opts.NoDns;
        app.MeshDohUrl = opts.DohUrl;

        // Plan client-auto-update: the CLI/env autoUpdate override (CliOptions already resolved flag > env IDNET_AUTO_UPDATE);
        // null here means neither was set and ~/.config/idnet/update-settings.json decides.
        app.AutoUpdateOverride = opts.AutoUpdate;

        // Plan tcp-data-transport: --transport wins over routing.json for this run (null = the file decides at each connect).
        app.TransportOverride = opts.Transport;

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
            {
                profile = app.UpsertProfile(profile with { Stealth = true });
            }

            var err = app.RequestConnect(profile);
            if (err is not null)
            {
                // Stay up: the web UI can fix the profile (bad PSK/host) and retry without restarting the service.
                AppLog.Add($"initial connect failed: {err} (staying up — fix it in the web ui)");
                Console.Error.WriteLine($"initial connect failed: {err} (staying up — fix it in the web ui)");
            }
        }

        // ---- one-shot auto-reconnect after an update-triggered exit (plan client-auto-update task 12) -------------
        // The flag was persisted right before that restart (DesktopApp.ApplyStagedUpdateAsync). Consuming it HERE, once, is the whole
        // contract: interactive mode connects with the previously active profile exactly one time — a second start finds no flag and
        // stays idle. Service installs reconnect for free via their unit (--config connect + Restart=always), so they only clear it.
        if (app.UpdateSettings.ConsumeAutoConnectOnce())
        {
            if (opts.ConfigPath is not null)
            {
                AppLog.Add("update-restart: one-shot auto-connect flag cleared — service mode connects via --config on its own");
            }
            else
            {
                var err = app.RequestConnect(); // the active profile persisted at connect time IS the previously active one (task 12)
                AppLog.Add(err is null ? "update-restart: auto-connecting with the previously active profile" : $"update-restart: auto-connect failed: {err} (staying up — fix it in the web ui)");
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

        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; AppLog.Add("SIGINT received"); Shutdown(); });
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; AppLog.Add("SIGTERM received"); Shutdown(); });
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };

        await done.Task;

        try { web?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* shutting down anyway */ }
        Console.WriteLine("stopped.");
        return 0;
    }
}
