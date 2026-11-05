using System.Text.Json;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>status</c> command (plan manage-running-client task 03): a pure echo of the RUNNING
/// instance's <c>GET /api/state</c> — session state, profile, route mode, overlay IP, active gateway and the web-UI
/// URL it asked. No table of checks: that is <c>doctor</c>'s job (the split each usage line documents). Exit code:
/// 0 on the echo, 1 unreachable/unauthorized (the established <see cref="PeersCommand"/> wording), 2 usage errors.</summary>
internal static class StatusCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var usage = $"usage: {binary} status [--web-port N] [--web-token T] — print the running instance's session state (run {binary} doctor for the active checklist)";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(usage); return 0; }

        var (client, openExit, _) = OneShotClient.Open(args, binary);
        if (client is null)
        {
            return openExit;
        }

        using (client)
        {
            var res = await client.GetAsync("/api/state");
            if (res is null)
            {
                return 1;
            }

            using (res)
            {
                var body = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    return client.ReportFailure(res, "/api/state");
                }

                var doc = ParseState(body);
                if (doc is null)
                {
                    return 1; // the line saying so already went out
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    Console.WriteLine($"state      : {Str(root, "state")}");
                    Console.WriteLine($"profile    : {Str(root, "profile")}");
                    Console.WriteLine($"route mode : {Str(root, "routeMode")}");
                    Console.WriteLine($"overlay IP : {Str(root, "overlayIp")}");
                    Console.WriteLine($"gateway    : {Gateway(root)}");
                    Console.WriteLine($"web ui     : http://127.0.0.1:{client.Port}");
                }
            }
        }

        return 0;
    }

    // Absent or null fields (the idle session carries most of them) echo the usual dash, like PeersCommand.
    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : "—";

    // The active gateway's name when the state frame carries it (activeGateway is a node id; gateways maps ids to
    // names) — a gateway missing from the list echoes its raw id, which is still an honest answer.
    private static string Gateway(JsonElement root)
    {
        if (!root.TryGetProperty("activeGateway", out var active) || active.ValueKind != JsonValueKind.String || active.GetString() is not { Length: > 0 } nodeId)
        {
            return "—";
        }

        if (root.TryGetProperty("gateways", out var gs) && gs.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gs.EnumerateArray())
            {
                if (g.TryGetProperty("nodeId", out var id) && id.GetString() == nodeId &&
                    g.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } name)
                {
                    return $"{name} ({nodeId})";
                }
            }
        }

        return nodeId;
    }

    // The state frame parse with the doctor command's malformed-report guard — a wedged instance never stacks-traces the CLI.
    private static JsonDocument? ParseState(string body)
    {
        try { return JsonDocument.Parse(body); }
        catch (JsonException ex) { Console.Error.WriteLine($"error: /api/state returned a malformed body: {ex.Message}"); return null; }
    }
}
