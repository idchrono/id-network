using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The shared service-install core (spec #215): pure renderers for the systemd unit and the macOS LaunchDaemon,
/// the secret-file/directory primitives, and the production runner. The goldens are the units/plists the deleted
/// installers wrote — a dropped hardening line or a token sneaking into a plist fails here instead of on a host.</summary>
public class ServiceInstallCoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-install-core-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static ServiceDescriptor Client() => new()
    {
        Name = "idnet-client-linux",
        Description = "idnet desktop client (local web UI + mesh tunnel)",
        ExecPath = "/usr/local/bin/idnet-client-linux",
        ExecArgs = ["--web"],
        User = "root",
        Group = "root",
        EnvironmentFile = "/etc/idnet/web.env",
        KillSignal = "SIGINT",
        TimeoutStopSec = 30, // #379: mirrors the installer's client unit — over ClientHost.TeardownGrace (20 s)
        ExecStopPost = "/usr/local/bin/idnet-client-linux cleanup-routing",
    };

    private static ServiceDescriptor Server() => new()
    {
        Name = "idnet-server",
        Description = "idnet coordination + relay server",
        ExecPath = "/usr/local/bin/idnet-server",
        ExecArgs = ["--tcp", "7443", "--udp", "7443", "--data", "/var/lib/idnet", "--web-port", "8787"], // spec #236: ExecStart carries boot values only
        User = "idnet",
        Group = "idnet",
        Environment = ["DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/idnet/bundle-extract", "IDNET_DL=1", "IDNET_DL_DIR=/var/lib/idnet-downloads", "IDNET_WEB_TRUST_PROXY=127.0.0.1,10.0.0.0/8"],
        EnvironmentFile = "/etc/idnet/web.env",
        RestartSec = 2,
        AmbientCapabilities = "CAP_NET_ADMIN",
        CapabilityBoundingSet = "CAP_NET_ADMIN",
        DeviceAllow = "/dev/net/tun rw",
        NoNewPrivileges = true,
        ProtectSystemFull = true,
        ProtectHome = true,
        KillSignal = "SIGINT",
        TimeoutStopSec = 10,
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Client_unit_matches_the_installers_golden()
    {
        const string expected = """
            [Unit]
            Description=idnet desktop client (local web UI + mesh tunnel)
            Wants=network-online.target
            After=network-online.target network.target

            [Service]
            Type=simple
            ExecStart=/usr/local/bin/idnet-client-linux --web
            Restart=always
            RestartSec=3
            User=root
            Group=root
            KillSignal=SIGINT
            TimeoutStopSec=30
            EnvironmentFile=-/etc/idnet/web.env
            ExecStopPost=/usr/local/bin/idnet-client-linux cleanup-routing

            [Install]
            WantedBy=multi-user.target

            """;

        Assert.Equal(expected.ReplaceLineEndings("\n"), SystemdUnit.Render(Client()));
        Assert.Equal("/etc/systemd/system/idnet-client-linux.service", SystemdUnit.UnitPath(Client()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Only_the_server_unit_carries_the_mesh_capability()
    {
        // The embedded mesh node needs CAP_NET_ADMIN; the removed built-in TLS host no longer needs
        // CAP_NET_BIND_SERVICE (#252). The desktop client runs as root and its unit stays exactly what the retired
        // installer wrote — no ambient capabilities of any kind.
        var server = SystemdUnit.Render(Server());
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN\n", server, StringComparison.Ordinal);
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", server, StringComparison.Ordinal);
        var client = SystemdUnit.Render(Client());
        Assert.DoesNotContain("CAP_NET_ADMIN", client, StringComparison.Ordinal);
        Assert.DoesNotContain("AmbientCapabilities=", client, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_unit_carries_the_hardening_and_downloads_environment()
    {
        var unit = SystemdUnit.Render(Server());

        Assert.Contains("User=idnet\n", unit, StringComparison.Ordinal);
        Assert.Contains("Group=idnet\n", unit, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivileges=true\n", unit, StringComparison.Ordinal);
        Assert.Contains("ProtectSystem=full\n", unit, StringComparison.Ordinal);
        Assert.Contains("ProtectHome=true\n", unit, StringComparison.Ordinal);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN\n", unit, StringComparison.Ordinal);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN\n", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("CAP_NET_BIND_SERVICE", unit, StringComparison.Ordinal);
        Assert.Contains("DeviceAllow=/dev/net/tun rw\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/idnet/bundle-extract\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=IDNET_DL=1\n", unit, StringComparison.Ordinal);
        Assert.Contains("EnvironmentFile=-/etc/idnet/web.env\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=/usr/local/bin/idnet-server --tcp 7443 --udp 7443 --data /var/lib/idnet --web-port 8787\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=IDNET_WEB_TRUST_PROXY=127.0.0.1,10.0.0.0/8\n", unit, StringComparison.Ordinal); // the trust list rides the env, never per-entry args
        Assert.DoesNotContain("--dl", unit, StringComparison.Ordinal); // the --dl/--dl-dir ExecStart flags are gone (spec #236)
        Assert.DoesNotContain("web-token", unit, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unit_arguments_are_quoted_and_percent_escaped()
    {
        var d = Client() with { ExecArgs = ["--config", "https://vpn.example.com/join/a b%c"] };

        var unit = SystemdUnit.Render(d);

        Assert.Contains("ExecStart=/usr/local/bin/idnet-client-linux --config \"https://vpn.example.com/join/a b%%c\"\n", unit, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Environment_values_are_quoted_and_percent_escaped()
    {
        // #441: systemd splits an unquoted Environment= assignment on whitespace and expands % specifiers even inside
        // quotes, so a data dir with a space must not split the line in two and a percent must not come back as one.
        var d = Server() with
        {
            Environment =
            [
                "IDNET_DL=1",
                "DOTNET_BUNDLE_EXTRACT_BASE_DIR=/srv/id net/bundle-extract",
                "IDNET_DL_DIR=/srv/dl 100%",
                "A=b\\c",
            ],
        };

        var unit = SystemdUnit.Render(d);

        Assert.Contains("Environment=IDNET_DL=1\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=\"DOTNET_BUNDLE_EXTRACT_BASE_DIR=/srv/id net/bundle-extract\"\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=\"IDNET_DL_DIR=/srv/dl 100%%\"\n", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=\"A=b\\\\c\"\n", unit, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unit_arguments_with_a_backslash_are_quoted()
    {
        // #441: systemd's unescaping eats a lone backslash in an unquoted argument, so a backslash forces quoting too.
        Assert.Equal("\"/srv/a\\\\b\"", SystemdUnit.QuoteArgument("/srv/a\\b"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Control_characters_in_an_environment_entry_are_refused()
    {
        // #441: a CR/LF would end the Environment= line and inject the rest as directives — refuse instead.
        foreach (var bad in new[] { "A=b\nc", "A=b\rc", "A=b\u0001c", "A=b\u007fc" })
        {
            var d = Server() with { Environment = ["IDNET_DL=1", bad] };
            Assert.Throws<ArgumentException>(() => SystemdUnit.Render(d));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Mac_plist_matches_the_installers_golden_and_carries_no_token()
    {
        var d = new ServiceDescriptor
        {
            Name = "network.idnet.mac",
            Description = "idnet desktop client (macOS)",
            ExecPath = "/usr/local/bin/idnet-client-mac",
            ExecArgs = ["--web"],
            StandardOutPath = "/var/log/idnet-client-mac.out.log",
            StandardErrorPath = "/var/log/idnet-client-mac.err.log",
            ExitTimeOut = 10,
        };

        const string expected = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>network.idnet.mac</string>
                <key>ProgramArguments</key>
                <array>
                    <string>/usr/local/bin/idnet-client-mac</string>
                    <string>--web</string>
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <true/>
                <key>ProcessType</key>
                <string>Background</string>
                <key>ExitTimeOut</key>
                <integer>10</integer>
                <key>StandardOutPath</key>
                <string>/var/log/idnet-client-mac.out.log</string>
                <key>StandardErrorPath</key>
                <string>/var/log/idnet-client-mac.err.log</string>
            </dict>
            </plist>

            """;

        var plist = LaunchDaemon.RenderPlist(d);
        Assert.Equal(expected.ReplaceLineEndings("\n"), plist);
        Assert.DoesNotContain("web-token", plist, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/Library/LaunchDaemons/network.idnet.mac.plist", LaunchDaemon.PlistPath(d.Name));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plist_values_are_xml_escaped()
    {
        var d = new ServiceDescriptor
        {
            Name = "network.idnet.mac",
            Description = "x",
            ExecPath = "/usr/local/bin/idnet-client-mac",
            ExecArgs = ["--config", "https://host/join?a=1&b=<2>"],
        };

        var plist = LaunchDaemon.RenderPlist(d);

        Assert.Contains("<string>https://host/join?a=1&amp;b=&lt;2&gt;</string>", plist, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Secret_file_is_born_0600_and_directory_mode_applies()
    {
        var path = Path.Combine(_dir, "nested", "web.env");
        ServiceFiles.WriteSecretFile(path, "IDNET_WEB_TOKEN=abc\n");
        ServiceFiles.EnsureDirectory(Path.Combine(_dir, "data"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Equal("IDNET_WEB_TOKEN=abc\n", File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(_dir, "data")));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_foreign_tmp_sibling_is_never_deleted_or_reused()
    {
        // #442: the fixed `<path>.tmp` belonged to whoever got there first — another writer's in-flight temp (or a
        // crash survivor) must survive this write untouched; this write gets its own random temp instead.
        var path = Path.Combine(_dir, "web.env");
        var foreign = path + ".tmp";
        using (var hold = new FileStream(foreign, FileMode.CreateNew, FileAccess.Write))
        {
            hold.Write(Encoding.UTF8.GetBytes("partial"));
            ServiceFiles.WriteSecretFile(path, "new");
        }

        Assert.Equal("new", File.ReadAllText(path));
        Assert.True(File.Exists(foreign), "the foreign temp is not this write's to delete");
        Assert.Equal("partial", File.ReadAllText(foreign)); // …and not this write's to adopt
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_writers_of_one_file_never_fail_or_publish_a_torn_document()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // rename over a file a reader holds open is a Windows sharing violation by design
        }

        // #442: the rules CLI and the running client both save routing.json — eight writers of one file while a
        // reader watches every published generation: nobody throws, nobody sees a torn document, nothing is stranded.
        var path = Path.Combine(_dir, "routing.json");
        const int writers = 8;
        const int writesPerWriter = 200;
        var pad = new string('x', 4096); // long enough that a truncated publish cannot parse as JSON
        var failures = new ConcurrentQueue<Exception>();
        var torn = new ConcurrentQueue<string>();
        var reads = 0L;
        using var writersDone = new ManualResetEventSlim(false);
        var reader = Task.Run(() =>
        {
            while (!writersDone.IsSet)
            {
                string text;
                try
                {
                    text = File.ReadAllText(path);
                }
                catch (FileNotFoundException)
                {
                    continue; // the first write has not landed yet
                }

                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (!doc.RootElement.TryGetProperty("w", out _) || !doc.RootElement.TryGetProperty("n", out _)
                        || !doc.RootElement.TryGetProperty("pad", out _))
                    {
                        torn.Enqueue(text);
                    }
                }
                catch (JsonException)
                {
                    torn.Enqueue(text); // a partial publish — the document was cut mid-write
                }

                Interlocked.Increment(ref reads);
            }
        });

        var tasks = Enumerable.Range(0, writers)
            .Select(w => Task.Run(() =>
            {
                try
                {
                    for (var n = 0; n < writesPerWriter; n++)
                    {
                        ServiceFiles.WriteSecretFile(path, $$"""{"w":{{w}},"n":{{n}},"pad":"{{pad}}"}""");
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            }))
            .ToArray();

        Assert.True(Task.WaitAll(tasks, TimeSpan.FromMinutes(2)), "the writers did not finish in time");
        writersDone.Set();
        Assert.True(reader.Wait(TimeSpan.FromSeconds(30)), "the reader did not stop in time");

        Assert.Empty(failures);                              // #442: no writer threw — each write owned its own temp
        Assert.Empty(torn);                                  // #442: every published generation was one complete document
        Assert.True(reads > 0, "the reader never read a generation");
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));     // #442: nothing left behind — every temp was renamed away
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_failed_rename_leaves_no_temp_behind()
    {
        // #442: a directory squatting on the target makes the rename fail — the failure surfaces and the write's own
        // temp is removed, so a failed save never strands a secret fragment on disk.
        var path = Path.Combine(_dir, "web.env");
        Directory.CreateDirectory(path);

        var ex = Record.Exception(() => ServiceFiles.WriteSecretFile(path, "IDNET_WEB_TOKEN=abc\n"));

        Assert.NotNull(ex);                              // the rename failure surfaces to the caller
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp")); // …and no temp of that write remains
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Copy_executable_copies_and_is_a_noop_onto_itself()
    {
        var source = Path.Combine(_dir, "src", "idnet-client-linux");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "binary");
        var target = Path.Combine(_dir, "bin", "idnet-client-linux");

        ServiceFiles.CopyExecutable(source, target);
        Assert.Equal("binary", File.ReadAllText(target));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserExecute, File.GetUnixFileMode(target) & UnixFileMode.UserExecute);
        }

        ServiceFiles.CopyExecutable(target, target); // no throw
        Assert.Equal("binary", File.ReadAllText(target));
        Assert.True(ServiceFiles.SamePath(target, Path.Combine(_dir, "bin", ".", "idnet-client-linux")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Production_runner_captures_exit_code_and_streams()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the installer smoke runs on the target OS; this pins the capture contract on Unix
        }

        var result = new ProcessRunner().Run("/bin/sh", ["-c", "printf out; printf err >&2; exit 3"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("out", result.StandardOutput);
        Assert.Equal("err", result.StandardError);
    }
}
