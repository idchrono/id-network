using System.Diagnostics;
using System.Text;

namespace IdNet.Core.Install;

/// <summary>One finished helper-process invocation: exit code plus captured streams. A nonzero exit is a RESULT, not an
/// exception — the installers turn it into an actionable message ("cannot write …", "systemctl … failed: …"). A timeout
/// is NOT a result (#245): a hung command never produces an exit code, so it arrives as
/// <see cref="ProcessTimeoutException"/> instead.</summary>
/// <param name="ExitCode">The process exit code.</param>
/// <param name="StandardOutput">Captured stdout (possibly empty).</param>
/// <param name="StandardError">Captured stderr (possibly empty).</param>
public readonly record struct ProcessResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>A host command that outlived its execution timeout (#245): the process tree has been killed and the wait is
/// over. Thrown — never folded into a <see cref="ProcessResult"/> exit code — so an installer that "handles" nonzero
/// exits by reporting a refusal cannot mistake a hang (an <c>iptables -w</c> parked on the xtables lock) for one. The
/// message names the command, its arguments and the timeout, and carries whatever the streams produced beforehand.</summary>
public sealed class ProcessTimeoutException : TimeoutException
{
    /// <summary>Creates the exception from the composed diagnosable message.</summary>
    public ProcessTimeoutException(string message) : base(message)
    {
    }
}

/// <summary>The only way the installers touch the outside world (systemctl, launchctl, sc.exe, useradd, chown, tar, the
/// installed binary's <c>--version</c>). Production is <see cref="ProcessRunner"/>; tests inject a recording fake, so
/// the whole install/update/uninstall matrix is provable in CI without a systemd, launchd or SCM (house seam style,
/// cf. the platforms' <c>RestartRunner</c>).</summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="fileName"/> with <paramref name="args"/> (no shell), optionally feeding
    /// <paramref name="standardInput"/>. Returns the result; throws when the process cannot be started at all — the
    /// production runner adds the #245 failure: <see cref="ProcessTimeoutException"/> after
    /// <see cref="ProcessRunner.DefaultTimeout"/>.</summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null);

    /// <summary>The bounded overload (#245): if the command does not finish within <paramref name="timeout"/> its whole
    /// process tree is killed and <see cref="ProcessTimeoutException"/> is thrown. A default interface member so every
    /// existing fake compiles unchanged; a fake that does not bound the wait simply forwards to the base overload.</summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout, string? standardInput = null)
        => Run(fileName, args, standardInput);
}

/// <summary>The production <see cref="IProcessRunner"/> — <c>UseShellExecute=false</c>, no shell parsing, draining
/// stdout/stderr concurrently so a chatty helper can never stall the installer on a full pipe. Every wait is bounded
/// (#245): on expiry the process tree is killed and <see cref="ProcessTimeoutException"/> names the hung command.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>The #245 default for a host command — no installer or Connect-path command may hold its caller longer;
    /// per-site call sites pass their own (probes seconds, installs tens of seconds). Passing
    /// <see cref="Timeout.InfiniteTimeSpan"/> opts out of the bound.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The explicit service-lifecycle bound (#245 review): a <c>systemctl stop</c>/<c>start</c> in the
    /// install/restore flows may legitimately outlast <see cref="DefaultTimeout"/> (a loaded host, a slow unit's
    /// teardown), and a best-effort caller would silently read that as a failed stop/start — 60 s gives the slow-but-valid
    /// case room while still bounding the wait. Probes (<c>is-active</c>, <c>cat</c>) keep their shorter bounds.</summary>
    public static readonly TimeSpan ServiceLifecycleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Separate bounded wait for the two stream drains — a daemonized grandchild that inherited the write end
    /// dies with the tree kill, and the drains close with it; that must not resurrect the unbounded wait.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Bounded grace for the drains to close after the timeout kill, purely so the thrown message can carry
    /// what the command printed before it hung.</summary>
    private static readonly TimeSpan DrainGraceAfterKill = TimeSpan.FromSeconds(2);

    private static readonly char[] QuoteWorthy = [' ', '\t', '\n', '\''];

    /// <inheritdoc />
    public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        => Run(fileName, args, DefaultTimeout, standardInput);

    /// <inheritdoc />
    public ProcessResult Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout, string? standardInput = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;

        // Begin the bounded drains BEFORE feeding stdin: a child that wants to talk before it reads its input can
        // block our stdin write on a full stdout pipe — with the drains already running that write completes
        // instead of parking the caller on an unbounded wait before the bounded one ever starts.
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (standardInput is not null)
        {
            p.StandardInput.Write(standardInput);
            p.StandardInput.Close();
        }

        var milliseconds = timeout.TotalMilliseconds >= int.MaxValue ? int.MaxValue : (int)Math.Ceiling(timeout.TotalMilliseconds);
        if (!p.WaitForExit(milliseconds))
        {
            KillTree(p);
            DrainsClosed(stdout, stderr, DrainGraceAfterKill);
            throw Fail(Describe(fileName, args), $"timed out after {timeout:c} and the process tree was killed", stdout, stderr);
        }

        var exitCode = p.ExitCode;
        if (!DrainsClosed(stdout, stderr, DrainTimeout))
        {
            // The child exited yet its write ends stayed open — only a descendant that inherited the pipes can do
            // that. Kill the tree so the pipes close; if they still refuse, bounded beats hung.
            KillTree(p);
            if (!DrainsClosed(stdout, stderr, DrainTimeout))
            {
                throw Fail(
                    Describe(fileName, args),
                    $"exited with code {exitCode} but kept stdout/stderr open beyond {DrainTimeout:c} even after its process tree was killed",
                    stdout,
                    stderr);
            }
        }

        return new ProcessResult(exitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    /// <summary>The one argument tokenizer for every string-form call site (#245 review): splits a composed command line
    /// the way <c>ProcessStartInfo(string, string)</c> did — spaces separate, double quotes group (quotes stripped), so a
    /// quoted payload survives as one argument — where the inlined <c>Split(' ')</c> used to cut it in half. Empty tokens
    /// are dropped (every former naive site passed <c>RemoveEmptyEntries</c>). Current emitted inputs carry no quotes, so
    /// behavior is unchanged; the two tokenizers simply became one.</summary>
    public static IReadOnlyList<string> SplitArguments(string arguments)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in arguments)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == ' ' && !inQuotes)
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    private static bool DrainsClosed(Task<string> stdout, Task<string> stderr, TimeSpan bound)
    {
        try
        {
            return Task.WaitAll(new Task[] { stdout, stderr }, bound);
        }
        catch (AggregateException)
        {
            return true; // a stream read faulted — the drain is over; GetAwaiter() below rethrows it unchanged
        }
    }

    private static void KillTree(Process p)
    {
        try
        {
            p.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // The tree is already gone (the exit raced the timed-out wait, or a member was reaped mid-walk) — killing
            // it was the goal, and a Kill failure must never mask the timeout report.
        }
    }

    private static ProcessTimeoutException Fail(string command, string reason, Task<string> stdout, Task<string> stderr)
        => new($"{command}: {reason}. stdout: {Partial(stdout)}, stderr: {Partial(stderr)}");

    private static string Partial(Task<string> drain)
    {
        if (!drain.IsCompletedSuccessfully)
        {
            return "<not closed>";
        }

        var text = drain.Result.Trim();
        if (text.Length == 0)
        {
            return "<empty>";
        }

        return text.Length <= 400 ? text : text[..400] + "…";
    }

    private static string Describe(string fileName, IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return fileName;
        }

        return $"{fileName} {string.Join(' ', args.Select(a => a.IndexOfAny(QuoteWorthy) >= 0 ? $"'{a}'" : a))}";
    }
}
