using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Client;
using IdNet.Core.Install;
using IdNet.Core.Net;

namespace IdNet.Client.OpenWrt;

/// <summary>The OpenWrt DNS chain (spec #380, Approach §3): dnsmasq holds <c>:53</c> for the LAN, so the session
/// resolver binds an alternate loopback address (the engine's existing bind-fallback ladder, selected by
/// <c>DnsRedirectUsesSystemResolver = true</c>) and dnsmasq forwards EVERY query to it through a UCI upstream —
/// <c>dhcp.@dnsmasq[0]</c> <c>noresolv='1'</c> + <c>server='&lt;resolver&gt;#&lt;port&gt;'</c>. The resolver answers the
/// <c>idnet.</c> zone and forwards foreign names to the WAN resolvers (<see cref="OpenWrtSystemDns"/>), so a LAN client
/// resolves <c>nas.default.idnet</c> to the overlay IP and a foreign name resolves with no loop. LAN queries flow
/// through the session resolver, so DNS observation sees them and domain rows steer LAN traffic. The system-path proof
/// is a fresh name resolved through dnsmasq (the OS resolver) counted by the session resolver.
/// <para/>
/// The original dnsmasq upstream config is SNAPSHOTTED before the change and restored on teardown / failure /
/// <c>cleanup-routing</c> (the snapshot persists under the client state dir so a crashed run is restorable) — the
/// router is never left without upstreams. Every command string lives here, pure and testable NetConfig-style. A
/// dnsmasq restart briefly drops LAN DNS (the accepted residual risk); the upstream is re-applied on network changes.</summary>
public static class OpenWrtDns
{
    /// <summary>The persisted dnsmasq snapshot (under the client state dir): survives a crashed run so
    /// <c>cleanup-routing</c> can restore the operator's upstreams. Absent = we own no dnsmasq change.</summary>
    internal static string SnapshotPath => Path.Combine(ConfigPaths.Directory, "openwrt-dns.json");

    /// <summary>The dnsmasq options we own while the redirect stands: the original <c>noresolv</c> (null = unset) and
    /// the original <c>server</c> list (the upstreams dnsmasq had before we pointed it at the session resolver).</summary>
    public sealed record DnsSnapshot(string? NoResolv, IReadOnlyList<string> Servers);

    /// <summary>The ordered upstream install (exposed for tests; no execution): <c>noresolv=1</c> (dnsmasq must not
    /// read resolv.conf — that points back at itself), replace the server list with the single session-resolver
    /// upstream, commit, restart dnsmasq. The resolver address is the loopback the engine ACTUALLY bound (the
    /// bind-fallback pick), the port its actual port — never assumed <c>127.0.0.1:53</c>.</summary>
    public static IReadOnlyList<NetCommand> InstallCommands(string resolverAddress, int port) =>
    [
        new("uci", "set dhcp.@dnsmasq[0].noresolv=1"),
        new("uci", "delete dhcp.@dnsmasq[0].server", Quiet: true),
        new("uci", $"add_list dhcp.@dnsmasq[0].server={resolverAddress}#{port}"),
        new("uci", "commit dhcp"),
        new("/etc/init.d/dnsmasq", "restart"),
    ];

    /// <summary>The ordered restore (exposed for tests; no execution): <c>noresolv</c> back to its captured value
    /// (unset → delete), the original server list back, commit, restart dnsmasq. Restoring never leaves dnsmasq
    /// without upstreams.</summary>
    public static IReadOnlyList<NetCommand> RestoreCommands(DnsSnapshot snapshot) =>
    [
        snapshot.NoResolv is null
            ? new NetCommand("uci", "delete dhcp.@dnsmasq[0].noresolv", Quiet: true)
            : new NetCommand("uci", $"set dhcp.@dnsmasq[0].noresolv={snapshot.NoResolv}"),
        new("uci", "delete dhcp.@dnsmasq[0].server", Quiet: true),
        .. snapshot.Servers.Select(s => new NetCommand("uci", $"add_list dhcp.@dnsmasq[0].server={s}")),
        new("uci", "commit dhcp"),
        new("/etc/init.d/dnsmasq", "restart"),
    ];

    /// <summary>Parses <c>uci show dhcp.@dnsmasq[0]</c> into the snapshot (pure, exposed for tests): the
    /// <c>noresolv</c> value and the <c>server</c> list, single-quoted UCI tokens. Other options are ignored; an
    /// absent option reads as null / empty.</summary>
    public static DnsSnapshot ParseSnapshot(string uciShow)
    {
        string? noresolv = null;
        var servers = new List<string>();
        foreach (var raw in uciShow.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq];
            var value = line[(eq + 1)..];
            if (key.EndsWith(".noresolv", StringComparison.Ordinal))
            {
                noresolv = Unquote(value).FirstOrDefault();
            }
            else if (key.EndsWith(".server", StringComparison.Ordinal))
            {
                servers.AddRange(Unquote(value));
            }
        }

        return new DnsSnapshot(noresolv, servers);
    }

    /// <summary>The single-quoted tokens of a UCI value (<c>'1'</c> → [1]; <c>'a' 'b'</c> → [a, b]).</summary>
    private static List<string> Unquote(string value) =>
        [.. Regex.Matches(value, "'([^']*)'").Select(m => m.Groups[1].Value)];

    /// <summary>Parses the persisted snapshot file (#452): the record, or <c>null</c> for empty, truncated or
    /// non-JSON text — a partial write (ENOSPC mid-write, a power cut) must never read as "idnet owns nothing"
    /// nor as a snapshot, so the recovery rules decide instead.</summary>
    public static DnsSnapshot? ParseSnapshotFile(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DnsSnapshot>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The OpenWrt default dnsmasq state (no <c>noresolv</c>, no server list) — what a stuck redirect
    /// resets to when the snapshot that would restore the operator's own upstreams is unreadable.</summary>
    public static DnsSnapshot StockSnapshot => new(null, []);

    /// <summary>Whether a live dnsmasq section carries idnet's redirect signature (#452): <c>noresolv='1'</c> and
    /// every server a loopback <c>address#port</c> upstream — exactly what <see cref="InstallCommands"/> writes.
    /// Anything else is the operator's own config, never idnet's to reset.</summary>
    public static bool LooksRedirected(DnsSnapshot live) =>
        live.NoResolv == "1"
        && live.Servers.All(s =>
        {
            var hash = s.IndexOf('#');
            if (hash <= 0)
            {
                return false;
            }

            return IPAddress.TryParse(s[..hash], out var address)
                && IPAddress.IsLoopback(address)
                && int.TryParse(s[(hash + 1)..], out var port)
                && port is > 0 and <= 65535;
        });

    /// <summary>The restore plan for a teardown / <c>cleanup-routing</c> (#452): a parsable snapshot restores
    /// exactly what it captured; an unparsable one restores the stock dnsmasq ONLY while the live section carries
    /// the redirect signature (a stuck idnet redirect), and plans nothing when the operator's own config stands —
    /// their upstreams were never changed, so they are never wiped.</summary>
    public static IReadOnlyList<NetCommand> RestorePlan(DnsSnapshot? saved, DnsSnapshot live) =>
        saved is not null
            ? RestoreCommands(saved)
            : LooksRedirected(live) ? RestoreCommands(StockSnapshot) : [];

    /// <summary>What a recaptured snapshot holds when the previous one is unreadable (#452): the stock dnsmasq
    /// over a live redirect (a crashed run's stuck state), the live section otherwise — the operator's own
    /// upstreams are snapshotted, never overwritten with stock.</summary>
    public static DnsSnapshot RecaptureSnapshot(DnsSnapshot live) =>
        LooksRedirected(live) ? StockSnapshot : live;

    // ---- production execution -----------------------------------------------------------------------------------

    /// <summary>Point dnsmasq at the session resolver (snapshot first, then converge the upstream). Needs root.
    /// <paramref name="serverAddress"/> is the loopback the resolver actually holds (null = plain loopback);
    /// <paramref name="localPort"/> its port. Throws with the failing command's stderr — the engine degrades the
    /// session to system DNS on a failure (and the snapshot is restored).</summary>
    public static void InstallUpstream(int localPort, IPAddress? serverAddress = null)
    {
        var address = (serverAddress ?? IPAddress.Loopback).ToString();
        try
        {
            if (!File.Exists(SnapshotPath))
            {
                var snapshot = ParseSnapshot(Capture("uci", "show dhcp.@dnsmasq[0]"));
                SaveSnapshot(snapshot);
            }
            else if (ParseSnapshotFile(File.ReadAllText(SnapshotPath)) is null)
            {
                // An unparsable snapshot (#452 — a partial write or a power cut): the live section decides what
                // the snapshot must hold, and the atomic writer replaces the broken file in one rename.
                var live = ParseSnapshot(Capture("uci", "show dhcp.@dnsmasq[0]"));
                SaveSnapshot(RecaptureSnapshot(live));
                AppLog.Warn("dns: the saved dnsmasq snapshot was unreadable — recaptured from the live dnsmasq config");
            }

            NetConfig.RunAll(InstallCommands(address, localPort));
            AppLog.Info($"dns: dnsmasq upstream → session resolver {address}#{localPort} (LAN queries observed; snapshot saved for restore)");
        }
        catch
        {
            Restore(); // a failed install must not leave dnsmasq pointed at a resolver that is not there
            throw;
        }
    }

    /// <summary>Restores the operator's dnsmasq upstreams from the snapshot (best effort, never throws) — session
    /// teardown, a failed install, and <c>cleanup-routing</c>. Absent snapshot = nothing we own. An unparsable
    /// snapshot never loops (#452): the live section is read, and the redirect signature decides between the stock
    /// reset (a stuck idnet redirect) and leaving the operator's config alone; the file is deleted either way.</summary>
    public static void Restore()
    {
        try
        {
            if (!File.Exists(SnapshotPath))
            {
                return;
            }

            var snapshot = ParseSnapshotFile(File.ReadAllText(SnapshotPath));
            if (snapshot is not null)
            {
                NetConfig.RunAll(RestoreCommands(snapshot));
                File.Delete(SnapshotPath);
                AppLog.Info("dns: dnsmasq upstreams restored (the session resolver redirect is gone)");
                return;
            }

            var live = ParseSnapshot(Capture("uci", "show dhcp.@dnsmasq[0]"));
            var plan = RestorePlan(null, live);
            if (plan.Count > 0)
            {
                NetConfig.RunAll(plan);
                AppLog.Warn("dns: the saved dnsmasq snapshot was unreadable — dnsmasq was reset to the stock config (noresolv and the server list removed); re-add your own upstreams: uci add_list dhcp.@dnsmasq[0].server=<upstream>; uci commit dhcp; /etc/init.d/dnsmasq restart");
            }
            else
            {
                AppLog.Warn("dns: the saved dnsmasq snapshot was unreadable, but the live dnsmasq config is not idnet's redirect — left untouched");
            }

            File.Delete(SnapshotPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"dns: could not restore dnsmasq upstreams ({ex.Message}) — restore manually: uci -q delete dhcp.@dnsmasq[0].noresolv; uci -q delete dhcp.@dnsmasq[0].server; uci commit dhcp; /etc/init.d/dnsmasq restart — then re-add your own upstreams");
        }
    }

    /// <summary>The snapshot save (#452): through <see cref="ServiceFiles.WriteSecretFile"/> — a temp file in the
    /// same directory, flushed and renamed over the target, so a crash mid-write can never leave a partial
    /// snapshot and "the file exists" again means "a complete snapshot was saved before the change".</summary>
    private static void SaveSnapshot(DnsSnapshot snapshot) =>
        ServiceFiles.WriteSecretFile(SnapshotPath, JsonSerializer.Serialize(snapshot));

    /// <summary>The cleanup-routing leftovers probe: true when we own a dnsmasq change (the snapshot stands). A
    /// crashed run's redirect is restorable exactly while this file exists.</summary>
    public static bool LeftoversPresent() => File.Exists(SnapshotPath);

    private static readonly ProcessRunner Runner = new();
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private static string Capture(string fileName, string arguments)
    {
        var result = Runner.Run(fileName, ProcessRunner.SplitArguments(arguments), ProbeTimeout);
        if (result.ExitCode != 0)
        {
            throw new Exception($"`{fileName} {arguments}` failed: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }
}
