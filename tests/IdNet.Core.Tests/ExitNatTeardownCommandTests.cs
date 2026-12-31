using IdNet.Core.Install;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>#247 (uninstall and exit-role changes must remove host state), the Core half: <see cref="ExitNode.TeardownNat"/>
/// is the exact counterpart of <see cref="ExitNode.SetupNat"/> — jump deletes first, then flush + chain delete, every
/// command best-effort (an absent jump/chain is a silent success, which is what makes the teardown idempotent). Proved
/// through a recording <see cref="IProcessRunner"/>: no iptables is ever spawned from tests. Spec #624: <see cref="ExitNode"/>
/// is <c>IdNet.Core</c> code, so this half moved here from IdNet.Client.Core.Tests (ownership by where the code lives) —
/// the engine-session half (a disconnect of an exit-role session tears the NAT down exactly once) stays there, its
/// subject being the Client.Core engine.</summary>
public class ExitNatTeardownCommandTests
{
    private static readonly string[] ExpectedCommands =
    [
        "iptables -t nat -D POSTROUTING -j IDNET",
        "iptables -t nat -D POSTROUTING -g IDNET",
        "iptables -t nat -F IDNET",
        "iptables -t nat -X IDNET",
        "iptables -D FORWARD -j IDFWD",
        "iptables -D FORWARD -g IDFWD",
        "iptables -F IDFWD",
        "iptables -X IDFWD",
        // spec #639: the ip6tables twins of the two chains — a host that never took the v6 half reads as clean,
        // exactly like a v4-only host reading the v4 half above.
        "ip6tables -t nat -D POSTROUTING -j IDNET6",
        "ip6tables -t nat -F IDNET6",
        "ip6tables -t nat -X IDNET6",
        "ip6tables -D FORWARD -j IDFWD6",
        "ip6tables -F IDFWD6",
        "ip6tables -X IDFWD6",
    ];

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public Func<ProcessResult>? Answer { get; init; }

        public bool Throw { get; init; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add($"{fileName} {string.Join(' ', args)}");
            if (Throw)
            {
                throw new InvalidOperationException("cannot spawn iptables");
            }

            return Answer?.Invoke() ?? new ProcessResult(0, "", "");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_nat_emits_the_exact_command_sequence()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // a documented no-op off Linux — the spawn-shape contract is the Linux one
        }

        var runner = new RecordingRunner();
        ExitNode.TeardownNat(runner);
        Assert.Equal(ExpectedCommands, runner.Calls);
        Assert.Equal(ExpectedCommands, ExitNode.TeardownNatCommands().Select(c => c.ToString())); // execution matches the declared list
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_nat_is_idempotent_when_the_host_holds_nothing()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { Answer = () => new ProcessResult(1, "", "No chain/target/match by that name") };
        var first = Record.Exception(() => ExitNode.TeardownNat(runner));
        var second = Record.Exception(() => ExitNode.TeardownNat(runner));
        Assert.Null(first);
        Assert.Null(second); // deleting absent jumps/chains never throws — twice in a row is still fine
        Assert.Equal(ExpectedCommands.Length * 2, runner.Calls.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_nat_survives_a_runner_that_throws()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { Throw = true };
        Assert.Null(Record.Exception(() => ExitNode.TeardownNat(runner))); // best effort by contract
        Assert.Equal(ExpectedCommands.Length, runner.Calls.Count); // a failing command never aborts the drain
    }
}
