using IdNet.Client.Linux;

namespace IdNet.Tests;

/// <summary>Spec #621: IdNet.Client.Linux's libc imports (LinuxPlatform and the assembly's other libc users — the
/// inotify family, geteuid/syscall, the TUN device ioctls), resolved against this host's libc and pinned to the
/// lowercase C symbol shape (issue #417) — the scan lives in tests/Testing/LibcImportGuard.cs, invoked per owning
/// assembly.</summary>
public sealed class LibcImportGuardTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Libc_Import_Resolves_To_A_Real_Export() => // meaningfulness: asserts via LibcImportGuard.Assert_AllImportsResolveToRealExports
        LibcImportGuard.Assert_AllImportsResolveToRealExports(typeof(LinuxPlatform));
}
