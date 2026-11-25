using System.Text;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan leak-guard-desktop task 04: the Windows guard's pure core — policy parse, profile args (inbound semantics
/// KEPT), the rule scripts pinned exactly, and the snapshot round-trip with its crash rules (a corrupt snapshot keeps the
/// block). Flows that run the exec seam follow WinDnsOverrideTests' posture: OS-gated inside the test (the gate is the
/// production contract), scripted runner, nothing real touched.</summary>
public class LeakGuardWinTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "leakguard-win-" + Guid.NewGuid().ToString("N"));
    private string StatePath => Path.Combine(_dir, "leak-guard.json");

    private static GuardPolicy Policy(string? tun = "idnet") => new(
        tun,
        ["203.0.113.9"],
        ControlTcpPort: 7777,
        ControlUdpPort: 7778,
        DoHAddresses: ["185.12.64.1"],
        LanCidrs: ["192.168.1.0/24", "fd00:beef::/64"]);

    // ---- pure builders, every host -----------------------------------------------------------------

    [Fact]
    public void ParseFirewallPolicy_ReadsTheCommaPair_KeepsVerbatim()
    {
        var shown = "\r\n ----------------------------------------------------------------------\r\n Domain Private\r\n Enabled Yes\r\n Firewall Policy                              BlockInbound,AllowOutbound\r\n Loops allowed Yes\r\n";
        Assert.Equal("BlockInbound,AllowOutbound", WinLeakGuard.ParseFirewallPolicy(shown));
        Assert.Null(WinLeakGuard.ParseFirewallPolicy("Enabled Yes\r\n")); // no policy line
        Assert.Null(WinLeakGuard.ParseFirewallPolicy("Firewall Policy garbage\r\n"));
        Assert.Null(WinLeakGuard.ParseFirewallPolicy(null));
    }

    [Fact]
    public void ProfileArgs_BlockOutbound_KeepTheFoundInboundSemantics()
    {
        // INPUT-shaped state is never ours to change: inbound stays exactly as found, outbound flips to block.
        Assert.Equal("advfirewall set currentprofile firewallpolicy=BlockInbound,blockoutbound",
            WinLeakGuard.BlockOutboundArgs("BlockInbound,AllowOutbound"));
        Assert.Equal("advfirewall set currentprofile firewallpolicy=AllowInbound,blockoutbound",
            WinLeakGuard.BlockOutboundArgs("AllowInbound,AllowOutbound"));
        // Restore re-applies the saved string verbatim.
        Assert.Equal("advfirewall set currentprofile firewallpolicy=BlockInbound,AllowOutbound",
            WinLeakGuard.RestorePolicyArgs("BlockInbound,AllowOutbound"));
    }

    [Fact]
    public void InstallScript_GroupsEveryAllowAndConvergesFirst()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.InstallScript(Policy(), @"C:\Program Files\idnet\idnet-client-windows.exe")));
        Assert.Contains("$ErrorActionPreference='Stop'", script);
        Assert.Contains("Get-NetFirewallRule -DisplayGroup 'idnet leak guard' -ErrorAction SilentlyContinue | Remove-NetFirewallRule", script); // crash convergence comes FIRST
        Assert.Contains(@"-Name 'idnet-guard-self' -DisplayName 'idnet leak guard: self' -Direction Outbound -Action Allow -Program 'C:\Program Files\idnet\idnet-client-windows.exe'", script);
        Assert.Contains("-Name 'idnet-guard-tunnel' -DisplayName 'idnet leak guard: tunnel' -Direction Outbound -Action Allow -InterfaceAlias 'idnet'", script);
        Assert.Contains("-Name 'idnet-guard-mesh' -DisplayName 'idnet leak guard: mesh' -Direction Outbound -Action Allow -RemoteAddress '100.64.0.0/10'", script);
        Assert.Contains("-Name 'idnet-guard-server-tcp' -DisplayName 'idnet leak guard: server-tcp' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 7777 -RemoteAddress '203.0.113.9'", script);
        Assert.Contains("-Name 'idnet-guard-server-udp' -DisplayName 'idnet leak guard: server-udp' -Direction Outbound -Action Allow -Protocol UDP -RemotePort 7778 -RemoteAddress '203.0.113.9'", script);
        Assert.Contains("-Name 'idnet-guard-doh' -DisplayName 'idnet leak guard: doh' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 443 -RemoteAddress '185.12.64.1'", script);
        Assert.Contains("-Name 'idnet-guard-lan' -DisplayName 'idnet leak guard: lan' -Direction Outbound -Action Allow -RemoteAddress '192.168.1.0/24,fd00:beef::/64'", script);
        Assert.DoesNotContain("-Direction Inbound", script); // the guard filters egress ONLY
    }

    [Fact] // plan dns-forwarding #135: one rule PAIR (UDP + TCP, entry port) per plain forwarder
    public void InstallScript_PlainForwarders_GetARulePairEach()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.InstallScript(
            Policy() with { PlainDnsAddresses = [("192.168.1.1", 5300)] }, "idnet")));
        Assert.Contains("-Name 'idnet-guard-plain-udp-192.168.1.1-5300' -DisplayName 'idnet leak guard: plain-udp-192.168.1.1-5300' -Direction Outbound -Action Allow -Protocol UDP -RemotePort 5300 -RemoteAddress '192.168.1.1'", script);
        Assert.Contains("-Name 'idnet-guard-plain-tcp-192.168.1.1-5300' -DisplayName 'idnet leak guard: plain-tcp-192.168.1.1-5300' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 5300 -RemoteAddress '192.168.1.1'", script);
        Assert.Contains("-Name 'idnet-guard-doh' -DisplayName 'idnet leak guard: doh' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 443 -RemoteAddress '185.12.64.1'", script); // DoH unchanged beside it
    }

    [Fact]
    public void InstallScript_WithoutSessionOrAddresses_SkipsTheirRules()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.InstallScript(
            new GuardPolicy(null, [], 7777, 7778, null, ["10.0.0.0/8"]), "idnet")));
        Assert.DoesNotContain("-InterfaceAlias", script);
        Assert.DoesNotContain("-RemoteAddress '203", script);
        Assert.DoesNotContain("doh", script);
        Assert.Contains("-RemoteAddress '10.0.0.0/8'", script);
        Assert.Contains("idnet-guard-mesh", script); // mesh belt is unconditional
        Assert.Contains("exit 0", script);
    }

    [Fact]
    public void Snapshot_RoundTripsAndRefusesCorrupt()
    {
        Directory.CreateDirectory(_dir);
        WinLeakGuard.SaveState(StatePath, new WinLeakGuard.State("BlockInbound,AllowOutbound"));
        var state = WinLeakGuard.LoadState(StatePath, out var corrupt);
        Assert.False(corrupt);
        Assert.Equal("BlockInbound,AllowOutbound", state!.FirewallPolicy);

        File.WriteAllText(StatePath, "{not json");
        Assert.Null(WinLeakGuard.LoadState(StatePath, out corrupt));
        Assert.True(corrupt); // "unknown — keep blocking", distinct from absent

        File.WriteAllText(StatePath, """{"FirewallPolicy":"wide open"}""");
        Assert.Null(WinLeakGuard.LoadState(StatePath, out corrupt));
        Assert.True(corrupt); // a policy string that cannot be re-applied verbatim is worthless

        Assert.Null(WinLeakGuard.LoadState(StatePath + ".absent", out corrupt));
        Assert.False(corrupt); // absent = nothing to restore, not corruption
    }

    // ---- flows over the exec seam (OS-gated, like WinDnsOverrideTests) --------------------------------

    [Fact]
    public void Install_SnapshotsBeforeAnything_ThenRules_ThenBlock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        Directory.CreateDirectory(_dir);
        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(0, exe == "netsh" && args.StartsWith("advfirewall show")
                ? "Firewall Policy                              BlockInbound,AllowOutbound"
                : "");
        };
        try
        {
            WinLeakGuard.Install(StatePath, Policy());
            Assert.Equal(
            [
                "netsh advfirewall show currentprofile",
                $"powershell {WinLeakGuard.Encoded(WinLeakGuard.InstallScript(Policy(), Environment.ProcessPath!))}",
                "netsh advfirewall set currentprofile firewallpolicy=BlockInbound,blockoutbound",
            ], calls); // snapshot first (its content is what a later restore re-applies), rules before the flip
            Assert.Equal("BlockInbound,AllowOutbound", WinLeakGuard.LoadState(StatePath)!.FirewallPolicy);
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact]
    public void Install_CrashRecovery_KeepsTheTrueOriginalSnapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        WinLeakGuard.SaveState(StatePath, new WinLeakGuard.State("AllowInbound,AllowOutbound")); // from before the crash
        var reads = 0;
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            if (args.StartsWith("advfirewall show"))
            {
                reads++; // must NEVER happen: the standing snapshot is the restore memory
            }

            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinLeakGuard.Install(StatePath, Policy());
            Assert.Equal(0, reads);
            Assert.Equal("AllowInbound,AllowOutbound", WinLeakGuard.LoadState(StatePath)!.FirewallPolicy);
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact]
    public void Remove_RestoresSavedPolicy_Verbatim_AndSpendsTheSnapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        WinLeakGuard.SaveState(StatePath, new WinLeakGuard.State("BlockInbound,AllowOutbound"));
        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinLeakGuard.Remove(StatePath);
            Assert.Equal(
            [
                $"powershell {WinLeakGuard.Encoded(WinLeakGuard.RemoveScript())}",
                "netsh advfirewall set currentprofile firewallpolicy=BlockInbound,AllowOutbound",
            ], calls);
            Assert.False(File.Exists(StatePath)); // memory spent
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact]
    public void Remove_CorruptSnapshot_DeletesMemory_KeepsTheBlock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        File.WriteAllText(StatePath, "{not json");
        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinLeakGuard.Remove(StatePath);
            Assert.Equal([$"powershell {WinLeakGuard.Encoded(WinLeakGuard.RemoveScript())}"], calls); // rules gone; policy UNKNOWN → block stands (leak-safe)
            Assert.False(File.Exists(StatePath));
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact]
    public void Remove_NothingInstalled_IsSilentlyDone()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var calls = 0;
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls++;
            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinLeakGuard.Remove(StatePath); // never installed — only the group delete ran, no policy calls, no throw
            Assert.Equal(1, calls);
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    private static string Decode(string encoded)
    {
        const string marker = "-EncodedCommand ";
        var start = encoded.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return Encoding.Unicode.GetString(Convert.FromBase64String(encoded[start..]));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
