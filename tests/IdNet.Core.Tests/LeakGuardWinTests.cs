using System.Net;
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseFirewallPolicy_ReadsTheCommaPair_KeepsVerbatim()
    {
        var shown = "\r\n ----------------------------------------------------------------------\r\n Domain Private\r\n Enabled Yes\r\n Firewall Policy                              BlockInbound,AllowOutbound\r\n Loops allowed Yes\r\n";
        Assert.Equal("BlockInbound,AllowOutbound", WinLeakGuard.ParseFirewallPolicy(shown));
        Assert.Null(WinLeakGuard.ParseFirewallPolicy("Enabled Yes\r\n")); // no policy line
        Assert.Null(WinLeakGuard.ParseFirewallPolicy("Firewall Policy garbage\r\n"));
        Assert.Null(WinLeakGuard.ParseFirewallPolicy(null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
        Assert.DoesNotContain("idnet leak guard carve", script); // spec #373 invariant: the guard's convergence touches ONLY its own literal group — the carve-out contents outlive every arm/refresh natively
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: one rule PAIR (UDP + TCP, entry port) per plain forwarder
    public void InstallScript_PlainForwarders_GetARulePairEach()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.InstallScript(
            Policy() with { PlainDnsAddresses = [("192.168.1.1", 5300)] }, "idnet")));
        Assert.Contains("-Name 'idnet-guard-plain-udp-192.168.1.1-5300' -DisplayName 'idnet leak guard: plain-udp-192.168.1.1-5300' -Direction Outbound -Action Allow -Protocol UDP -RemotePort 5300 -RemoteAddress '192.168.1.1'", script);
        Assert.Contains("-Name 'idnet-guard-plain-tcp-192.168.1.1-5300' -DisplayName 'idnet leak guard: plain-tcp-192.168.1.1-5300' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 5300 -RemoteAddress '192.168.1.1'", script);
        Assert.Contains("-Name 'idnet-guard-doh' -DisplayName 'idnet leak guard: doh' -Direction Outbound -Action Allow -Protocol TCP -RemotePort 443 -RemoteAddress '185.12.64.1'", script); // DoH unchanged beside it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- carve-out scripts (spec #373): the per-destination guard allows' own surface -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CarveRuleName_Colons_Never_Reach_The_Name()
    {
        Assert.Equal("idnet-carve-203.0.113.9", WinLeakGuard.CarveRuleName(IPAddress.Parse("203.0.113.9"))); // dots stay — an address never contains a dash, so the name maps back to exactly one address
        Assert.Equal("idnet-carve-2001-db8--1", WinLeakGuard.CarveRuleName(IPAddress.Parse("2001:db8::1")));
        Assert.Equal("idnet-carve---1", WinLeakGuard.CarveRuleName(IPAddress.IPv6Loopback)); // ::1
        Assert.DoesNotContain(':', WinLeakGuard.CarveRuleName(IPAddress.Parse("2001:db8::1"))); // the address itself rides -RemoteAddress untouched — only the NAME is sanitized
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CarveAllowScript_ConvergesByName_ThenAdds_ToTheCarveGroup()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.CarveAllowScript(IPAddress.Parse("203.0.113.9"))));
        Assert.Contains("$ErrorActionPreference='Stop'", script);
        Assert.Contains("Get-NetFirewallRule -Name 'idnet-carve-203.0.113.9' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;", script); // converge first: a re-apply never fails on "rule already exists"
        Assert.Contains("-DisplayGroup 'idnet leak guard carve' -Name 'idnet-carve-203.0.113.9' -DisplayName 'idnet leak guard carve: 203.0.113.9' -Direction Outbound -Action Allow -RemoteAddress '203.0.113.9' -Profile Any", script);
        Assert.True(script.IndexOf("Remove-NetFirewallRule", StringComparison.Ordinal) < script.IndexOf("New-NetFirewallRule", StringComparison.Ordinal));
        Assert.Contains("exit 0", script);
        Assert.Contains("exit 1", script); // the ADD is not quiet: a failure fails the script so AddCarveAllow throws and the router retries
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CarveAllowScript_V6_NameIsSanitized_AddressRidesVerbatim()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.CarveAllowScript(IPAddress.Parse("2001:db8::1"))));
        Assert.Contains("-Name 'idnet-carve-2001-db8--1'", script); // the colons never reach the rule name
        Assert.Contains("-RemoteAddress '2001:db8::1'", script);    // the address itself is verbatim
        Assert.Contains("-DisplayName 'idnet leak guard carve: 2001:db8::1'", script);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CarveRemoveAndDrainScripts_TouchOnlyTheCarveSurface()
    {
        var remove = Decode(WinLeakGuard.Encoded(WinLeakGuard.CarveRemoveScript(IPAddress.Parse("203.0.113.9"))));
        Assert.Contains("Get-NetFirewallRule -Name 'idnet-carve-203.0.113.9' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;exit 0}", remove);
        Assert.DoesNotContain("DisplayGroup", remove); // one rule by name, nothing else in the store

        var drain = Decode(WinLeakGuard.Encoded(WinLeakGuard.CarveDrainScript()));
        Assert.Contains("Get-NetFirewallRule -DisplayGroup 'idnet leak guard carve' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;exit 0}", drain);
        Assert.DoesNotContain("-DisplayGroup 'idnet leak guard' ", drain); // the guard group itself stands — #319: cleanup-routing never lifts the guard
        Assert.DoesNotContain("-Name 'idnet-carve", drain); // the WHOLE group, not per-name: a state file lost to a crash still drains
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RemoveScript_DeletesBothGroups_InOneInvocation()
    {
        var script = Decode(WinLeakGuard.Encoded(WinLeakGuard.RemoveScript()));
        Assert.Contains("Get-NetFirewallRule -DisplayGroup 'idnet leak guard' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;", script);
        Assert.Contains("Get-NetFirewallRule -DisplayGroup 'idnet leak guard carve' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue;", script); // spec #373: disarm is session teardown — the carve allows go with the guard
        Assert.Equal(1, script.Split("try{").Length - 1); // ONE try block = ONE powershell invocation (Remove_NothingInstalled_IsSilentlyDone pins calls==1)
        Assert.Equal(1, script.Split("exit 0").Length - 1);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373
    public void AddCarveAllow_RunsTheEncodedCarveScript_AndThrowsWithTheToolOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        var ip = IPAddress.Parse("203.0.113.9");
        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinLeakGuard.AddCarveAllow(ip);
            Assert.Equal([$"powershell {WinLeakGuard.Encoded(WinLeakGuard.CarveAllowScript(ip))}"], calls);
        }
        finally { WinDnsOverride.ExecOverride = null; }

        WinDnsOverride.ExecOverride = (exe, args) => new WinDnsOverride.ExecResult(1, "New-NetFirewallRule: access denied");
        try
        {
            var ex = Assert.Throws<Exception>(() => WinLeakGuard.AddCarveAllow(ip)); // the add is NOT quiet: the router retries on its next change
            Assert.Contains("203.0.113.9", ex.Message);
            Assert.Contains("access denied", ex.Message); // the failing tool's output rides the message
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373
    public void RemoveCarveAllow_And_Drain_NeverThrow_OnSpawnFailureOrNonZeroExit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        var ip = IPAddress.Parse("203.0.113.9");
        WinDnsOverride.ExecOverride = (exe, args) => throw new InvalidOperationException("spawn denied");
        try
        {
            WinLeakGuard.RemoveCarveAllow(ip); // best effort by contract: even a spawn failure is swallowed
            WinLeakGuard.DrainCarveRules();
        }
        finally { WinDnsOverride.ExecOverride = null; }

        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(1, "boom"); // exit code ignored by contract: the scripts are silent-continue
        };
        try
        {
            WinLeakGuard.RemoveCarveAllow(ip);
            WinLeakGuard.DrainCarveRules();
            Assert.Equal(
            [
                $"powershell {WinLeakGuard.Encoded(WinLeakGuard.CarveRemoveScript(ip))}",
                $"powershell {WinLeakGuard.Encoded(WinLeakGuard.CarveDrainScript())}",
            ], calls);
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
