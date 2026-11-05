using IdNet.Client.Storage;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>port-forwards</c> command (plan port-forwarding): manages the port-forward rules in the
/// shared <c>port-forwards.json</c> directly — a running instance hot-reloads it through its FileSystemWatcher within
/// ~150 ms and its relay opens/closes the listeners without reconnect.</summary>
internal static class PortForwardsCommand
{
    private const string Usage = "usage: {binary} port-forwards list | add <listenPort> <targetIp> <targetPort> | update <id> [--listen N] [--ip X] [--port N] | remove <id|listenPort>";

    public static int Run(string[] args, string binary, string? storePath = null) // storePath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length < 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new PortForwardStore(storePath); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list":
                {
                    var forwards = store.Forwards;
                    if (forwards.Count == 0) { Console.WriteLine("no port forwards."); return 0; }
                    CliOutput.PrintTable(new[] { "ID", "LISTEN", "TARGET" },
                        forwards.Select(r => new[] { r.Id[..8], r.ListenPort.ToString(), $"{r.TargetIp}:{r.TargetPort}" }).ToArray());
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 5) { Console.Error.WriteLine($"usage: {binary} port-forwards add <listenPort> <targetIp> <targetPort>"); return 2; }
                    if (!int.TryParse(args[2], out var listenPort) || !int.TryParse(args[4], out var targetPort))
                    { Console.Error.WriteLine("error: ports must be numbers"); return 2; }

                    try
                    {
                        var rule = store.Add(listenPort, args[3], targetPort); // validates + persists; a running instance picks it up automatically
                        if (rule is null) { Console.Error.WriteLine($"a forward on listen port {listenPort} already exists."); return 1; }
                        Console.WriteLine($"added: {rule.ListenPort} → {rule.TargetIp}:{rule.TargetPort} — a running instance picks this up automatically");
                        return 0;
                    }
                    catch (ArgumentException ex) { Console.Error.WriteLine($"error: {ex.Message}"); return 1; }
                }

            case "update":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} port-forwards update <id> [--listen N] [--ip X] [--port N]"); return 2; }
                    int? listen = null; string? ip = null; int? target = null;
                    for (var i = 3; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--listen" when ++i < args.Length:
                                if (!int.TryParse(args[i], out var l)) { Console.Error.WriteLine($"error: --listen '{args[i]}' is not a port number"); return 2; }
                                listen = l; break;
                            case "--ip" when ++i < args.Length: ip = args[i]; break;
                            case "--port" when ++i < args.Length:
                                if (!int.TryParse(args[i], out var p)) { Console.Error.WriteLine($"error: --port '{args[i]}' is not a port number"); return 2; }
                                target = p; break;
                            default: Console.Error.WriteLine($"error: unknown flag '{args[i]}'"); return 2;
                        }
                    }

                    if (listen is null && ip is null && target is null)
                    { Console.Error.WriteLine("error: nothing to update — give at least one of --listen/--ip/--port"); return 2; }

                    try
                    {
                        var (rule, result) = store.Update(args[2], listen, ip, target); // validates the present args + persists
                        if (result == PortForwardUpdateResult.Updated)
                        {
                            Console.WriteLine($"updated: {rule!.ListenPort} → {rule.TargetIp}:{rule.TargetPort} — a running instance picks this up automatically");
                            return 0;
                        }
                        Console.Error.WriteLine(result == PortForwardUpdateResult.NotFound
                            ? $"no forward matches '{args[2]}'"
                            : "another forward already listens on that port");
                        return 1;
                    }
                    catch (ArgumentException ex) { Console.Error.WriteLine($"error: {ex.Message}"); return 1; }
                }

            case "remove":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} port-forwards remove <id|listenPort>"); return 2; }
                    var key = args[2];
                    var id = key;
                    if (int.TryParse(key, out var listenPort)) // a bare number is the listen port form; ids are 32-char hex and never parse as int
                    {
                        var byPort = store.Forwards.FirstOrDefault(r => r.ListenPort == listenPort);
                        if (byPort is not null)
                        {
                            id = byPort.Id; // resolve to the rule id — an exact id that happens to be numeric still wins via the fallback below
                        }
                    }

                    var removed = store.Remove(id);
                    Console.WriteLine(removed ? $"removed forward '{key}'" : $"no forward matches '{key}'");
                    return removed ? 0 : 1;
                }

            default:
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
        }
    }
}
