using IdNet.Client.Cli;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan control-channel-stealth-always-on: --stealth survives as a DEPRECATED no-op so existing systemd units /
/// scripts keep starting — it still parses, produces options identical to omitting it (the Stealth slot is gone from
/// StartOptions entirely), and warns exactly once per run. Warnings are collected through Parse's deprecationLog seam:
/// reading them back from the process-wide AppLog ring buffer raced under full-suite load (500-line eviction).</summary>
public sealed class DeprecatedStealthFlagTests
{
    private const string Usage = "usage: idnet-test";

    [Fact]
    public void Stealth_Still_Parses_And_Behaves_Exactly_Like_Omitting_It()
    {
        var warnings = new List<string>();
        var (opts, err) = CliOptions.Parse(["--stealth"], Usage, warnings.Add);
        Assert.Null(err);          // accepted — old units must not fail to start
        Assert.NotNull(opts);

        // Behaviorally IDENTICAL to running without the flag: same resolved options, field for field.
        var (without, _) = CliOptions.Parse([], Usage);
        Assert.Equal(without, opts);

        // …and exactly ONE deprecation warning handed to the sink.
        Assert.Single(warnings, w => w.Contains("--stealth is deprecated"));
    }

    [Fact]
    public void Repeated_Flag_Logs_The_Warning_Once_Per_Run_Not_Per_Occurrence()
    {
        var warnings = new List<string>();
        var (opts, err) = CliOptions.Parse(["--stealth", "--exit-node", "--stealth"], Usage, warnings.Add);
        Assert.Null(err);
        Assert.True(opts!.ExitNode); // the other flags parse untouched around the no-op

        Assert.Single(warnings, w => w.Contains("--stealth is deprecated"));
    }
}
