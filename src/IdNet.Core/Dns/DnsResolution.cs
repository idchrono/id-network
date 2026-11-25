using System.Net;

namespace IdNet.Core.Dns;

/// <summary>The outcome of <see cref="DnsServer.ResolveAsync"/> (spec #300 route trace): an A lookup run through the
/// session resolver's own query path, with its provenance — which source answered, which forwarder entry, and whether
/// the forwarder's cache served it. <paramref name="Resolver"/> is <see cref="MeshDirectory"/> for <c>*.idnet</c>,
/// <see cref="Forwarder"/> for a forwarded name, <see cref="None"/> when this resolver has no forwarder (zone-only:
/// the caller falls back to the OS resolver). <paramref name="AnsweredBy"/> is the forwarder list entry that produced
/// the answer (for a cache hit, the entry that filled the cache); null for zone answers and failures.
/// <paramref name="Addresses"/> are the answer's A records in wire order — empty on any failure and on NOERROR without
/// A data. <paramref name="Error"/> names why no answer came back (SERVFAIL / exhausted chain, NXDOMAIN, no forwarder,
/// a name that cannot be queried); null on NOERROR, with or without A data.</summary>
public sealed record DnsResolution(string Resolver, string? AnsweredBy, bool FromCache, IReadOnlyList<IPAddress> Addresses, string? Error)
{
    /// <summary>Answered from the <c>*.idnet</c> zone by the live mesh device directory.</summary>
    public const string MeshDirectory = "mesh-directory";

    /// <summary>Answered (or failed) through the attached <see cref="DnsForwarder"/> chain.</summary>
    public const string Forwarder = "forwarder";

    /// <summary>Not answered: the resolver is zone-only (no forwarder) or the name could not be queried.</summary>
    public const string None = "none";
}
