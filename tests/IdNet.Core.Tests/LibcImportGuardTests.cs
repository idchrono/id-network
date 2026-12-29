using IdNet.Core.Net;

namespace IdNet.Tests;

/// <summary>Spec #621: IdNet.Core's libc imports (SocketMarking's socket marking), resolved against this host's libc
/// and pinned to the lowercase C symbol shape (issue #417) — the scan lives in tests/Testing/LibcImportGuard.cs,
/// invoked per owning assembly.</summary>
public sealed class LibcImportGuardTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Libc_Import_Resolves_To_A_Real_Export() => // meaningfulness: asserts via LibcImportGuard.Assert_AllImportsResolveToRealExports
        LibcImportGuard.Assert_AllImportsResolveToRealExports(typeof(SocketMarking));
}
