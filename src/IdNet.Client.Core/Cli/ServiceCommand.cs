using IdNet.Client.Platform;

namespace IdNet.Client.Cli;

/// <summary>The client's <c>install-service</c> / <c>uninstall-service</c> one-shot commands (spec #215): parse the flags
/// into <see cref="ServiceInstallOptions"/>/<see cref="ServiceUninstallOptions"/>, hand them to the platform seam and
/// print its result. Kept separate from <see cref="CliOptions"/> (that parser only understands the running client's
/// start-up flags) and reachable before the host starts, exactly like <c>--version</c>.</summary>
internal static class ServiceCommand
{
    /// <summary><c>install-service</c>: parse, install/update, print. Exit 0 ok, 1 refused/failed, 2 usage.</summary>
    public static async Task<int> InstallAsync(IClientPlatform platform, string binary, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var options = new ServiceInstallOptions();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--prefix needs a DIRECTORY"); }
                    options = options with { Prefix = args[i] };
                    break;
                case "--unit":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--unit needs a NAME"); }
                    options = options with { UnitOverride = args[i] };
                    break;
                case "--join":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--join needs a URL or FILE"); }
                    options = options with { Join = args[i] };
                    break;
                case "--web":
                    // Bare --web = the default port; --web off disables; --web N sets one (the client's own grammar).
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        var value = args[++i];
                        if (value == "off")
                        {
                            options = options with { WebPort = null };
                        }
                        else if (int.TryParse(value, out var port) && port is > 0 and <= 65535)
                        {
                            options = options with { WebPort = port };
                        }
                        else
                        {
                            return UsageError(stderr, binary, $"bad --web value '{value}'");
                        }
                    }

                    break;
                case "--web-host":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--web-host needs a HOST"); }
                    options = options with { WebHost = args[i] };
                    break;
                case "--exit-node":
                    options = options with { ExitNode = true };
                    break;
                case "--auto-update":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--auto-update needs 'on' or 'off'"); }
                    if (args[i] is not ("on" or "off")) { return UsageError(stderr, binary, $"--auto-update '{args[i]}' is not 'on' or 'off'"); }
                    options = options with { AutoUpdate = args[i] };
                    break;
                case "--force":
                    options = options with { Force = true };
                    break;
                case "--dry-run":
                    options = options with { DryRun = true };
                    break;
                case "-h":
                case "--help":
                    stdout.WriteLine(InstallUsage(binary));
                    return 0;
                default:
                    return UsageError(stderr, binary, $"unknown option '{args[i]}'");
            }
        }

        return await PrintAsync(platform.InstallServiceAsync(options, CancellationToken.None), stdout, stderr);
    }

    /// <summary><c>uninstall-service</c>: parse, remove, print. Exit 0 ok, 1 refused/failed, 2 usage.</summary>
    public static async Task<int> UninstallAsync(IClientPlatform platform, string binary, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var options = new ServiceUninstallOptions();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--prefix needs a DIRECTORY", uninstall: true); }
                    options = options with { Prefix = args[i] };
                    break;
                case "--unit":
                    if (++i >= args.Length) { return UsageError(stderr, binary, "--unit needs a NAME", uninstall: true); }
                    options = options with { UnitOverride = args[i] };
                    break;
                case "--purge-data":
                    options = options with { PurgeData = true };
                    break;
                case "--dry-run":
                    options = options with { DryRun = true };
                    break;
                case "-h":
                case "--help":
                    stdout.WriteLine(UninstallUsage(binary));
                    return 0;
                default:
                    return UsageError(stderr, binary, $"unknown option '{args[i]}'", uninstall: true);
            }
        }

        return await PrintAsync(platform.UninstallServiceAsync(options, CancellationToken.None), stdout, stderr);
    }

    private static async Task<int> PrintAsync(Task<ServiceInstallResult> pending, TextWriter stdout, TextWriter stderr)
    {
        var result = await pending;
        if (result.Error is not null)
        {
            stderr.WriteLine(result.Error);
            return 1;
        }

        foreach (var line in result.Lines)
        {
            stdout.WriteLine(line);
        }

        return 0;
    }

    private static int UsageError(TextWriter stderr, string binary, string message, bool uninstall = false)
    {
        stderr.WriteLine($"error: {message}");
        stderr.WriteLine(uninstall ? UninstallUsage(binary) : InstallUsage(binary));
        return 2;
    }

    private static string InstallUsage(string binary) =>
        $"usage: {binary} install-service [--prefix DIR] [--unit NAME] [--web [PORT]|off] [--web-host HOST]\n" +
        $"                                  [--join URL|FILE] [--exit-node] [--auto-update on|off] [--force] [--dry-run]\n" +
        "install this client as a system service, or update the installed one in place (config and service arguments are kept).";

    private static string UninstallUsage(string binary) =>
        $"usage: {binary} uninstall-service [--prefix DIR] [--unit NAME] [--purge-data] [--dry-run]\n" +
        "remove the service and binary; --purge-data also deletes this client's state (profiles, keys, logs).";
}
