namespace IdNet.Core.Mesh;

/// <summary>How a node carries its data-plane frames (plan tcp-data-transport). <see cref="Udp"/> is the default:
/// direct P2P where possible, server relay otherwise. <see cref="Tcp"/> sends EVERY frame over one TCP data-link to the
/// coordination server, which relays it like a UDP datagram — relay-only, no UDP datagrams at all. A manual
/// "UDP is bad here" switch; it falls back to <see cref="Udp"/> when the server does not offer data-links.</summary>
public enum DataTransport
{
    Udp,
    Tcp,
}
