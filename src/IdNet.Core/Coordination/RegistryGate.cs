using IdNet.Core.Dns;
using IdNet.Core.Protocol;

namespace IdNet.Core.Coordination;

// #641: the registry gate's vocabulary — the registry state it mutates and the per-member session it reads. They stay
// CoordinationServer-nested (the internal types the tests and collaborators reference are untouched); the aliases keep
// the moved bodies verbatim.
using Net = IdNet.Core.Coordination.CoordinationServer.Net;
using Member = IdNet.Core.Coordination.CoordinationServer.Member;
using UdpSession = IdNet.Core.Coordination.CoordinationServer.UdpSession;

/// <summary>#641: the coordination server's REGISTRY GATE — the <c>_gate</c>-guarded registry mutations, extracted
/// verbatim from the <see cref="CoordinationServer"/> façade: the first-join entry creation (address: persisted →
/// lease → allocator, #432), the directory-name assignment, the lease/allocator pair, the UDP-session view install/close
/// (the member's datagram ciphers + the trial order + the endpoint mappings), the preferred-gateway selection and the
/// directory-entry projection. The façade keeps the public surface, the departure orchestrator (RemoveMember), the
/// reaper and the management plane; the control handler keeps admission. This collaborator references only the
/// <see cref="ServerContext"/> (the registry + Gate lock + clock + host config) — never the façade back. The "Locked"
/// methods assume the caller holds <see cref="ServerContext.Gate"/> exactly as before: the registration path calls them
/// inside its own single Gate hold, so the #432/#242 check-and-advance atomicity is unchanged.</summary>
internal sealed class RegistryGate
{
    private readonly ServerContext _ctx;

    internal RegistryGate(ServerContext ctx)
    {
        _ctx = ctx;
    }

    private static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(5); // a reconnecting node must get its previous overlay IP back within this window

    /// <summary>Creates the registry entry for a first-time join and reports through <paramref name="persist"/>
    /// whether its address differs from the persisted one: the caller carries that out of the bind hold and writes
    /// the address back OUTSIDE the registry lock (#432) — the disk write is no longer part of the bind, and a
    /// reconnect reusing its persisted address writes nothing.</summary>
    internal Member AddMemberLocked(Net net, Register reg, out bool persist)
    {
        var persisted = _ctx.ClientLookup(reg.NodeIdHex)?.AssignedIp;
        string ip;
        string? ipv6;
        if (persisted is not null && net.Subnet.OffsetOf(persisted) is not null)
        {
            ip = persisted;
            ipv6 = null; // a persisted v4 assignment carries no v6 half (a pre-#639 record) — allocated below unless a lease holds one
        }
        else
        {
            var lease = TakeLeaseLocked(net, reg.NodeIdHex);
            ip = lease?.Ip ?? AllocateIp(net);
            ipv6 = lease?.IpV6; // spec #639: the v6 half rides the same lease window as the v4 address
        }

        ipv6 ??= AllocateV6(net); // spec #639: every member gets a /128 alongside its v4 address — a reused or persisted v4 has no v6 half yet
        net.Leases.Remove(reg.NodeIdHex);                               // active again — no longer a candidate for reuse by someone else
        var m = new Member(reg.NodeIdHex, reg.PubKeyHex, ip, reg.Hostname, reg.Gateway) { OverlayIpv6 = ipv6 };
        _ctx.Touch(m); // the liveness clock starts fresh at creation (#433) — the stamps carry no wall-clock initializer, Touch is their only writer
        net.Members[reg.NodeIdHex] = m;
        persist = !string.Equals(persisted, ip, StringComparison.Ordinal); // #432: only a changed address is worth a write-back
        return m;
    }

    /// <summary>The effective DNS name for a freshly registered member: the sanitized hostname, or a
    /// <c>name-<nodeId[:6]></c> suffix when another live member already holds it. The DNS zone is a flat namespace,
    /// so collisions must stay resolvable — and the name the management UI shows for a device is exactly the label
    /// that resolves (the caller holds the gate and the new member is already in <c>net.Members</c>, so the collision
    /// scan sees every contender).</summary>
    internal static string AssignDirectoryNameLocked(Net net, Member m)
    {
        var d = DnsServer.NormalizeName(m.Hostname);
        if (d.Length == 0)
        {
            d = "node-" + m.NodeIdHex[..8]; // an unnamed device still gets a stable, guessable label
        }

        if (net.Members.Values.Any(x => !ReferenceEquals(x, m) && x.DirectoryName == d))
        {
            var base_ = d.Length > 63 - 7 ? d[..(63 - 7)] : d; // keep the whole result within one DNS label
            d = base_ + "-" + m.NodeIdHex[..6];
        }
        return d;
    }

    private (string Ip, string? IpV6, long Ts)? TakeLeaseLocked(Net net, string nodeIdHex)
    {
        if (!net.Leases.TryGetValue(nodeIdHex, out var lease))
        {
            return null;
        }

        net.Leases.Remove(nodeIdHex); // expired or not, it's consumed either way (caller falls back to a fresh allocation when expired)
        return _ctx.Time.GetElapsedTime(lease.Ts) <= LeaseTtl ? lease : null; // (#433) monotonic age — a wall-clock step can neither expire a fresh lease early nor keep a stale one alive; spec #639: the lease carries the v6 half beside the v4 address
    }

    private string AllocateIp(Net net)
    {
        if (net.NextHost + 1 >= net.Subnet.Hosts)
        {
            throw new InvalidOperationException($"overlay subnet {net.Subnet.Cidr} is exhausted");
        }

        net.NextHost++;
        return net.Subnet.IpAt(net.NextHost);
    }

    /// <summary>Spec #639: the v6 twin of <see cref="AllocateIp"/> — a /128 from the network's random UULA /48,
    /// sequentially in the subnet's low-order 32 bits (the first joiner gets base+1, exactly like the v4 sequence).</summary>
    private string AllocateV6(Net net)
    {
        if (net.NextV6Host >= uint.MaxValue - 1)
        {
            throw new InvalidOperationException($"overlay IPv6 subnet {net.V6.Cidr} is exhausted");
        }

        net.NextV6Host++;
        return net.V6.IpAt(net.NextV6Host);
    }

    /// <summary>A client selected a preferred exit-node gateway. Store the preference — exit routing consults it.</summary>
    internal void OnSelectGateway(Member member, SelectGateway sg)
    {
        lock (_ctx.Gate)
        {
            member.PreferredGatewayNodeId = sg.NodeIdHex;
        }

        _ctx.Diag?.Invoke($"gateway: {member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]} selected preferred exit-node: {sg.NodeIdHex ?? "(auto)"}");
    }

    /// <summary>Binds a member's new session's datagram ciphers (caller holds <see cref="ServerContext.Gate"/>): any previous one is closed
    /// first, and the new one heads the trial order (newest first).</summary>
    internal void InstallUdpSessionLocked(Member member, ControlSession session)
    {
        CloseUdpSessionLocked(member);
        var udp = new UdpSession(member, session.LocalKeys);
        member.Udp = udp;
        _ctx.ActiveUdp = [udp, .. _ctx.ActiveUdp];
    }

    /// <summary>Closes a member's datagram session (caller holds <see cref="ServerContext.Gate"/>): re-registration, control EOF, eviction,
    /// revoke, shutdown. Its endpoint mappings go too, so a datagram under the removed keys misses every lookup, and a data-link
    /// bound to it is unbound and closed (its keys died with the session).</summary>
    internal void CloseUdpSessionLocked(Member member)
    {
        if (member.Udp is not { } udp)
        {
            return;
        }

        member.Udp = null;
        udp.Close();
        if (member.DataLink is { } link && ReferenceEquals(link.Session, udp))
        {
            member.DataLink = null;
            link.Close();
        }

        _ctx.ActiveUdp = [.. _ctx.ActiveUdp.Where(x => !ReferenceEquals(x, udp))];
        foreach (var kv in _ctx.UdpByEndpoint)
        {
            if (ReferenceEquals(kv.Value, udp))
            {
                _ctx.UdpByEndpoint.TryRemove(kv);
            }
        }
    }

    /// <summary>The directory entry a member's presence rides (PeerJoined/PeerLeft broadcasts + the directory snapshot):
    /// the registration shape every member already handles.</summary>
    internal PeerEntry ToEntry(Member m) => new()
    {
        NodeIdHex = m.NodeIdHex,
        PubKeyHex = m.PubKeyHex,
        OverlayIp = m.OverlayIp,
        OverlayIpv6 = m.OverlayIpv6,                                                        // spec #639: the member's /128 overlay IPv6 rides the directory entry (omitted when the network is v4-only)
        Hostname = m.Hostname ?? "",
        Gateway = m.IsGateway,
        LanAddresses = m.LanAddresses is { Count: > 0 } a ? [.. a] : null,               // plan lan-direct #178: the sanitized LAN endpoint claims ride the directory; omitted when none — presence is the direct-capability marker
        Transport = m.Transport,                                                          // plan tcp-badge #186: the declared transport echoes verbatim (WhenWritingNull keeps absent = udp for old members and udp registrants)
        ClientVersion = m.ClientVersion,
    };
}
