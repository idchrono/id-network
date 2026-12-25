using IdNet.Core.Install;

namespace IdNet.Server.Install;

/// <summary>#444: the post-start health check shared by <c>install-service</c> (fresh and update) and <c>restore</c>.
/// The unit is <c>Type=simple</c>, so systemd reports it active the moment the process is forked — a server that dies
/// at once (a corrupt key, a port in use, an unopenable store) passes a bare <c>is-active</c> probe while systemd
/// restarts it every <c>RestartSec</c>. The check therefore polls <c>is-active</c> (bounded, as the old wait was),
/// then samples <c>systemctl show</c> across a settle window longer than <c>RestartSec</c> and requires the unit to
/// still be <c>active/running</c> with an unchanged <c>MainPID</c> and <c>NRestarts</c>: a restart in between is a
/// crash-loop, not a healthy start. Returns null when healthy, else the stderr text naming the journal.</summary>
internal static class ServiceHealth
{
    /// <summary>The active poll's bound — the old <c>WaitActive</c>'s ten attempts, kept (10 × 200 ms in production).</summary>
    private const int ActivePollAttempts = 10;

    /// <summary>The properties read from <c>systemctl show</c> — the four that tell a healthy start from a crash-loop.</summary>
    private const string ShowProperties = "--property=ActiveState,SubState,MainPID,NRestarts";

    /// <summary>One health check: null when the unit is healthy, else the failure text the caller prints to stderr.</summary>
    public static async Task<string?> CheckRunningAsync(IProcessRunner runner, string unitFile, Func<Task> pause, Func<Task> settle)
    {
        var active = false;
        for (var attempt = 0; attempt < ActivePollAttempts; attempt++)
        {
            if (IsActive(runner, unitFile))
            {
                active = true;
                break;
            }

            await pause();
        }

        if (!active)
        {
            return $"{unitFile} did not become active — see: journalctl -u {unitFile} -n 50 --no-pager";
        }

        var first = Sample(runner, unitFile);
        await settle();
        var second = Sample(runner, unitFile);

        if (second.ActiveState == "active"
            && second.SubState == "running"
            && second.MainPID == first.MainPID
            && RestartsStable(first, second))
        {
            return null; // still the same process, no restart since the first sample — healthy
        }

        var detail = $"ActiveState={second.ActiveState}/SubState={second.SubState}";
        if (!string.IsNullOrEmpty(second.NRestarts))
        {
            detail += $", restarts: {second.NRestarts}";
        }

        return $"{unitFile} did not stay running ({detail}) — see: journalctl -u {unitFile} -n 50 --no-pager";
    }

    /// <summary><c>NRestarts</c> is compared only when both samples carry it — systemd older than 235 reports none, and
    /// the check then falls back to <c>MainPID</c> and the state (#444's risk note).</summary>
    private static bool RestartsStable(ShowSample first, ShowSample second) =>
        string.IsNullOrEmpty(first.NRestarts) || string.IsNullOrEmpty(second.NRestarts) || first.NRestarts == second.NRestarts;

    private static bool IsActive(IProcessRunner runner, string unitFile)
    {
        try
        {
            return runner.Run("systemctl", ["is-active", "--quiet", unitFile]).ExitCode == 0;
        }
        catch
        {
            return false; // a hung or unstartable probe reads as "not active" — the poll keeps trying, then fails closed
        }
    }

    private static ShowSample Sample(IProcessRunner runner, string unitFile)
    {
        try
        {
            var result = runner.Run("systemctl", ["show", unitFile, ShowProperties]);
            return ShowSample.Parse(result.StandardOutput);
        }
        catch
        {
            return new ShowSample("", "", "", ""); // an unreadable state fails the check closed, never passes it
        }
    }

    /// <summary>One <c>systemctl show</c> sample: the four properties as <c>KEY=value</c> lines, parsed in any order.
    /// A property systemd does not report (or an unreadable sample) stays empty.</summary>
    private readonly record struct ShowSample(string ActiveState, string SubState, string MainPID, string NRestarts)
    {
        public static ShowSample Parse(string output)
        {
            var active = "";
            var sub = "";
            var pid = "";
            var restarts = "";
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var value = line[(eq + 1)..];
                switch (line[..eq])
                {
                    case "ActiveState": active = value; break;
                    case "SubState": sub = value; break;
                    case "MainPID": pid = value; break;
                    case "NRestarts": restarts = value; break;
                }
            }

            return new ShowSample(active, sub, pid, restarts);
        }
    }
}
