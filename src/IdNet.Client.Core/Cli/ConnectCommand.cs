using System.Text.Json;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>connect [profile-name]</c> command (plan manage-running-client task 03): asks the RUNNING
/// instance to connect through <c>POST /api/connect</c>. With a name argument it resolves it against
/// <c>GET /api/profiles</c> first (names are operator strings, ids are generated — the api only speaks ids); on no
/// match — or with no argument — the raw argument (or a null id) rides along. #351: the client keeps ONE profile, so
/// the server resolves any argument to it — a bare connect, a stale id and the stored name all land on the same
/// profile; only an empty store refuses. A server refusal (400/409: no profile imported, bad key) is echoed verbatim
/// on stderr, exit 2. Exit code: 0 accepted; 1 unreachable/unauthorized; 2 usage errors and server refusals.</summary>
internal static class ConnectCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var usage = $"usage: {binary} connect [profile-name] [--web-port N] [--web-host IP] [--web-token T] — ask the running instance to connect (the client keeps ONE profile: the name argument is accepted for compatibility and resolves through GET /api/profiles)";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(usage); return 0; }

        var (client, openExit, positional) = OneShotClient.Open(args, binary);
        if (client is null)
        {
            return openExit;
        }

        using (client)
        {
            var target = positional.FirstOrDefault();
            var profileId = target;
            if (target is not null)
            {
                var (refusalExit, resolved) = await ResolveNameAsync(client, target);
                if (refusalExit is not null)
                {
                    return refusalExit.Value;
                }

                profileId = resolved ?? target; // not one of the stored names — send it raw, let the server decide (an id, or a refusal)
            }

            var res = await client.PostAsync("/api/connect", JsonSerializer.Serialize(new { profileId }));
            if (res is null)
            {
                return 1;
            }

            using (res)
            {
                var body = await res.Content.ReadAsStringAsync();
                if (res.IsSuccessStatusCode)
                {
                    Console.WriteLine($"connect requested — follow it in the web ui at {client.DisplayUrl}");
                    return 0;
                }

                // 400/409 = the server read the request and refused it (nothing imported, bad key — #351: any name/
                // id resolves to the one profile, so an unknown target is never a refusal): its message is the
                // actionable part — echo it verbatim; usage-shaped, exit 2.
                if (res.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
                {
                    Console.Error.WriteLine($"error: {ServerMessage(body)}");
                    return 2;
                }

                return client.ReportFailure(res, "/api/connect");
            }
        }
    }

    // Name → id through the running instance's own profile list: (null, id) matched; (null, null) no match — the
    // caller sends the raw argument; a non-null exit means the established message went out and the command stops.
    private static async Task<(int? Exit, string? ProfileId)> ResolveNameAsync(OneShotClient client, string name)
    {
        var res = await client.GetAsync("/api/profiles");
        if (res is null)
        {
            return (1, null);
        }

        using (res)
        {
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
            {
                return (client.ReportFailure(res, "/api/profiles"), null);
            }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"error: /api/profiles returned a malformed body: {ex.Message}");
                return (1, null);
            }

            using (doc)
            {
                if (doc.RootElement.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in profiles.EnumerateArray())
                    {
                        if (p.TryGetProperty("name", out var n) && n.GetString() == name &&
                            p.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } idValue)
                        {
                            return (null, idValue);
                        }
                    }
                }
            }
        }

        return (null, null);
    }

    // The refusal's text: the wire's { "error": message } envelope, or the raw body when an instance answers something else.
    private static string ServerMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } m)
            {
                return m;
            }
        }
        catch (JsonException)
        {
            // fall through — echo what came back
        }

        return body.Trim();
    }
}
