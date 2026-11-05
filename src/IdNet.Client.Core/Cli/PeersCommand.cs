using System.Text.Json;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>peers</c> command (plan mesh-inter-device-access): lists the connected mesh peers with
/// overlay IP + DNS name, read from the RUNNING instance's web ui.</summary>
internal static class PeersCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var usage = $"usage: {binary} peers [--web-port N] [--web-token T | $IDNET_WEB_TOKEN] — list connected mesh peers with overlay IP + DNS name, read from the running instance's web ui";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(usage); return 0; }

        // Plan manage-running-client task 10: the shared OneShotClient chain — --web-token > $IDNET_WEB_TOKEN > the
        // token file <config dir>/web-token — so the generated usage table's advertised token sources are all true.
        var (client, openExit, _) = OneShotClient.Open(args, binary);
        if (client is null)
        {
            return openExit;
        }

        using (client)
        {
            var res = await client.GetAsync("/api/peers");
            if (res is null)
            {
                return 1; // the established "cannot reach the running … web ui" line already went to stderr
            }

            using (res)
            {
                var body = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    return client.ReportFailure(res, "/api/peers");
                }

                using var resDoc = JsonDocument.Parse(body);
                var peersArr = resDoc.RootElement.GetProperty("peers").EnumerateArray().ToArray();
                if (peersArr.Length == 0) { Console.WriteLine("no other devices connected."); return 0; }

                CliOutput.PrintTable(new[] { "NAME", "OVERLAY IP", "DNS NAME", "LAN SUBNETS", "STATUS" }, peersArr.Select(p => new[] {
                    PeerName(p),
                    p.TryGetProperty("overlayIp", out var ip) ? ip.ToString() : "—",
                    p.TryGetProperty("dnsName", out var dn) ? dn.ToString() : "—",
                    LanSubnetsOf(p), // plan exit-node-lan-access: the LAN CIDRs this peer's exit node advertises reaching — empty for non-gateways
                    p.TryGetProperty("online", out var on) && !on.GetBoolean() ? "offline" : "online",
                }).ToArray());
            }
        }

        return 0;

        // The advertised-LAN column: comma-joined CIDRs, or the usual dash (non-gateway peers and old running instances without the field).
        static string LanSubnetsOf(JsonElement p)
        {
            if (p.TryGetProperty("lanSubnets", out var subs) && subs.ValueKind == JsonValueKind.Array)
            {
                var list = subs.EnumerateArray().Select(s => s.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                return list.Count > 0 ? string.Join(", ", list) : "—";
            }
            return "—";
        }

        // The display name: the device hostname, falling back to a short node id.
        static string PeerName(JsonElement p)
        {
            if (p.TryGetProperty("name", out var n))
            {
                var s = n.GetString();
                if (!string.IsNullOrEmpty(s))
                {
                    return s;
                }
            }
            var id = p.GetProperty("nodeId").GetString() ?? "";
            return id.Length > 8 ? id[..8] : (id.Length == 0 ? "?" : id);
        }
    }
}
