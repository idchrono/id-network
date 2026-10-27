using System.Net;
using System.Net.Sockets;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer gate (plan diagnostics-doctor-page check #3): every mesh name must resolve through this client's own
/// loopback resolver — it queries <c>&lt;name&gt;.&lt;network&gt;.idnet</c> A-records via UDP at
/// <c>127.0.0.1:</c><see cref="Engine.LocalDnsPort"/> with the shared Core wire codec (<see cref="DnsWire"/>, the very format
/// <see cref="DnsServer"/> speaks), for the node's own name plus one online peer from the directory, and compares each answer
/// against the expected overlay IP. The resolver address comes through
/// <see cref="DiagContext.MeshResolverEndpointProvider"/> so tests drive an in-process responder on a loopback port and never
/// touch the real one. Severity split: nothing answering at all, or the node's OWN name failing (NXDOMAIN/SERVFAIL/refused),
/// proves the zone is dead → Fail; a wrong A record or a peer that vanished between directory snapshot and query is stale-but-
/// alive → Warn; no online peer to verify against caps a clean self-answer at Warn ("only half the path checked").</summary>
public sealed class MeshDnsCheck : IDiagCheck
{
    public string Id => "mesh-dns";

    public DiagLayer Layer => DiagLayer.Dns;

    public string Title => "Mesh names resolve via the local resolver";

    public bool Gate => true; // per-domain exit rules and reaching peers by name are meaningless without mesh DNS

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        if (ctx.MeshDirectoryProvider?.Invoke() is not { } dir || dir.OwnDnsName.Length == 0)
        {
            return Result(DiagStatus.Skip, "no live mesh directory — no names to verify", null);
        }

        var endpoint = ctx.MeshResolverEndpointProvider?.Invoke() ?? new IPEndPoint(IPAddress.Loopback, Engine.LocalDnsPort);
        using var udp = new UdpClient(endpoint.AddressFamily);
        try
        {
            udp.Connect(endpoint); // connected so send/receive are pinned to the resolver and stray datagrams can never answer
        }
        catch (SocketException e)
        {
            return Result(DiagStatus.Fail, $"cannot open a socket toward {endpoint}: {e.Message}",
                "the local resolver is not listening — is the session connected and bound to that port?");
        }

        var lines = new List<string>();
        var status = DiagStatus.Pass;
        string? hint = null;

        // Own name first: it is the one answer that cannot legitimately be missing while this session is registered.
        var own = await ProbeAsync(udp, endpoint, dir.OwnDnsName, ParseIp(dir.OwnOverlayIp), strict: true, ct).ConfigureAwait(false);
        if (own.FatalHint is not null)
        {
            return Result(DiagStatus.Fail, $"{own.Line} ({endpoint})", own.FatalHint);
        }

        lines.Add(own.Line);
        (status, hint) = Worst(status, own.Status, hint, own.SoftHint);

        // One online peer besides ourselves proves resolution beyond the node's own registration entry.
        var peer = dir.Peers.FirstOrDefault(p => p.Online && !string.Equals(p.DnsName, dir.OwnDnsName, StringComparison.OrdinalIgnoreCase));
        if (peer is null)
        {
            return Result(DiagStatus.Warn,
                $"{string.Join("; ", lines)} — no online peer in the directory to verify against",
                "self-resolution only: re-run once another member is online to check the full mesh zone");
        }

        var got = await ProbeAsync(udp, endpoint, peer.DnsName, ParseIp(peer.OverlayIp), strict: false, ct).ConfigureAwait(false);
        if (got.FatalHint is not null)
        {
            return Result(DiagStatus.Fail, $"{string.Join("; ", lines)}; {got.Line} ({endpoint})", got.FatalHint);
        }

        lines.Add(got.Line);
        (status, hint) = Worst(status, got.Status, hint, got.SoftHint);
        return Result(status, string.Join("; ", lines) + $" (resolver {endpoint})", hint);
    }

    /// <summary>One A-query round trip and its verdict line. A transport-level failure or an unparseable reply always yields a
    /// fatal hint (the caller turns it into the layer's Fail). An rcode/answer problem is fatal for the node's own name — that
    /// answer cannot legitimately fail while registered (<paramref name="strict"/>) — and a Warn with a soft hint for a peer,
    /// which may simply have left the directory between snapshot and query.</summary>
    private static async Task<(string Line, DiagStatus Status, string? SoftHint, string? FatalHint)> ProbeAsync(
        UdpClient udp, IPEndPoint endpoint, string name, IPAddress? expected, bool strict, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        byte[] data;
        try
        {
            await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), ct).ConfigureAwait(false);
            data = (await udp.ReceiveAsync(ct).ConfigureAwait(false)).Buffer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
        }
        catch (SocketException e)
        {
            return ($"'{name}' got no answer from {endpoint}: {e.Message}", DiagStatus.Fail, null,
                "the local resolver is not listening — is the session connected and bound to that port? A refused UDP port on loopback means nothing is answering there");
        }

        if (!DnsWire.TryParseResponse(data, out var rid, out var rcode, out _, out var answers) || rid != id)
        {
            return ($"'{name}' got an unparseable response from {endpoint}", DiagStatus.Fail, null,
                "the resolver answered with something this codec cannot read — version skew between client binaries?");
        }

        if (rcode != DnsWire.RcodeNoError)
        {
            var why = $"{name} should resolve while registered — the zone or the directory behind it is broken";
            return ($"'{name}' -> {RcodeName(rcode)}", strict ? DiagStatus.Fail : DiagStatus.Warn,
                strict ? null : "the peer may have left the mesh since the snapshot — re-run to confirm",
                strict ? why : null);
        }

        var ip = answers.FirstOrDefault(a => a.Type == DnsWire.TypeA).A;
        if (ip is null)
        {
            return ($"'{name}' -> NOERROR without an A record", DiagStatus.Warn,
                "the overlay is IPv4-only: a NODATA answer means the directory entry lost its IP lease", null);
        }

        if (expected is not null && !expected.Equals(ip))
        {
            return ($"'{name}' -> {ip}, expected {expected}", DiagStatus.Warn,
                $"answer disagrees with the directory for {name}: the 5 s TTL says a re-leased IP converges quickly — re-run before acting on this", null);
        }

        return ($"'{name}' -> {ip}", DiagStatus.Pass, null, null);
    }

    /// <summary>Warn beats Pass; any soft hint travels with the first downgrade so the report keeps one actionable line.</summary>
    private static (DiagStatus, string?) Worst(DiagStatus current, DiagStatus incoming, string? hint, string? incomingHint)
        => incoming > current ? (incoming, incomingHint ?? hint) : (current, hint);

    private static IPAddress? ParseIp(string? ip)
        => IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;

    private static string RcodeName(int rcode) => rcode switch
    {
        DnsWire.RcodeNxDomain => "NXDOMAIN",
        DnsWire.RcodeServFail => "SERVFAIL",
        DnsWire.RcodeRefused => "REFUSED",
        DnsWire.RcodeFormErr => "FORMERR",
        _ => $"rcode {rcode}",
    };

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
