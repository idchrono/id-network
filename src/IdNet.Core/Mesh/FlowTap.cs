using System.Buffers.Binary;
using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>A one-shot observation of ONE flow on the packet path (spec #300, route trace), armed by
/// <see cref="MeshNode.ArmFlowTap"/>: the engine's real verdict for the first outbound packet of the flow and the
/// packets it carried each way. The flow is the armed destination and port plus the source port bound with
/// <see cref="BindSourcePort"/> — until a port is bound nothing matches. Disposing disarms it; so does its TTL. The
/// result stays readable after disarming.</summary>
public interface IFlowTap : IDisposable
{
    /// <summary>The local (source) port of the probe's socket — the flow's third key. Bind it before the first packet.</summary>
    void BindSourcePort(ushort port);

    /// <summary>The verdict and counters, or null while the engine has not seen an outbound packet of the flow.</summary>
    FlowTapResult? Result { get; }
}

/// <summary>What the engine did with the tapped flow (spec #300): <see cref="Verdict"/> is the FIRST outbound packet's
/// verdict — <c>peer</c> (sent to a mesh peer, an exit node or a member: <see cref="NodeId"/>), <c>reflected</c> (handed to
/// the local-egress sink — it leaves through this device), <c>refused</c> (a block row / default refused it, or a mesh
/// member's access rules dropped it) or <c>no-route</c> (no peer and no exit — dropped). <see cref="PacketsOut"/> counts
/// the flow's outbound packets the engine saw, <see cref="PacketsIn"/> the flow's answers it wrote back into the TUN.</summary>
public sealed record FlowTapResult(string Verdict, string? NodeId, long PacketsOut, long PacketsIn)
{
    public const string VerdictPeer = "peer";
    public const string VerdictReflected = "reflected";
    public const string VerdictRefused = "refused";
    public const string VerdictNoRoute = "no-route";
}

/// <summary>The armed tap (spec #300). Lives in <see cref="MeshNode"/>'s single tap slot while armed; the packet path
/// asks <see cref="MatchOutbound"/> for each outbound packet, records the verdict on a match through
/// <see cref="Record"/>, and hands each inbound packet to <see cref="ObserveInbound"/> before the TUN write. Every
/// packet-path member is allocation-free; only the first verdict allocates its one record.</summary>
internal sealed class FlowTap : IFlowTap
{
    private sealed record Observed(string Verdict, string? NodeId);

    private readonly uint _dst;          // big-endian, the FlowKey form
    private readonly int _dstPort;
    private readonly Action<FlowTap> _disarm; // clears the owner's slot (only while it still holds this tap)
    private int _srcPort;                // 0 = unbound: nothing matches
    private long _out, _in;
    private Observed? _first;
    private volatile bool _armed = true;
    private Timer? _ttl;

    internal FlowTap(IPAddress dest, ushort destPort, Action<FlowTap> disarm)
    {
        _dst = BinaryPrimitives.ReadUInt32BigEndian(dest.GetAddressBytes());
        _dstPort = destPort;
        _disarm = disarm;
    }

    public void BindSourcePort(ushort port) => Volatile.Write(ref _srcPort, port);

    public FlowTapResult? Result => Volatile.Read(ref _first) is { } f
        ? new FlowTapResult(f.Verdict, f.NodeId, Interlocked.Read(ref _out), Interlocked.Read(ref _in))
        : null;

    /// <summary>True while armed and bound.</summary>
    internal bool IsLive => _armed && Volatile.Read(ref _srcPort) != 0;

    /// <summary>Starts the TTL once the tap holds the slot.</summary>
    internal void StartTtl(TimeSpan ttl)
    {
        _ttl = new Timer(static s => ((FlowTap)s!).Dispose(), this, ttl, Timeout.InfiniteTimeSpan);
        if (!_armed)
        {
            Interlocked.Exchange(ref _ttl, null)?.Dispose(); // disposed while the timer was being created
        }
    }

    /// <summary>An outbound TUN packet: true (and counted) when it belongs to the tapped flow — IPv4 TCP/UDP to the armed
    /// destination and port from the bound source port.</summary>
    internal bool MatchOutbound(ReadOnlySpan<byte> pkt)
    {
        if (!IsLive || !IpV4.TryFlow(pkt, out var f) || f.DstIp != _dst || f.DstPort != _dstPort || f.SrcPort != Volatile.Read(ref _srcPort))
        {
            return false;
        }

        Interlocked.Increment(ref _out);
        return true;
    }

    /// <summary>The verdict of a matched outbound packet; only the first one is kept.</summary>
    internal void Record(string verdict, string? nodeId)
    {
        if (Volatile.Read(ref _first) is null)
        {
            Interlocked.CompareExchange(ref _first, new Observed(verdict, nodeId), null);
        }
    }

    /// <summary>An inbound packet about to be written into the TUN: counted when it answers the tapped flow — from the
    /// armed destination and port to the bound source port.</summary>
    internal void ObserveInbound(ReadOnlySpan<byte> pkt)
    {
        if (IsLive && IpV4.TryFlow(pkt, out var f) && f.SrcIp == _dst && f.SrcPort == _dstPort && f.DstPort == Volatile.Read(ref _srcPort))
        {
            Interlocked.Increment(ref _in);
        }
    }

    public void Dispose()
    {
        _armed = false;
        _disarm(this);
        Interlocked.Exchange(ref _ttl, null)?.Dispose();
    }
}
