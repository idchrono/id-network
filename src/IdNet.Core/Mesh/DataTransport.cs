namespace IdNet.Core.Mesh;

/// <summary>How a node carries its data-plane frames (plan tcp-data-transport). <see cref="Udp"/> is the default:
/// every frame is a UDP datagram to the coordination server's relay port. <see cref="Tcp"/> sends EVERY frame over one TCP
/// data-link to the coordination server, which relays it like a UDP datagram — no UDP datagrams at all. Either way the
/// data plane is relay-only: frames always go through the server, never straight to a peer. A manual
/// "UDP is bad here" switch; it falls back to <see cref="Udp"/> when the server does not offer data-links.</summary>
public enum DataTransport
{
    Udp,
    Tcp,
}
