using System.Text.Json;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>peers</c> command (plan mesh-inter-device-access): lists the connected mesh peers with
/// overlay IP + DNS name, read from the RUNNING instance's web ui.</summary>
internal static class PeersCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var port = CliOptions.DefaultWebPort;
        string? token = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--web-port" && ++i < args.Length) { if (!int.TryParse(args[i], out port)) { Console.Error.WriteLine($"error: bad --web-port '{args[i]}'"); return 2; } }
            else if (args[i] == "--web-token" && ++i < args.Length)
            {
                token = args[i];
            }
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        if (!string.IsNullOrEmpty(token))
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage? res = null;
        try { res = await http.GetAsync($"http://127.0.0.1:{port}/api/peers"); }
        catch (Exception ex) { Console.Error.WriteLine($"error: cannot reach the running {binary} web ui at 127.0.0.1:{port}: {ex.Message}"); return 1; }

        using var response = res!;
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? $"error: unauthorized — pass --web-token TOKEN (printed when {binary} started) or set IDNET_WEB_TOKEN"
                : $"error: /api/peers returned {(int)response.StatusCode}");
            return 1;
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
