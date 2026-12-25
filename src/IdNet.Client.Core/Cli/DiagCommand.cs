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
        var usage = $"usage: {binary} doctor [--web-port N] [--web-host IP] [--web-token T | $IDNET_WEB_TOKEN] [--json | report [file]] — run the layered active connectivity checklist suite against the running instance's web ui (status only echoes state); exit 0 = no failing check, --json prints the raw report; report downloads the one-file AI-ready diagnostic report (stdout or FILE, plan #171)";
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(usage); return 0; }

        // Plan manage-running-client task 10: the shared OneShotClient chain — --web-token > $IDNET_WEB_TOKEN > the
        // token file <config dir>/web-token. Unlike peers' quick 5 s read, the run is awaited synchronously and
        // capped at ~20 s server-side (the runner's global cap), so the request window sits just above it — a
        // wedged web ui still surfaces as an error. --json is no flag of the shared parser: it surfaces as a
        // positional, like the profile name does for connect.
        var (client, openExit, positional) = OneShotClient.Open(args, binary, TimeSpan.FromSeconds(25));
        if (client is null)
        {
            return openExit;
        }

        var json = positional.Contains("--json");
        using (client)
        {
            // Plan #171: `doctor report [file]` — download the single-file diagnostic report (Markdown attachment)
            // instead of running the suite: it bundles state + dns counters + the last run + platform probes + the
            // warn/error tail for handing to a human or an AI agent. No run required first.
            if (positional.Contains("report"))
            {
                var target = positional.FirstOrDefault(p => p != "report" && !p.StartsWith("--", StringComparison.Ordinal));
                var resp = await client.GetAsync("/api/diag/report");
                if (resp is null)
                {
                    return 1;
                }

                using (resp)
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                    {
                        return client.ReportFailure(resp, "/api/diag/report");
                    }

                    if (target is { Length: > 0 })
                    {
                        File.WriteAllText(target, body);
                        Console.WriteLine($"wrote {target}");
                    }
                    else
                    {
                        Console.Write(body);
                    }

                    return 0;
                }
            }

            var res = await client.PostAsync("/api/diag/run", json: null);
            if (res is null)
            {
                return 1; // the established "cannot reach the running … web ui" line already went to stderr
            }

            using (res)
            {
                var body = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    return client.ReportFailure(res, "/api/diag/run");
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
        }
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
