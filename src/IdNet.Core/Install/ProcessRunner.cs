using System.Diagnostics;

namespace IdNet.Core.Install;

/// <summary>One finished helper-process invocation: exit code plus captured streams. A nonzero exit is a RESULT, not an
/// exception — the installers turn it into an actionable message ("cannot write …", "systemctl … failed: …").</summary>
/// <param name="ExitCode">The process exit code.</param>
/// <param name="StandardOutput">Captured stdout (possibly empty).</param>
/// <param name="StandardError">Captured stderr (possibly empty).</param>
public readonly record struct ProcessResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>The only way the installers touch the outside world (systemctl, launchctl, sc.exe, useradd, chown, tar, the
/// installed binary's <c>--version</c>). Production is <see cref="ProcessRunner"/>; tests inject a recording fake, so
/// the whole install/update/uninstall matrix is provable in CI without a systemd, launchd or SCM (house seam style,
/// cf. the platforms' <c>RestartRunner</c>).</summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="fileName"/> with <paramref name="args"/> (no shell), optionally feeding
    /// <paramref name="standardInput"/>. Returns the result; throws only when the process cannot be started at all.</summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null);
}

/// <summary>The production <see cref="IProcessRunner"/> — <c>UseShellExecute=false</c>, no shell parsing, draining
/// stdout/stderr concurrently so a chatty helper can never stall the installer on a full pipe.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <inheritdoc />
    public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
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
        if (standardInput is not null)
        {
            p.StandardInput.Write(standardInput);
            p.StandardInput.Close();
        }

        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return new ProcessResult(p.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }
}
