using IdNet.Client.Updates;

namespace IdNet.Tests;

/// <summary>Spec #621: the shared SelfInstall helper's libc imports (IdNet.Client.Core), resolved against this host's
/// libc and pinned to the lowercase C symbol shape (issue #417) — the scan lives in tests/Testing/LibcImportGuard.cs,
/// invoked per owning assembly.</summary>
public sealed class LibcImportGuardTests
{
    [Fact]
    public void Every_Libc_Import_Resolves_To_A_Real_Export() =>
        LibcImportGuard.Assert_AllImportsResolveToRealExports(typeof(SelfInstall));
}
