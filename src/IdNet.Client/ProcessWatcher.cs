using System.Diagnostics;
using IdNet.Core;

namespace IdNet.Client;

/// <summary>Maintains the cgroup membership that extended-mode app routing marks on. nftables has no PID
/// matching, so matched processes are moved into a leaf under /sys/fs/cgroup/idnet/ and one static rule
/// (<see cref="IdNet.Core.AppRouting.SetupAppCommands"/>) marks every socket whose cgroup lives there. The watcher
/// re-scans /proc on an interval and converges the leaf's membership onto "PIDs matching any enabled rule": new
/// matches are moved in (their origin cgroup is remembered), non-matches are restored to their origin, so a
/// process that stops matching — or a disconnect — leaves no residue. Rules are snapshotted at Start; mid-session
/// edits apply on the next connect.</summary>
public sealed class ProcessWatcher : IDisposable
{
    private const string CgroupRoot = "/sys/fs/cgroup";

    private readonly List<AppRule> _rules;
    private readonly bool _needExePath; // any rule matches by full exe path → readlink is required during scans
    private readonly Action<string>? _diag;
    private CancellationTokenSource? _cts;
    private Task? _task;
    private HashSet<int> _currentPids = [];
    private readonly Dictionary<int, string> _origins = new(); // pid -> cgroup path it was moved FROM (restored on removal/teardown)

    public ProcessWatcher(IReadOnlyList<AppRule> rules, Action<string>? diag = null)
    {
        _rules = rules.Where(r => r.Enabled).ToList();
        _needExePath = _rules.Any(r => !string.IsNullOrEmpty(r.ExePath));
        _diag = diag;
    }

    /// <summary>The cgroup v2 leaf holding the matched processes (null when this host has no usable unified hierarchy).</summary>
    internal static string? LeafProcsPath() => CgroupsAvailable() ? Path.Combine(CgroupRoot, AppRouting.CgroupName, "apps", "cgroup.procs") : null;

    /// <summary>A writable cgroup v2 (unified) hierarchy exists. Moving processes into it needs root — the client
    /// already requires CAP_NET_ADMIN for TUN/nftables/iptables.</summary>
    public static bool CgroupsAvailable() =>
        OperatingSystem.IsLinux() && File.Exists(Path.Combine(CgroupRoot, "cgroup.controllers"));

    public void Start()
    {
        if (_rules.Count == 0) return;
        var leaf = LeafProcsPath();
        if (leaf is null) throw new InvalidOperationException("no cgroup v2 hierarchy — per-app routing unavailable");
        Directory.CreateDirectory(Path.GetDirectoryName(leaf)!); // throws EPERM/EBUSY when we cannot own the leaf
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => Loop(_cts.Token));
    }

    public void Stop()
    {
        var task = _task;
        if (task is null) return; // never started (no rules / no cgroups)
        _cts?.Cancel();
        try { task.Wait(TimeSpan.FromSeconds(2)); } catch { }
        RestoreAll(); // the session is over: put every member back where it came from
        lock (_origins) _origins.Clear();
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
                    SyncMembership(matched);
                }
            }
            catch (Exception ex) { _diag?.Invoke($"process scan: {ex.Message}"); }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Converges the leaf's membership onto <paramref name="matched"/>: moves new matches in and restores
    /// former members that no longer match. Failures are per-PID best effort (a process may exit mid-move).</summary>
    private void SyncMembership(HashSet<int> matched)
    {
        var procs = LeafProcsPath();
        if (procs is null) return;
        var current = ReadMembers(procs);

        int added = 0, restored = 0, failed = 0;
        foreach (var pid in matched.Except(current))
        {
            string origin;
            try
            {
                // remember WHERE it lives BEFORE the move — after it, /proc/<pid>/cgroup shows our leaf.
                lock (_origins) _origins[pid] = ReadOriginCgroup(pid);
                WritePid(procs, pid);
                added++;
            }
            catch { failed++; } // ESRCH (exited), EPERM — the next cycle retries while it still matches
        }

        foreach (var pid in current.Except(matched))
        {
            string target;
            lock (_origins) target = _origins.Remove(pid, out var origin) ? origin : "/";
            try { WritePid(Path.Combine(CgroupRoot, target.TrimStart('/'), "cgroup.procs"), pid); restored++; }
            catch { /* exited or its scope is gone — the kernel already dropped it */ }
        }

        if (added > 0 || restored > 0) _diag?.Invoke($"app cgroups: +{added} in, -{restored} out ({matched.Count} matched){(failed > 0 ? $", {failed} failed" : "")}");
    }

    /// <summary>Teardown path: every remaining member goes back to its recorded origin (or the hierarchy root).</summary>
    private void RestoreAll()
    {
        var procs = LeafProcsPath();
        if (procs is null) return;
        foreach (var pid in ReadMembers(procs))
        {
            string target;
            lock (_origins) target = _origins.Remove(pid, out var origin) ? origin : "/";
            try { WritePid(Path.Combine(CgroupRoot, target.TrimStart('/'), "cgroup.procs"), pid); } catch { /* best effort */ }
        }
    }

    private static HashSet<int> ReadMembers(string procsPath)
    {
        var set = new HashSet<int>();
        try
        {
            foreach (var line in File.ReadLines(procsPath))
                if (int.TryParse(line.Trim(), out var pid)) set.Add(pid);
        }
        catch { /* leaf vanished mid-session — treat as empty */ }
        return set;
    }

    /// <summary>The unified-hierarchy path of the process's current cgroup ("0::&lt;path&gt;" in /proc/&lt;pid&gt;/cgroup), or "/" when unknown.</summary>
    private static string ReadOriginCgroup(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/cgroup"))
            {
                var parts = line.Split(':');
                if (parts.Length == 3 && parts[0] == "0") return string.IsNullOrEmpty(parts[2]) ? "/" : parts[2];
            }
        }
        catch { /* exited */ }
        return "/";
    }

    private static void WritePid(string procsPath, int pid) => File.AppendAllText(procsPath, pid + "\n");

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
                // readlink via /proc/pid/exe — only when some rule actually matches by path (it spawns a process per PID)
                if (_needExePath)
                {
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
                }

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
