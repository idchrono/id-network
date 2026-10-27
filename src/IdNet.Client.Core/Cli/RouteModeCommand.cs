using IdNet.Client.Storage;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>route-mode</c> command (plan route-mode-selector): prints or sets how this machine routes its traffic
/// while connected — <c>full | apps | domains | mesh</c>, stored in the shared routing file. The mode is read at CONNECT time only,
/// so a running instance keeps its live session's mode until the next connect.</summary>
internal static class RouteModeCommand
{
    private const string Usage = "usage: {binary} route-mode [full|apps|domains|mesh]";

    public static int Run(string[] args, string binary, string? routingPath = null) // routingPath: tests redirect; null = the default shared file
    {
        if (args.Length > 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new RoutingSettings(routingPath);

        if (args.Length < 2)
        {
            Console.WriteLine($"route mode: {store.RouteMode.ToWire()}{(store.RouteModeStored ? "" : " (inferred — not stored yet)")}");
            return 0;
        }

        if (RouteModes.Parse(args[1]) is not { } mode)
        {
            Console.Error.WriteLine($"error: unknown route mode '{args[1].Trim()}' — use {RouteModes.Names}");
            Console.Error.WriteLine(Usage.Replace("{binary}", binary));
            return 2;
        }

        var err = store.SetRouteMode(mode);
        if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
        Console.WriteLine($"route mode set to {mode.ToWire()} — applies at the next connect");
        return 0;
    }
}
