using System.Net;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Protocol;

namespace IdNet.Client.Cli;

/// <summary>The one-shot <c>internet-filter</c> command (plan internet-filter #161): manages the client egress filter in the
/// shared routing file directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms and changes
/// verdicts on the next packet, no reconnect. <c>list</c> shows the mode, the two lists and — when domain rules could never
/// match on this machine (system DNS mode observes no names) — says so; <c>add</c> auto-classifies the entry (an
/// <c>a.b.c.d/prefix</c> joins the CIDR list, anything else is a domain regex); <c>remove</c> takes the exact entry text.
/// All validation runs through the store, so an entry the API would refuse gets the same message and saves nothing.</summary>
internal static class InternetFilterCommand
{
    private const string Usage = "usage: {binary} internet-filter list | mode all|whitelist|blacklist|off | add <entry> | remove <entry>";

    public static int Run(string[] args, string binary, string? routingPath = null) // routingPath: tests redirect; null = the default shared file
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage.Replace("{binary}", binary)); return 0; }
        if (args.Length < 2) { Console.Error.WriteLine(Usage.Replace("{binary}", binary)); return 2; }
        using var store = new RoutingSettings(routingPath); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list":
                {
                    var f = store.InternetFilterState;
                    Console.WriteLine($"internet filter: {(f.Mode == InternetFilterMode.Off ? "(off — internet traffic is not filtered)" : f.Mode.ToWire())}");
                    Console.WriteLine($"domains: {f.Domains.Count} · cidrs: {f.Cidrs.Count}");
                    if (f.Mode == InternetFilterMode.Off)
                    {
                        Console.WriteLine("mode all refuses every internet destination; whitelist refuses everything outside the lists; blacklist refuses only what they name — LAN and mesh always stay reachable");
                        return 0;
                    }

                    if (f.Domains.Count > 0)
                    {
                        CliOutput.PrintTable(["DOMAIN REGEX"], f.Domains.Select(d => new[] { d }).ToArray());
                    }

                    if (f.Cidrs.Count > 0)
                    {
                        CliOutput.PrintTable(["CIDR"], f.Cidrs.Select(c => new[] { c }).ToArray());
                    }

                    if (f.WantsObservation && store.DnsMode == ClientDnsMode.System)
                    {
                        Console.WriteLine("note: DNS mode is 'system' — names are not observed, so the domain rules are inert on this machine; the IP/CIDR rules still apply (switch the client to dns-forwarding DNS to arm the domain side)");
                    }

                    if (f.Domains.Count == 0 && f.Cidrs.Count == 0)
                    {
                        Console.WriteLine(f.Mode == InternetFilterMode.All
                            ? "no entries needed — 'all' refuses every internet destination"
                            : "empty lists — every internet destination is refused (fail-closed) until you add one");
                    }

                    return 0;
                }

            case "mode":
                {
                    if (args.Length < 3 || InternetFilterModes.TryParse(args[2]) is null)
                    {
                        Console.Error.WriteLine($"usage: {binary} internet-filter mode all|whitelist|blacklist|off");
                        return 2;
                    }

                    var err = store.SetInternetFilter(args[2], null, null); // null lists keep them; "off" clears the whole block — validated + persisted in one step
                    if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    Console.WriteLine(args[2].Trim().ToLowerInvariant() == "off"
                        ? "internet filter off — every destination is reachable again; a running instance applies this live, no reconnect"
                        : $"internet filter mode set to {args[2].Trim().ToLowerInvariant()} — a running instance applies it on the next packet, no reconnect");
                    return 0;
                }

            case "add":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} internet-filter add <entry>"); return 2; }
                    var entry = args[2].Trim();
                    var f = store.InternetFilterState;
                    string? err;
                    if (LooksLikeCidr(entry))
                    {
                        // The CIDR list already holds canonical entries — re-adding an equivalent range is a no-op the
                        // store would silently dedupe; say it instead of pretending a change happened.
                        if (f.Cidrs.Contains(entry, StringComparer.Ordinal) || f.Cidrs.Contains(CanonicalCidr(entry), StringComparer.Ordinal))
                        {
                            Console.Error.WriteLine($"error: cidr '{entry}' is already in the filter");
                            return 1;
                        }

                        err = store.SetInternetFilter(null, null, [.. f.Cidrs, entry]);
                        if (err is null) { Console.WriteLine($"added CIDR {CanonicalCidr(entry)} — a running instance picks this up without reconnect"); }
                    }
                    else
                    {
                        if (f.Domains.Contains(entry, StringComparer.Ordinal))
                        {
                            Console.Error.WriteLine($"error: domain '{entry}' is already in the filter");
                            return 1;
                        }

                        err = store.SetInternetFilter(null, [.. f.Domains, entry], null);
                        if (err is null) { Console.WriteLine($"added domain regex '{entry}' — a running instance picks this up without reconnect"); }
                    }

                    if (err is not null) { Console.Error.WriteLine($"error: {err}"); return 1; }
                    return 0;
                }

            case "remove":
                {
                    if (args.Length < 3) { Console.Error.WriteLine($"usage: {binary} internet-filter remove <entry>"); return 2; }
                    var entry = args[2].Trim();
                    var f = store.InternetFilterState;
                    if (f.Domains.Contains(entry, StringComparer.Ordinal))
                    {
                        store.SetInternetFilter(null, f.Domains.Where(d => !d.Equals(entry, StringComparison.Ordinal)).ToArray(), null);
                        Console.WriteLine($"removed domain regex '{entry}' — a running instance picks this up without reconnect");
                        return 0;
                    }

                    var canonical = LooksLikeCidr(entry) ? CanonicalCidr(entry) : entry;
                    if (f.Cidrs.Contains(entry, StringComparer.Ordinal) || f.Cidrs.Contains(canonical, StringComparer.Ordinal))
                    {
                        store.SetInternetFilter(null, null, f.Cidrs.Where(c => !c.Equals(entry, StringComparison.Ordinal) && !c.Equals(canonical, StringComparison.Ordinal)).ToArray());
                        Console.WriteLine($"removed CIDR {canonical} — a running instance picks this up without reconnect");
                        return 0;
                    }

                    Console.Error.WriteLine($"error: no filter entry '{entry}' — list shows the exact texts (mode {f.Mode.ToWire()}, {f.Domains.Count} domains, {f.Cidrs.Count} cidrs)");
                    return 1;
                }

            default:
                Console.Error.WriteLine(Usage.Replace("{binary}", binary));
                return 2;
        }
    }

    /// <summary>Auto-classification: a dotted-quad before the slash is CIDR intent even when the prefix is broken — then the
    /// store's CIDR message names it, instead of a typo'd range silently becoming a (valid!) regex. Anything else is a domain regex.</summary>
    private static bool LooksLikeCidr(string entry)
    {
        var slash = entry.IndexOf('/');
        return slash > 0 && entry.IndexOf('.') > 0 && IPAddress.TryParse(entry[..slash], out _);
    }

    private static string CanonicalCidr(string entry) => Ipv4Cidr.TryParse(entry, out var p) ? p.Cidr : entry;
}
