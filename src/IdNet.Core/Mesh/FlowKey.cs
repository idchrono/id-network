namespace IdNet.Core.Mesh;

/// <summary>The 5-tuple of one IPv4 TCP / UDP packet leaving the TUN (plan traffic-rules-app-groups) — what
/// <see cref="MeshNode.Options.PacketAppFor"/> hands to the host to name the flow's app, and
/// <see cref="MeshNode.Options.KernelRouteFor"/> to echo the exit node the kernel already routed the flow to.
/// Parsed allocation-free by <see cref="IdNet.Core.Protocol.IpV4.TryFlow"/>. <see cref="Protocol"/> is the IP protocol number
/// (6 = TCP, 17 = UDP). <see cref="SrcIp"/> / <see cref="DstIp"/> hold the header's address bytes read big-endian — the first
/// octet is the most significant byte (100.64.0.1 → 0x64400001) — the same form <see cref="IdNet.Core.Protocol.Ipv4Cidr.ToUInt32"/>
/// produces and <see cref="IdNet.Core.Protocol.Ipv4Cidr.FromUInt32"/> turns back into an <see cref="System.Net.IPAddress"/>.
/// Ports are host-order values (0–65535).</summary>
public readonly record struct FlowKey(byte Protocol, uint SrcIp, int SrcPort, uint DstIp, int DstPort);
