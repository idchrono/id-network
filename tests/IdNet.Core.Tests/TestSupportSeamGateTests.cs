using System.Reflection;
using System.Reflection.Emit;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #642: the four guarded test-support seams that replaced #624's three cross-project grants (DohTestSupport,
/// MeshNodeTestSupport, CoordinationServerTestSupport, PfAnchorTestSupport) must each REFUSE a caller outside a
/// <c>*.Tests</c> assembly — the safeguard that keeps the public seams from becoming runtime holes. The allow path is
/// covered by the migrated tests themselves (the Engine DNS-egress tests, the Engine-shaped local-egress fixtures, the
/// missing-tun proof and the root-pin test all call their seam from a <c>*.Tests</c> assembly and pass); this covers the
/// refusal path hermetically: a Reflection.Emit assembly whose name is deliberately NOT <c>*.Tests</c> calls each seam
/// entry, and the gate throws <see cref="InvalidOperationException"/> before the entry's body runs. Repo precedent:
/// UpdateTestSupportGateTests — and LibcImportGuardTests — a guard gets a test that proves it refuses.</summary>
public sealed class TestSupportSeamGateTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DohTestSupport_Refuses_A_Caller_From_An_Assembly_Not_Named_Tests()
    {
        var ex = RefuseProbe("IdNet.RefuseProbe.DohTestSupport", SeamMethod(typeof(DohTestSupport), nameof(DohTestSupport.CreateWithHandler)));

        // The refusal names the seam and the caller's assembly — proof the gate read the emitted caller, not some other frame.
        Assert.Contains("DohTestSupport is test-support only", ex.Message);
        Assert.Contains("may not call it", ex.Message);
        Assert.Contains("IdNet.RefuseProbe.DohTestSupport", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MeshNodeTestSupport_Refuses_A_Caller_From_An_Assembly_Not_Named_Tests()
    {
        var heartbeat = RefuseProbe("IdNet.RefuseProbe.MeshNodeTestSupport.Heartbeat", SeamMethod(typeof(MeshNodeTestSupport), nameof(MeshNodeTestSupport.FormatStatsHeartbeat)));
        Assert.Contains("MeshNodeTestSupport is test-support only", heartbeat.Message);
        Assert.Contains("may not call it", heartbeat.Message);
        Assert.Contains("IdNet.RefuseProbe.MeshNodeTestSupport.Heartbeat", heartbeat.Message);

        var fragments = RefuseProbe("IdNet.RefuseProbe.MeshNodeTestSupport.Fragment", SeamMethod(typeof(MeshNodeTestSupport), nameof(MeshNodeTestSupport.FragmentAffinityCount)));
        Assert.Contains("MeshNodeTestSupport is test-support only", fragments.Message);
        Assert.Contains("may not call it", fragments.Message);
        Assert.Contains("IdNet.RefuseProbe.MeshNodeTestSupport.Fragment", fragments.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CoordinationServerTestSupport_Refuses_A_Caller_From_An_Assembly_Not_Named_Tests()
    {
        var ex = RefuseProbe("IdNet.RefuseProbe.CoordinationServerTestSupport", SeamMethod(typeof(CoordinationServerTestSupport), nameof(CoordinationServerTestSupport.CountAccepts)));

        Assert.Contains("CoordinationServerTestSupport is test-support only", ex.Message);
        Assert.Contains("may not call it", ex.Message);
        Assert.Contains("IdNet.RefuseProbe.CoordinationServerTestSupport", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PfAnchorTestSupport_Refuses_A_Caller_From_An_Assembly_Not_Named_Tests()
    {
        var ex = RefuseProbe("IdNet.RefuseProbe.PfAnchorTestSupport", SeamMethod(typeof(PfAnchorTestSupport), nameof(PfAnchorTestSupport.DefaultTempDirectory)));

        Assert.Contains("PfAnchorTestSupport is test-support only", ex.Message);
        Assert.Contains("may not call it", ex.Message);
        Assert.Contains("IdNet.RefuseProbe.PfAnchorTestSupport", ex.Message);
    }

    /// <summary>Emits an assembly named <paramref name="probeName"/> (NOT <c>*.Tests</c>) whose single method calls the
    /// seam entry <paramref name="seam"/> with zeroed/defaulted arguments, then invokes it. The seam's gate reads the
    /// first stack frame outside the seam class — this emitted method — and must refuse it BEFORE the entry's body
    /// touches any argument (the probe's nulls/zeroes would fail elsewhere had the gate not run first: the refusal
    /// message is the proof it did). Returns the gate's <see cref="InvalidOperationException"/>.</summary>
    private static InvalidOperationException RefuseProbe(string probeName, MethodInfo seam)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(probeName), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("RefuseProbe");
        var type = module.DefineType("RefuseProbeCaller", TypeAttributes.Public | TypeAttributes.Sealed);

        var parameters = seam.GetParameters();
        var call = type.DefineMethod("Call", MethodAttributes.Public | MethodAttributes.Static, CallingConventions.Standard,
            seam.ReturnType, parameters.Select(p => p.ParameterType).ToArray());
        var il = call.GetILGenerator();
        foreach (var parameter in parameters)
        {
            if (parameter.ParameterType.IsValueType)
            {
                var local = il.DeclareLocal(parameter.ParameterType);
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, parameter.ParameterType); // the type's zero — the gate must refuse before the body reads any of it
                il.Emit(OpCodes.Ldloc, local);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }
        }

        il.Emit(OpCodes.Call, seam);
        il.Emit(OpCodes.Ret);

        var method = type.CreateType()!.GetMethod("Call", BindingFlags.Public | BindingFlags.Static)!;
        var arguments = parameters
            .Select(p => p.HasDefaultValue ? p.DefaultValue : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
            .ToArray();

        try
        {
            method.Invoke(null, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException refused)
        {
            return refused; // the gate refused the emitted caller — the seam's safeguard held
        }
        catch (TargetInvocationException ex)
        {
            throw new InvalidOperationException($"The probe's call did not reach the gate — it failed elsewhere: {ex.InnerException?.Message}", ex.InnerException);
        }

        throw new InvalidOperationException($"The seam accepted a caller from an assembly not named *.Tests — the gate did not refuse it ({probeName})");
    }

    private static MethodInfo SeamMethod(Type seam, string name) =>
        seam.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
}
