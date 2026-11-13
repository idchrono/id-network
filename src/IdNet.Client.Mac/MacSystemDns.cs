using System.Diagnostics;
using System.Text.RegularExpressions;
using IdNet.Client.Platform;
using IdNet.Core.Dns;

namespace IdNet.Client.Mac;

/// <summary>The machine's current system DNS servers (plan system-dns #167): the resolver blocks of `scutil --dns` —
/// macOS' real answer, since /etc/resolv.conf is only a forwarding stub here. Addresses ride the shared
/// <see cref="DnsForwarderGrammar"/> filter (loopback/any/IPv6 out — every result is a valid plain forwarder entry),
/// sources are the resolver's interface name. Results cache for a few seconds: the web UI re-reads them on every
/// routing fetch and scutil is a process. NEVER throws — every failure reads as "not detected".</summary>
public static class MacSystemDns
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly object Gate = new();
    private static IReadOnlyList<SystemDnsServer>? _cache;
    private static DateTime _cachedAtUtc;

    /// <summary>Production entry point — see the class summary.</summary>
    public static IReadOnlyList<SystemDnsServer> Detect()
    {
        lock (Gate)
        {
            if (_cache is not null && DateTime.UtcNow - _cachedAtUtc < CacheTtl)
            {
                return _cache;
            }

            var result = ParseScutil(TryCapture("scutil", "--dns"));
            _cache = result;
            _cachedAtUtc = DateTime.UtcNow;
            return result;
        }
    }

    /// <summary>`resolver #N …` headers open a block; inside it <c>nameserver[i] : addr</c> rows and an
    /// <c>if_index : 4 (en0)</c> row — the name may come after the address, so addresses buffer per resolver and flush
    /// at the next header (the last block flushes at the end). Per-service/private resolvers count as servers too;
    /// global dedupe keeps first occurrence, order is the resolver order scutil prints.</summary>
    public static IReadOnlyList<SystemDnsServer> ParseScutil(string output)
    {
        var list = new List<SystemDnsServer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<string>();
        string? source = null;

        void Flush()
        {
            foreach (var address in pending)
            {
                if (seen.Add(address))
                {
                    list.Add(new SystemDnsServer(address, source ?? "macOS"));
                }
            }

            pending.Clear();
            source = null;
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("resolver ", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }

            var ns = Regex.Match(line, @"^nameserver(?:\[\d+\])?\s*:\s*(\S+)");
            if (ns.Success)
            {
                var address = ns.Groups[1].Value;
                if (IsPlainEntry(address))
                {
                    pending.Add(address);
                }

                continue;
            }

            var idx = Regex.Match(line, @"^if_index\s*:\s*\d+\s*\((?<l>[^)]+)\)");
            if (idx.Success)
            {
                source = idx.Groups["l"].Value;
            }
        }

        Flush();
        return list;
    }

    /// <summary>The one filter — an address is reportable exactly when the shared grammar reads it as a plain entry.</summary>
    private static bool IsPlainEntry(string token) =>
        DnsForwarderGrammar.TryParseEntry(token, out var kind, out _) && kind == DnsEntryKind.Plain;

    /// <summary>Read-only helper capture with a hard deadline — missing binary, non-zero exit, hang: all read as ""
    /// so detection just says "not detected" (the class's never-throw contract).</summary>
    private static string TryCapture(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(2000))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                return "";
            }

            return p.ExitCode == 0 ? stdout.Result : "";
        }
        catch (Exception e)
        {
            AppLog.Debug($"system-dns: `{fileName} {arguments}` unavailable: {e.Message}");
            return "";
        }
    }
}
