namespace IdNet.Tests;

/// <summary>A target's own invariant broke on an input the contract accepts (e.g. <c>Wire.TryParse</c>
/// surfacing an undefined enum value, or the allocation-free <c>IpV4.TryFlow</c> allocating): never in any
/// allowed-exception set, so the harness reports it as a crash — the contract assertion stays honest about
/// what "in contract" means beyond the exception type.</summary>
internal sealed class FuzzInvariantViolation(string message) : Exception(message);

/// <summary>The mutation strategies the engine applies to a seed (spec #643). The case index rotates through
/// them, so every strategy runs across a sweep; within a strategy the committed seed plus the case index
/// fully determine the mutant (a seeded <see cref="Random"/> — never wall-clock, never thread-id).</summary>
internal enum MutationKind
{
    BitFlip,
    Truncate,
    Extend,
    Replace,
    Swap,
}

/// <summary>One committed seed: a valid sample of a target plus the numeric seed its mutants derive from.
/// Seeds are committed source (see <see cref="FuzzWireTargets"/>), so a failure reproduces exactly from the
/// seed alone — no run log, no corpus file, no environment.</summary>
/// <param name="Name">The seed's identity, carried into a failure's report.</param>
/// <param name="Seed">The numeric seed mixed into the mutant RNG (distinct per seed, fixed forever).</param>
/// <param name="Sample">The valid sample every mutant of this seed derives from.</param>
internal sealed record FuzzSeed(string Name, int Seed, byte[] Sample);

/// <summary>One entry point of a target under its documented contract. <paramref name="Run"/> feeds the
/// mutated bytes to the entry point (async where the product is — the stream framings); <paramref name="Allowed"/>
/// is the exception set the contract permits (empty = the entry point must never throw). Any other exception
/// type, or a hang beyond the harness budget, is a crash.</summary>
internal sealed record FuzzCheck(string Entry, Func<byte[], Task> Run, Type[] Allowed)
{
    /// <summary>The contract test: an exception the entry point is documented to raise (or a subtype of one
    /// it is documented to raise) is in contract; anything else is a crash.</summary>
    internal bool Allows(Exception e) => Allowed.Any(t => t.IsInstanceOfType(e));
}

/// <summary>A wire-facing parser under fuzz: its name plus the entry points (<see cref="FuzzCheck"/>s) the
/// sweep feeds every mutant to, each with its own contract.</summary>
internal sealed record FuzzTarget(string Name, IReadOnlyList<FuzzCheck> Checks);

/// <summary>One out-of-contract crash the sweep found: the entry point, the case and seed that produced it,
/// the mutant input, the minimized repro (the shrink step's output — what the failing test carries) and why
/// the run was a crash (the exception, or the hang).</summary>
internal sealed record FuzzFailure(string Target, string Entry, int CaseIndex, string SeedName, byte[] Input, byte[] Minimized, string Reason)
{
    /// <summary>The failure's report line: where, why, and the bytes — the mutant as generated and the minimal
    /// repro beside it, so the failing test message alone is enough to reproduce (the seed + case index + the
    /// minimized input).</summary>
    internal string Describe() =>
        $"{Target}/{Entry}, case #{CaseIndex}, seed '{SeedName}' — {Reason}\n" +
        $"  input:     {Convert.ToHexString(Input)}\n" +
        $"  minimized: {Convert.ToHexString(Minimized)}";
}

/// <summary>The outcome of one sweep: every crash it found (empty = the target survived) and how many cases
/// ran. <see cref="Report"/> is the failing test's message — it carries the minimized inputs.</summary>
internal sealed record FuzzSweepResult(string Target, IReadOnlyList<FuzzFailure> Failures, int CasesRun)
{
    internal bool Passed => Failures.Count == 0;

    internal string Report() =>
        $"{Target}: {Failures.Count} out-of-contract crash(es) over {CasesRun} case(s):\n" +
        string.Join("\n", Failures.Select(f => f.Describe()));
}

/// <summary>Spec #643: the seeded, in-repo fuzz harness over the wire-facing parsers — no libFuzzer, no new
/// dependency (the repo's dependency-light posture, #252); failures stay ordinary xUnit tests. Every case is
/// deterministic: the committed seed plus the case index fully determine the mutant, so a failure reproduces
/// exactly from the seed alone. A crash is any exception type outside the target's documented contract
/// (<see cref="FuzzCheck.Allows"/>, or a <see cref="FuzzInvariantViolation"/> the target's own assertions
/// raise) or a hang the per-case budget's outcome classification reads: a delegate that STARTED and never
/// finished is a hang, while a probe the storm's pool starvation queued (never started) gets the stall-class
/// grace first (#719) — with the suite's 120 s <see cref="TestTimeouts"/> net as the outer backstop. A crash
/// minimizes — remove/zero bytes until minimal — and the failing test carries the minimal input. The case
/// count defaults to a budget that fits the suite gate and scales with the <see cref="CasesEnvVar"/> env var
/// for a deeper extended sweep (out of the gate). Linked into the test project that owns the targets as a
/// plain source (the tests/Testing shared-infrastructure pattern, #621) — never a compiled helper
/// assembly.</summary>
internal static class FuzzHarness
{
    /// <summary>The default per-target case count: small enough that the whole sweep family stays well inside
    /// the suite gate (the parsers are microsecond-scale; the budget headroom is for the runner, not the parse).</summary>
    internal const int DefaultCasesPerTarget = 64;

    /// <summary>The env var that scales the per-target case count for a deeper extended sweep. Unset or
    /// unparseable falls back to <see cref="DefaultCasesPerTarget"/> — a typo never crashes the suite; the
    /// extended sweep is deliberately out of the default gate.</summary>
    internal const string CasesEnvVar = "IDNET_FUZZ_CASES";

    /// <summary>Inputs up to this length get the exhaustive BitFlip and Truncate families (every bit position
    /// flipped, every truncation length); every other strategy — and every strategy over longer inputs — gets
    /// one seeded random mutant per case.</summary>
    internal const int ExhaustiveFamilyMaxBytes = 16;

    /// <summary>The grace a probe whose delegate never STARTED within its per-case budget gets before the
    /// classification may read it as a hang: <see cref="TimingBudget.StallClass"/> + <see cref="TimingBudget.LoadFloor"/>
    /// — the measured stall class with the floor, the shape every stall-spanning ceiling carries. Issue #719:
    /// under a full-suite storm the pool starves a probe's queued delegate for the 16–26 s stall class, and a
    /// budget narrower than that class misread the stall as a hang (the shrink step then shrank a repro to an
    /// empty byte string). The grace only ever widens the wait for a probe that never started; a probe whose
    /// delegate starts within the budget takes none, so the fast pins stay fast.</summary>
    private static readonly TimeSpan StallGrace = TimingBudget.StallClass + TimingBudget.LoadFloor;

    /// <summary>The per-case hang budget in polling beats: <see cref="TimingBudget.Beat"/> turns it into a
    /// ceiling (beats × the 20 ms poll beat + the load floor). A target that outstays it — once a never-started
    /// probe has had its <see cref="StallGrace"/> (#719) — is a hang-crash; the hung task cannot be cancelled
    /// from here (the targets take CancellationToken.None) and leaks until the process ends — the suite's
    /// 120 s net is the outer backstop either way.</summary>
    private const int PerCaseBeats = 100;

    /// <summary>The minimized-input step budget cap: how many remove/zero probes one crash may spend before
    /// the shrink step stops and reports what it has.</summary>
    private const int MaxMinimizeSteps = 64;

    /// <summary>The per-case budget every sweep run rides — a <see cref="TimingBudget"/> like every other
    /// timing wait in the suite (#617), so the hang bound is a policy ratio, not an ad-hoc literal.</summary>
    private static TimingBudget PerCaseBudget => TimingBudget.Beat(PerCaseBeats);

    /// <summary>The per-target case count for this run: the <see cref="CasesEnvVar"/> override when it parses
    /// to a positive count, else <see cref="DefaultCasesPerTarget"/>.</summary>
    internal static int CasesPerTarget => ResolveCaseCount(Environment.GetEnvironmentVariable(CasesEnvVar));

    /// <summary>The case-count resolution on its own (the env var read is the test's, the policy is this):
    /// a positive parse wins, anything else is the default.</summary>
    internal static int ResolveCaseCount(string? raw) =>
        int.TryParse(raw, out var n) && n > 0 ? n : DefaultCasesPerTarget;

    /// <summary>Runs one sweep: <paramref name="cases"/> cases over <paramref name="seeds"/>, each case's
    /// mutants (see <see cref="MutationsFor"/>) fed to every check of the target. Returns every crash found —
    /// each minimized — or an empty list when the target survived. A target without seeds, or without checks,
    /// is a setup error: the harness never runs vacuously. <paramref name="perCaseBudget"/> overrides the
    /// per-case hang budget detection and the shrink probes ride (the hang-shape self-test rides a short one
    /// so the pin stays fast); unset, every wait rides <see cref="PerCaseBudget"/> — the production budget,
    /// unchanged.</summary>
    internal static FuzzSweepResult Sweep(FuzzTarget target, IReadOnlyList<FuzzSeed> seeds, int cases, TimeSpan? perCaseBudget = null)
    {
        if (seeds.Count == 0)
        {
            throw new InvalidOperationException($"fuzz target '{target.Name}' has no committed seed — the harness never runs vacuously");
        }

        if (target.Checks.Count == 0)
        {
            throw new InvalidOperationException($"fuzz target '{target.Name}' has no checks — the harness never runs vacuously");
        }

        var caseBudget = perCaseBudget ?? PerCaseBudget.Ceiling;
        var failures = new List<FuzzFailure>();
        for (int i = 0; i < cases; i++)
        {
            var seed = seeds[i % seeds.Count];
            foreach (var mutant in MutationsFor(seed, i))
            {
                foreach (var check in target.Checks)
                {
                    var reason = RunWithinBudget(check, mutant, caseBudget);
                    if (reason is null)
                    {
                        continue; // clean, or the contract's own allowed exception
                    }

                    // The shrink step: remove/zero bytes until minimal, so the failing test carries a small
                    // reproducible byte string instead of whatever the engine happened to generate. The probes
                    // ride the same per-case budget detection and Reproduce ride, so a minimized input stays a
                    // repro under the budget that found it — a hang-shape crash's minimal byte string re-hangs
                    // here too, not just under a shorter probe. The exception path returns immediately either way.
                    var minimized = Minimize(mutant, candidate => RunWithinBudget(check, candidate, caseBudget) is not null);
                    failures.Add(new FuzzFailure(target.Name, check.Entry, i, seed.Name, mutant, minimized, reason));
                }
            }
        }

        return new FuzzSweepResult(target.Name, failures, cases);
    }

    /// <summary>Re-runs one exact input through a target's checks — the repro half of the shrink step: a
    /// minimized failure must still crash here, which is what makes the minimal input a repro, not a maybe.
    /// True when any check violates the contract on the input. <paramref name="budget"/> overrides the
    /// per-case hang budget (the hang self-test rides a short one so proving the branch stays fast).</summary>
    internal static bool Reproduce(FuzzTarget target, byte[] input, TimeSpan? budget = null) =>
        target.Checks.Any(check => RunWithinBudget(check, input, budget ?? PerCaseBudget.Ceiling) is not null);

    /// <summary>The mutants one case applies to one seed: the case index rotates through the strategies
    /// (<see cref="MutationKind"/>), so every strategy runs across a sweep. Short seeds (≤
    /// <see cref="ExhaustiveFamilyMaxBytes"/>) get the exhaustive BitFlip and Truncate families — BitFlip
    /// flips every bit at every position (one mutant per position), Truncate covers every length 0..n —
    /// while every other strategy, at any seed length, gets one seeded random mutant per case (positions
    /// vary across the sweep). The RNG is seeded from the committed seed plus the case index alone: the
    /// same (seed, case) always yields the same mutants.</summary>
    internal static IReadOnlyList<byte[]> MutationsFor(FuzzSeed seed, int caseIndex)
    {
        var sample = seed.Sample;
        var rng = new Random(unchecked(seed.Seed * 397 + caseIndex * 17 + 3));
        if (sample.Length == 0)
        {
            return [Extend(sample, rng)]; // nothing to flip or cut — the case degrades to a random extension
        }

        var kind = (MutationKind)(caseIndex % 5);
        return kind switch
        {
            MutationKind.BitFlip => sample.Length <= ExhaustiveFamilyMaxBytes ? EveryBitFlip(sample) : [RandomBitFlip(sample, rng)],
            MutationKind.Truncate => sample.Length <= ExhaustiveFamilyMaxBytes ? EveryTruncation(sample) : [TruncateTo(sample, rng.Next(sample.Length))],
            MutationKind.Extend => [Extend(sample, rng)],
            MutationKind.Replace => [Replace(sample, rng)],
            _ => [SwapFields(sample, rng)],
        };
    }

    /// <summary>The shrink step: remove bytes (ddmin-shaped — chunk sizes halve from half the input down to
    /// one byte, the first removal that still crashes is kept and the pass restarts), then zero bytes, looping
    /// until neither pass shrinks the input further or <see cref="MaxMinimizeSteps"/> probes are spent. The
    /// result still crashes (the caller's <paramref name="stillCrashes"/> held at every kept step) — that is
    /// the repro the failing test carries.</summary>
    internal static byte[] Minimize(byte[] input, Func<byte[], bool> stillCrashes)
    {
        var best = (byte[])input.Clone();
        if (!stillCrashes(best))
        {
            return best; // defensive: nothing crashes, nothing to minimize
        }

        var steps = 0;
        var changed = true;
        while (changed && steps < MaxMinimizeSteps)
        {
            changed = false;

            // Removal pass: halving chunk sizes; the first removal that still crashes is kept, the pass restarts.
            // The chunk halving terminates on chunk == 0 (the condition), never clamped to 1 — a clamp here is
            // an infinite loop once the input shrinks to a single byte.
            for (int chunk = Math.Max(1, best.Length / 2); chunk >= 1 && !changed; chunk /= 2)
            {
                for (int at = 0; at + chunk <= best.Length && !changed; at += chunk)
                {
                    if (++steps > MaxMinimizeSteps)
                    {
                        break;
                    }

                    var candidate = new byte[best.Length - chunk];
                    Buffer.BlockCopy(best, 0, candidate, 0, at);
                    Buffer.BlockCopy(best, at + chunk, candidate, at, best.Length - at - chunk);
                    if (stillCrashes(candidate))
                    {
                        best = candidate;
                        changed = true;
                    }
                }
            }

            // Zeroing pass: zero each non-zero byte in turn; the first zeroing that still crashes is kept.
            for (int i = 0; i < best.Length && !changed; i++)
            {
                if (best[i] == 0)
                {
                    continue; // already zero — zeroing it again changes nothing
                }

                if (++steps > MaxMinimizeSteps)
                {
                    break;
                }

                var candidate = (byte[])best.Clone();
                candidate[i] = 0;
                if (stillCrashes(candidate))
                {
                    best = candidate;
                    changed = true;
                }
            }
        }

        return best;
    }

    /// <summary>One mutant through one check under the budget: null when in contract (clean, or the contract's
    /// own allowed exception), otherwise the crash reason — the exception type + message, or the hang. The hang
    /// verdict is outcome-based, not wall-clock (#719): a probe whose budget expires before its delegate has
    /// even STARTED is the storm's pool starvation queuing it behind the suite's parallel load — it gets
    /// <see cref="StallGrace"/> to start and answer before a stall may read as a hang, and is then classified
    /// by its outcome. A delegate that started and did not finish IS a hang on the budget: once a pool thread
    /// holds the check it runs to completion (the committed checks are pure parses or MemoryStream framings —
    /// none awaits pending I/O), so the only probe that outstays the budget without the starvation shape is a
    /// genuine hang.</summary>
    private static string? RunWithinBudget(FuzzCheck check, byte[] input, TimeSpan budget)
    {
        var started = new TaskCompletionSource();
        var work = Task.Run(async () =>
        {
            started.TrySetResult();
            await check.Run(input).ConfigureAwait(false);
        });

        try
        {
            work.Wait(budget); // Wait throws AggregateException on a faulted task — classified below, against the contract
        }
        catch (AggregateException)
        {
            // the target threw; IsFaulted below decides whether it is in contract
        }

        if (!work.IsCompleted && !started.Task.IsCompleted)
        {
            // The probe never started — pool-starved, not hung (the storm-stalled-continuation class, #719):
            // give the queued delegate the stall class + floor to start and answer, so a stalled continuation
            // is classified by its outcome instead of reading as a hang. A started delegate takes no grace.
            try
            {
                work.Wait(StallGrace);
            }
            catch (AggregateException)
            {
                // the grace's own fault classifies below, against the contract
            }
        }

        if (!work.IsCompleted)
        {
            return started.Task.IsCompleted
                ? $"hang: {check.Entry} did not finish within {budget.TotalMilliseconds:F0} ms"
                : $"hang: {check.Entry} never started within {budget.TotalMilliseconds:F0} ms + the {StallGrace.TotalMilliseconds:F0} ms stall-class grace — the pool stayed starved past the measured stall class";
        }

        if (work.IsFaulted)
        {
            var e = work.Exception is { InnerExceptions.Count: 1 } agg ? agg.InnerExceptions[0] : work.Exception!;
            return check.Allows(e) ? null : $"{e.GetType().Name}: {e.Message}";
        }

        return null;
    }

    // ---- the mutation strategies ----------------------------------------------------------------

    /// <summary>Every single-bit flip of a short seed: one mutant per bit position, positions in order — the
    /// exhaustive family the spec's "bit flips at every position for short inputs" asks for.</summary>
    private static IReadOnlyList<byte[]> EveryBitFlip(byte[] sample)
    {
        var family = new List<byte[]>(sample.Length * 8);
        for (int position = 0; position < sample.Length * 8; position++)
        {
            var mutant = (byte[])sample.Clone();
            mutant[position / 8] ^= (byte)(1 << (position % 8));
            family.Add(mutant);
        }

        return family;
    }

    /// <summary>Every truncation of a short seed: lengths 0..n inclusive — the exhaustive family the spec's
    /// "truncations 0..n" asks for.</summary>
    private static IReadOnlyList<byte[]> EveryTruncation(byte[] sample)
    {
        var family = new List<byte[]>(sample.Length + 1);
        for (int len = 0; len <= sample.Length; len++)
        {
            family.Add(sample[..len].ToArray());
        }

        return family;
    }

    private static byte[] RandomBitFlip(byte[] sample, Random rng)
    {
        var mutant = (byte[])sample.Clone();
        int position = rng.Next(sample.Length * 8);
        mutant[position / 8] ^= (byte)(1 << (position % 8));
        return mutant;
    }

    private static byte[] TruncateTo(byte[] sample, int len) => sample[..len].ToArray();

    /// <summary>Extension: 1..32 seeded random bytes appended to the sample.</summary>
    private static byte[] Extend(byte[] sample, Random rng)
    {
        var mutant = new byte[sample.Length + rng.Next(1, 33)];
        sample.CopyTo(mutant, 0);
        for (int i = sample.Length; i < mutant.Length; i++)
        {
            mutant[i] = (byte)rng.Next(256);
        }

        return mutant;
    }

    /// <summary>Replacement: 1..4 seeded random byte positions rewritten with seeded random values.</summary>
    private static byte[] Replace(byte[] sample, Random rng)
    {
        var mutant = (byte[])sample.Clone();
        for (int n = rng.Next(1, 5); n > 0; n--)
        {
            mutant[rng.Next(mutant.Length)] = (byte)rng.Next(256);
        }

        return mutant;
    }

    /// <summary>Field swap: two random non-overlapping 4-byte windows exchanged (the shape of a header field
    /// swap); shorter samples swap two random bytes instead.</summary>
    private static byte[] SwapFields(byte[] sample, Random rng)
    {
        var mutant = (byte[])sample.Clone();
        if (mutant.Length >= 8)
        {
            int a = rng.Next(mutant.Length - 3);
            int b = rng.Next(mutant.Length - 3);
            if (Math.Abs(a - b) >= 4)
            {
                for (int i = 0; i < 4; i++)
                {
                    (mutant[a + i], mutant[b + i]) = (mutant[b + i], mutant[a + i]);
                }

                return mutant;
            }
        }

        if (mutant.Length >= 2)
        {
            int x = rng.Next(mutant.Length);
            int y = rng.Next(mutant.Length);
            (mutant[x], mutant[y]) = (mutant[y], mutant[x]);
        }

        return mutant;
    }
}
