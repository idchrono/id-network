using System.Reflection;
using System.Reflection.Emit;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Spec #624: the <c>UpdateTestSupport</c> seam's caller-assembly gate must REFUSE a caller outside a <c>*.Tests</c>
/// assembly — the safeguard that keeps the public seam from becoming a runtime trust-anchor override. The allow path is
/// covered suite-wide (the module initializer in <c>TestReleaseKeyInit</c> runs in every app-building test project, and
/// the official-feed tests call the seam directly); this covers the refusal path hermetically: a Reflection.Emit
/// assembly whose name is deliberately NOT <c>*.Tests</c> calls the seam, and the gate throws
/// <see cref="InvalidOperationException"/> before it assigns either hook. Repo precedent: LibcImportGuardTests — a
/// guard gets a test that proves it refuses.</summary>
public sealed class UpdateTestSupportGateTests
{
    /// <summary>The emitted caller's assembly name — deliberately not a <c>*.Tests</c> name, so the gate must refuse it.</summary>
    private const string ProbeAssemblyName = "IdNet.RefuseProbe";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Seam_Refuses_A_Caller_From_An_Assembly_Not_Named_Tests()
    {
        // The suite's module initializer has already installed both hooks; capture them so the refusal can be proven to
        // have left them untouched — the gate runs before any assignment.
        var keyBefore = UpdateFeeds.ReleasePublicKeyHexOverride;
        var guardBefore = UpdateHttp.FetchGuard;

        var ex = Assert.Throws<InvalidOperationException>(CallSeamFromNonTestsAssembly);

        // The refusal names the caller's assembly — proof the gate read the emitted caller, not some other frame.
        Assert.Contains("may not call it", ex.Message);
        Assert.Contains(ProbeAssemblyName, ex.Message);

        // The gate refuses BEFORE assigning either hook, so neither moved.
        Assert.Same(keyBefore, UpdateFeeds.ReleasePublicKeyHexOverride);
        Assert.Same(guardBefore, UpdateHttp.FetchGuard);
    }

    /// <summary>Emits an assembly named <see cref="ProbeAssemblyName"/> (NOT <c>*.Tests</c>) whose single method calls
    /// <see cref="UpdateTestSupport.UseTestReleaseKey"/>, then invokes it. The seam's gate reads the first stack frame
    /// outside the seam — this emitted method — and must refuse it.</summary>
    private static void CallSeamFromNonTestsAssembly()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(ProbeAssemblyName), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("RefuseProbe");
        var type = module.DefineType("RefuseProbeCaller", TypeAttributes.Public | TypeAttributes.Sealed);

        var call = type.DefineMethod("Call", MethodAttributes.Public | MethodAttributes.Static, CallingConventions.Standard, typeof(void), Type.EmptyTypes);
        var il = call.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "deadbeef"); // the key a refused call would have assigned — it never reaches the hook
        il.Emit(OpCodes.Call, typeof(UpdateTestSupport).GetMethod(nameof(UpdateTestSupport.UseTestReleaseKey), BindingFlags.Public | BindingFlags.Static)!);
        il.Emit(OpCodes.Ret);

        var method = type.CreateType()!.GetMethod("Call", BindingFlags.Public | BindingFlags.Static)!;
        ((Action)Delegate.CreateDelegate(typeof(Action), method))();
    }
}
