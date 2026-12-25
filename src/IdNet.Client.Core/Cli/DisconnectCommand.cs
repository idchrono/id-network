namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>disconnect</c> command (plan manage-running-client task 03): asks the RUNNING instance to
/// drop its session through <c>POST /api/disconnect</c> — the request is accepted synchronously while the teardown
/// runs server-side (the web ui follows it over SSE) — and prints the accepted note. Exit code: 0 accepted;
/// 1 unreachable/unauthorized (the established <see cref="PeersCommand"/> wording); 2 usage errors.</summary>
internal static class DisconnectCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var usage = $"usage: {binary} disconnect [--web-port N] [--web-host IP] [--web-token T] — ask the running instance to disconnect";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(usage); return 0; }

        var (client, openExit, _) = OneShotClient.Open(args, binary);
        if (client is null)
        {
            return openExit;
        }

        using (client)
        {
            var res = await client.PostAsync("/api/disconnect", json: null); // the route takes no body
            if (res is null)
            {
                return 1;
            }

            using (res)
            {
                await res.Content.ReadAsStringAsync(); // drain before dispose
                if (!res.IsSuccessStatusCode)
                {
                    return client.ReportFailure(res, "/api/disconnect");
                }
            }
        }

        Console.WriteLine("disconnect requested — the running instance is tearing the session down.");
        return 0;
    }
}
