using System.Diagnostics;

namespace IdNet.Desktop;

public sealed class ProcessWatcher : IDisposable
{
    private readonly List<AppRule> _rules;
    private readonly Action<IReadOnlyList<int>> _onPidsChanged;
    private readonly Action<string>? _diag;
    private CancellationTokenSource? _cts;
    private Task? _task;
    private HashSet<int> _currentPids = [];

    public ProcessWatcher(IReadOnlyList<AppRule> rules, Action<IReadOnlyList<int>> onPidsChanged, Action<string>? diag = null)
    {
        _rules = rules.Where(r => r.Enabled).ToList();
        _onPidsChanged = onPidsChanged;
        _diag = diag;
    }

    public void Start()
    {
        if (_rules.Count == 0) return;
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => Loop(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _task?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts?.Dispose();
        _cts = null;
        _task = null;
    }

    public void Dispose() => Stop();

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var matched = ScanProcesses();
                if (!matched.SetEquals(_currentPids))
                {
                    _currentPids = matched;
                    _onPidsChanged([.. matched]);
                }
            }
            catch (Exception ex) { _diag?.Invoke($"process scan: {ex.Message}"); }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private HashSet<int> ScanProcesses()
    {
        var result = new HashSet<int>();
        if (!OperatingSystem.IsLinux()) return result;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(dir);
            if (!int.TryParse(name, out var pid)) continue;
            try
            {
                var commPath = Path.Combine(dir, "comm");
                if (!File.Exists(commPath)) continue;
                var comm = File.ReadAllText(commPath).Trim();
                string? exePath = null;
                try { exePath = Path.GetFullPath(Path.Combine(dir, "exe")); } catch { }
                // readlink via /proc/pid/exe
                try
                {
                    var psi = new ProcessStartInfo("readlink", $"-f /proc/{pid}/exe")
                    {
                        RedirectStandardOutput = true,
                        UseShellExecute = false
                    };
                    using var p = Process.Start(psi)!;
                    exePath = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit();
                }
                catch { }

                foreach (var rule in _rules)
                {
                    if (!rule.Enabled) continue;
                    if (!string.IsNullOrEmpty(rule.ExePath))
                    {
                        if (exePath is not null && string.Equals(exePath, rule.ExePath, StringComparison.Ordinal))
                        {
                            result.Add(pid);
                            break;
                        }
                    }
                    else
                    {
                        if (string.Equals(comm, rule.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(pid);
                            break;
                        }
                    }
                }
            }
            catch { }
        }
        return result;
    }

    public static IReadOnlyList<ProcessInfo> ListRunningProcesses()
    {
        var list = new List<ProcessInfo>();
        if (!OperatingSystem.IsLinux()) return list;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(dir);
            if (!int.TryParse(name, out var pid)) continue;
            try
            {
                var commPath = Path.Combine(dir, "comm");
                if (!File.Exists(commPath)) continue;
                var comm = File.ReadAllText(commPath).Trim();
                string? exePath = null;
                string? cmdline = null;
                try
                {
                    var psi = new ProcessStartInfo("readlink", $"-f /proc/{pid}/exe")
                    {
                        RedirectStandardOutput = true,
                        UseShellExecute = false
                    };
                    using var p = Process.Start(psi)!;
                    exePath = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit();
                }
                catch { }
                try
                {
                    var cmdPath = Path.Combine(dir, "cmdline");
                    if (File.Exists(cmdPath))
                        cmdline = File.ReadAllText(cmdPath).Replace('\0', ' ').Trim();
                }
                catch { }
                list.Add(new ProcessInfo(pid, comm, exePath ?? "", cmdline ?? ""));
            }
            catch { }
        }
        return list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public sealed record ProcessInfo(int Pid, string Name, string ExePath, string Cmdline);
