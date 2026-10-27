using System.Text.Json;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>doctor</c> command (plan diagnostics-doctor-page step 4): asks the RUNNING instance's web ui
/// to execute the full layer-ordered diagnostics suite (<c>POST /api/diag/run</c>, synchronous server-side, bounded by
/// the runner's ~20 s global cap) and prints the checklist as a LAYER / CHECK / STATUS / DETAIL table with hint lines
/// under failed rows; <c>--json</c> prints the raw report body verbatim instead. Exit code: 0 when no check reports
/// fail, 1 on any fail (and on unreachable/unauthorized, mirroring <see cref="PeersCommand"/>), 2 on usage errors.</summary>
internal static class DiagCommand
{
    public static async Task<int> RunAsync(string[] args, string binary)
    {
        var port = CliOptions.DefaultWebPort;
        string? token = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        var json = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--web-port" && ++i < args.Length) { if (!int.TryParse(args[i], out port)) { Console.Error.WriteLine($"error: bad --web-port '{args[i]}'"); return 2; } }
            else if (args[i] == "--web-token" && ++i < args.Length)
            {
                token = args[i];
            }
            else if (args[i] == "--json")
            {
                json = true;
            }
        }

        // Unlike peers' quick 5 s read, the run is awaited synchronously and capped at ~20 s server-side (the runner's
        // global cap), so this client timeout must sit just above it — a wedged web ui still surfaces as an error.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        if (!string.IsNullOrEmpty(token))
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage? res = null;
        try { res = await http.PostAsync($"http://127.0.0.1:{port}/api/diag/run", content: null); }
        catch (Exception ex) { Console.Error.WriteLine($"error: cannot reach the running {binary} web ui at 127.0.0.1:{port}: {ex.Message}"); return 1; }

        using var response = res!;
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? $"error: unauthorized — pass --web-token TOKEN (printed when {binary} started) or set IDNET_WEB_TOKEN"
                : $"error: /api/diag/run returned {(int)response.StatusCode}");
            return 1;
        }

        if (json)
        {
            Console.WriteLine(body); // verbatim passthrough of the API body — pipe it straight into jq
            return TryHasFail(body) ? 1 : 0;
        }

        DiagCliView view;
        try { view = ParseReport(body); }
        catch (JsonException ex) { Console.Error.WriteLine($"error: /api/diag/run returned a malformed report: {ex.Message}"); return 1; }
        if (view.Rows.Length == 0) { Console.WriteLine("no checks reported."); return 0; }

        CliOutput.PrintTable(new[] { "LAYER", "CHECK", "STATUS", "DETAIL" }, view.Rows, view.Notes);
        return view.HasFail ? 1 : 0;
    }

    /// <summary>The rendered checklist view: one table row per check in layer order plus an optional hint note riding
    /// under its row. Notes exist only for failed rows that carry a hint — warn/skip details already say what they mean.</summary>
    internal sealed record DiagCliView(string[][] Rows, IReadOnlyList<string?> Notes, bool HasFail);

    /// <summary>Pure report-JSON → rows/notes/exit-flag projection (unit-tested without any server): tolerates absent
    /// optional fields the way PeersCommand does, so an older running instance never crashes the CLI.</summary>
    internal static DiagCliView ParseReport(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var rows = new List<string[]>();
        var notes = new List<string?>();
        var hasFail = false;
        foreach (var layer in doc.RootElement.GetProperty("layers").EnumerateArray())
        {
            var layerName = layer.TryGetProperty("layer", out var l) ? l.ToString() : "";
            foreach (var c in layer.GetProperty("checks").EnumerateArray())
            {
                var status = c.TryGetProperty("status", out var s) ? s.ToString() : "";
                if (status == "fail")
                {
                    hasFail = true;
                }

                rows.Add(new[]
                {
                    layerName,
                    c.TryGetProperty("id", out var id) ? id.ToString() : "",
                    status,
                    c.TryGetProperty("detail", out var d) ? d.ToString() : "",
                });
                var hint = status == "fail" && c.TryGetProperty("hint", out var h) ? h.GetString() : null;
                notes.Add(hint is { Length: > 0 } ? hint : null);
            }
        }

        return new DiagCliView(rows.ToArray(), notes, hasFail);
    }

    // The --json exit code rides the same fail scan; a body that doesn't parse stays exit 0 — it was already printed verbatim.
    private static bool TryHasFail(string body)
    {
        try { return ParseReport(body).HasFail; } catch (JsonException) { return false; }
    }
}
