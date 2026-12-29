namespace IdNet.Tests;

/// <summary>Spec #627: the suite's single hang-detection ceiling, stamped on every <c>[Fact]</c>/<c>[Theory]</c>
/// as <c>Timeout = TestTimeouts.DefaultMs</c> and pinned by <c>TestTimeoutGuardTests</c>. Linked into every test
/// project like <see cref="Wait"/>; <see cref="TestTimeoutGuardTests"/> and <see cref="TestMeaningfulnessGuardTests"/>
/// ride the same <see cref="TestSourceScanner"/> idiom as the #617 guards.</summary>
internal static class TestTimeouts
{
    // Hang-detection ceiling, NOT a timing budget: one uniform policy constant, never a per-test
    // literal. ~2.85× the slowest observed test (~42 s, measured post-migration), so it cannot cause
    // false failures; re-measure only if the suite's slowest legitimate test grows.
    internal const int DefaultMs = 120_000;
}
