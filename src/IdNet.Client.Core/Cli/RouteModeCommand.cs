using IdNet.Client.Storage;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>route-mode</c> command (plan route-mode-selector): prints or sets how this machine routes its traffic
/// while connected — <c>full | mesh</c> (app and domain rules apply inside full), stored in the
/// shared routing file. The mode is read at CONNECT time only, so a running instance keeps its live session's mode until the
/// next connect.</summary>
internal static class RouteModeCommand
{
    private const string Usage = "usage: {binary} route-mode [full|mesh]";

    public static int Run(string[] args, string binary, string? routingPath = null) // routingPath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length > 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }

        // Validated before the store is even opened: a rejected name writes nothing.
        RouteMode? mode = null;
        if (args.Length == 2)
        {
            mode = RouteModes.Parse(args[1]);
            if (mode is null)
            {
                Console.Error.WriteLine($"error: unknown route mode '{args[1].Trim()}' — use {RouteModes.Names}");
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
            }
        }

        using var store = new RoutingSettings(routingPath);
        if (mode is not { } chosen)
        {
            Console.WriteLine($"route mode: {store.RouteMode.ToWire()}");
            return 0;
        }

        var err = store.SetRouteMode(chosen);
        if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
        Console.WriteLine($"route mode set to {chosen.ToWire()} — applies at the next connect");
        return 0;
    }
}
