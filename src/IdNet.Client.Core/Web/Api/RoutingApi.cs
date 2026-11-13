using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Protocol;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral routing area of the web API (plan android-web-ui-parity task 03): local-subnet LAN bypass + the machine-wide
/// DNS egress choice (plan client-dns-modes) + per-domain exit-node rules (plan exit-node-domain-rules), moved verbatim out of
/// <c>RoutingEndpoints</c>' lambdas — validation order and wording are part of the contract. Purely machine-local settings — they
/// have no server-side meaning, so (unlike profiles) they are never imported and live in their own store file
/// (<see cref="RoutingSettings"/>), hot-reloaded into the live session (the DNS choice excepted: it applies at connect).</summary>
internal static class RoutingApi
{
    private sealed record ExitRuleDto(string? Id, string? Pattern, string? Gateway);

    /// <summary>One app assignment as the web UI sends/receives it (plan static-exit-node-groups): the app id and the ONE gateway
    /// its traffic leaves through (a node id, <c>local</c> or <c>""</c> = follow the Connection page target on hosts that cannot pick
    /// a node per app).</summary>
    private sealed record WireAppDto(string? App, string? Gateway);

    /// <summary>The <c>internetFilter</c> slot as the web UI sends/receives it (plan internet-filter #161): the methodology
    /// plus the two entry lists. On the wire <c>mode</c> is always present (<c>"off"</c> when unset); on PUT every key is
    /// its own tri-state — present replaces, absent keeps.</summary>
    private sealed record InternetFilterDto(string? Mode, List<string>? Domains, List<string>? Cidrs);

    /// <summary>The dry-run body of <c>POST /api/routing/check</c>: an unsaved working set of rules, an optional default
    /// gateway and an optional test domain. Nothing in it is persisted. Plan static-exit-node-groups: the draft's
    /// <c>domainOff</c> gateway list drops the rules of switched-off static sections from the match, and a draft
    /// <c>domainRulesEnabled: false</c> answers <c>rulesOff: true</c>. Plan internet-filter #161: a draft
    /// <c>internetFilter</c> block is validated with the save path's rules and — with a test domain and/or <c>ip</c> —
    /// answers the draft verdict; the CIDR side judges without any DNS.</summary>
    private sealed record CheckDto(List<ExitRuleDto?>? Rules, string? Default, string? Domain, List<string>? DomainOff = null, bool? DomainRulesEnabled = null, InternetFilterDto? InternetFilter = null, string? Ip = null);

    /// <summary>The PUT body's slots are all "present sets, absent keeps" — but for the exit block that tri-state is PER KEY: its
    /// <c>default</c>/rules/<c>apps</c>/<c>domainOff</c>/<c>appOff</c> keys each keep their stored value when absent (the UI's traffic-rules save
    /// sends <c>apps</c> only when the app assignments changed, and never <c>default</c>), and replace/clear it when present. Key PRESENCE only survives in the raw JSON tree — POCO binding
    /// collapses an absent key and an explicit null alike — so the body is parsed as one here rather than into a DTO.
    /// The retired <c>groups</c>/<c>appGroups</c> keys (plan exit-node-rule-groups / traffic-rules-app-groups) are unknown keys — ignored, nothing written.</summary>

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/routing", (_, app) => Task.FromResult(ApiResponse.Ok(new
        {
            localSubnets = app.Routing.LocalSubnets,
            advertisedSubnets = app.Routing.AdvertisedSubnets, // plan exit-node-lan-access: the LAN CIDRs this device advertises through its exit node (advertised only while the exit role is active)
            appRulesEnabled = app.Routing.AppRulesEnabled,       // plan traffic-rules-switches: the App rules section switch — a keyless file reads as true
            domainRulesEnabled = app.Routing.DomainRulesEnabled, // plan traffic-rules-switches: the Domain rules section switch — a keyless file reads as true
            observeDns = app.Routing.ObserveDns, // capture flag; a pre-feature file reads as false (observation follows rule presence)
            transport = RoutingSettings.TransportName(app.Routing.Transport), // plan tcp-data-transport: "udp" | "tcp" for the next connect — a pre-feature file reads as udp
            dnsMode = app.Routing.DnsMode.ToWire(), // plan dns-two-mode-unification: machine-wide DNS egress (dns-forwarding | system) — a pre-move file reads as system (default)
            dnsProviders = app.Routing.DnsProviders, // ordered forwarder chain (plan dns-doh-failover-cache, renamed by dns-forwarding #135) — never-configured reads as cloudflare, google, adguard
            systemDns = app.Engine.Platform.DetectSystemDns().Select(s => new { address = s.Address, source = s.Source }), // plan system-dns #167: this machine's CURRENT DNS servers as the platform detects them (the `system` alias expands to exactly these at connect); [] when detection cannot answer — the DNS page shows a line with an add button, or the honest notice without one
            exitNodes = new
            {
                @default = app.Routing.DefaultExitNodeId, // 'default' is a C# keyword — the serialized key stays plain
                rules = app.Routing.ExitRules.Select(r => new { r.Id, pattern = r.Pattern, gateway = r.Gateway }), // plan static-exit-node-groups: a rule names its gateway directly; [] when none
                apps = app.Routing.AppGroups.SelectMany(g => g.Apps.Select(a => new { app = a, gateway = g.Gateway })), // flat assignments in gateway order (plan static-exit-node-groups); the STORED view, switched-off gateways included; [] when none
                domainOff = app.Routing.DomainGroupsOff, // gateways whose domain rules are switched off (plan static-exit-node-groups); [] when none
                appOff = app.Routing.AppGroupsOff,       // gateways whose app assignments are switched off; may name "" — the follow-the-target bucket; [] when none
            },
            // Plan internet-filter #161: always present — mode "off" with empty lists when the block is unset, so the SPA
            // never has to distinguish "feature missing" from "filter off".
            internetFilter = new
            {
                mode = app.Routing.InternetFilterState.Mode.ToWire(),
                domains = app.Routing.InternetFilterState.Domains,
                cidrs = app.Routing.InternetFilterState.Cidrs,
            },
        }))),

        new("PUT", "/api/routing", async (req, app) =>
        {
            JsonObject body;
            try { body = await req.BindAsync<JsonObject>() ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); } // garbage JSON / wrong types — same 400 contract as every other endpoint

            try
            {
                // Data-plane transport (plan tcp-data-transport): validated before ANY slot is written — an unknown value is a 400 that saves nothing.
                string? transport = null;
                if (body.TryGetPropertyValue("transport", out var tr) && tr is not null)
                {
                    transport = tr.GetValue<string>();
                    if (RoutingSettings.ParseTransport(transport) is null)
                    {
                        return ApiResponse.Err($"unknown transport '{transport.Trim()}' — use udp or tcp", ApiStatus.BadRequest);
                    }
                }

                // Section switches (plan traffic-rules-switches): present boolean sets, absent/null keeps; any other type is a 400 here,
                // before any slot is written. They land with the exit block below, in the same MergeExitBlock write.
                if (OptionalFlag(body, "appRulesEnabled", out var appRulesEnabled) is { } arErr)
                {
                    return ApiResponse.Err(arErr, ApiStatus.BadRequest);
                }

                if (OptionalFlag(body, "domainRulesEnabled", out var domainRulesEnabled) is { } drErr)
                {
                    return ApiResponse.Err(drErr, ApiStatus.BadRequest);
                }

                // The exit block: per-key tri-state. `default` present-string sets it, present-null/"" clears it, ABSENT keeps the stored pick;
                // `rules`/`apps`/`domainOff`/`appOff` a present array replaces ([] = clear), absent/null keeps — so a domain-rules save
                // without the app part keeps the app assignments (plan static-exit-node-groups).
                var defPresent = false; string? defValue = null; List<ExitNodeRule>? rules = null; List<string>? domainOff = null; List<WireAppDto?>? appDtos = null; List<string>? appOff = null;
                if (body.TryGetPropertyValue("exitNodes", out var en) && en is JsonObject eno) // absent or explicit-null → no change to the block at all
                {
                    if (eno.TryGetPropertyValue("default", out var dn)) { defPresent = true; defValue = dn?.GetValueKind() == JsonValueKind.String ? dn.GetValue<string>() : null; }
                    if (eno.TryGetPropertyValue("rules", out var rn) && rn is not null) // an element with no gateway is rejected by the store's validation (every rule names its gateway)
                    {
                        rules = rn.Deserialize<List<ExitRuleDto>>(ApiJson.Options)?.Select(r => new ExitNodeRule(r.Id ?? "", r.Pattern ?? "", r.Gateway ?? "")).ToList();
                    }

                    if (eno.TryGetPropertyValue("domainOff", out var don) && don?.GetValueKind() is not (null or JsonValueKind.Null)) // present array replaces ([] clears); absent/null keeps stored
                    {
                        if (OffListError(don!, "exitNodes.domainOff") is { } doErr)
                        {
                            return ApiResponse.Err(doErr, ApiStatus.BadRequest);
                        }

                        domainOff = OffList(don!);
                    }

                    if (eno.TryGetPropertyValue("apps", out var an) && an?.GetValueKind() is not (null or JsonValueKind.Null)) // present array replaces ([] clears); absent/null keeps stored
                    {
                        appDtos = an!.Deserialize<List<WireAppDto?>>(ApiJson.Options);
                    }

                    if (eno.TryGetPropertyValue("appOff", out var aoffn) && aoffn?.GetValueKind() is not (null or JsonValueKind.Null))
                    {
                        if (OffListError(aoffn!, "exitNodes.appOff") is { } aoErr)
                        {
                            return ApiResponse.Err(aoErr, ApiStatus.BadRequest);
                        }

                        appOff = OffList(aoffn!);
                    }
                }

                // The internet filter (plan internet-filter #161): its own per-key tri-state block — a present key replaces
                // ([] clears the list), absent keeps the stored value, and mode "off" clears the whole block. Everything is
                // validated HERE, before any slot is written (a 400 saves nothing); the store call below only lands it.
                // A host without DNS name visibility (Android — IClientPlatform.FilterDomainsUnsupported) refuses a request
                // that would carry domain entries; CIDR-only writes pass.
                string? filterMode = null;
                List<string>? filterDomains = null;
                List<string>? filterCidrs = null;
                if (body.TryGetPropertyValue("internetFilter", out var iff) && iff is not null)
                {
                    if (iff is not JsonObject ifo)
                    {
                        return ApiResponse.Err("internetFilter must be an object of mode, domains and cidrs", ApiStatus.BadRequest);
                    }

                    if (ifo.TryGetPropertyValue("mode", out var fmode) && fmode is not null && fmode.GetValueKind() != JsonValueKind.Null)
                    {
                        filterMode = fmode.GetValue<string>();
                        if (InternetFilterModes.TryParse(filterMode) is null)
                        {
                            return ApiResponse.Err($"unknown internet-filter mode '{filterMode.Trim()}' — use all, whitelist, blacklist or off", ApiStatus.BadRequest);
                        }
                    }

                    if (ifo.TryGetPropertyValue("domains", out var fdom) && fdom?.GetValueKind() is not (null or JsonValueKind.Null)) // present array replaces ([] clears); absent/null keeps stored
                    {
                        if (StringListError(fdom!, "internetFilter.domains") is { } fdErr)
                        {
                            return ApiResponse.Err(fdErr, ApiStatus.BadRequest);
                        }

                        filterDomains = StringList(fdom!);
                        if (filterDomains.Count > 0 && app.Engine.Platform.FilterDomainsUnsupported is { } why)
                        {
                            return ApiResponse.Err($"domain filtering is not available on {app.Engine.Platform.Name} — {why}", ApiStatus.BadRequest);
                        }
                    }

                    if (ifo.TryGetPropertyValue("cidrs", out var fcidr) && fcidr?.GetValueKind() is not (null or JsonValueKind.Null))
                    {
                        if (StringListError(fcidr!, "internetFilter.cidrs") is { } fcErr)
                        {
                            return ApiResponse.Err(fcErr, ApiStatus.BadRequest);
                        }

                        filterCidrs = StringList(fcidr!);
                    }

                    // Value validation mirrors the store's SetInternetFilter wording exactly — the UI shows the same line
                    // whether it checks or saves, and a bad entry 400s before any slot in this body was written.
                    if (filterDomains is not null)
                    {
                        for (var i = 0; i < filterDomains.Count; i++)
                        {
                            if (RoutingSettings.ValidatePattern(filterDomains[i]) is { } perr)
                            {
                                return ApiResponse.Err($"domain #{i + 1}: {perr}", ApiStatus.BadRequest);
                            }
                        }
                    }

                    if (filterCidrs is not null)
                    {
                        for (var i = 0; i < filterCidrs.Count; i++)
                        {
                            if (!LanCidr.TryParse(filterCidrs[i], out _))
                            {
                                return ApiResponse.Err($"cidr #{i + 1}: '{filterCidrs[i]}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'", ApiStatus.BadRequest);
                            }
                        }
                    }
                }

                // Plan macos-app-groups: the host's app capabilities ("this device", path ids) and its canonical app ids are checked
                // here, before the first slot below is written, so such a 400 writes nothing; the normalized ids are what MergeExitBlock
                // stores and validates (duplicates included).
                List<AppGroup>? appGroups = null;
                if (appDtos is not null)
                {
                    if (HostApps(appDtos, app.Engine.Platform, out appGroups) is { } hostErr)
                    {
                        return ApiResponse.Err(hostErr, ApiStatus.BadRequest);
                    }
                }

                // Advertised LAN subnets (plan exit-node-lan-access): a present array replaces ([] clears), absent/null keeps. It can FAIL validation like the exit block below, so it lands first — a 400 must never leave a partial save.
                if (body.TryGetPropertyValue("advertisedSubnets", out var asn) && asn is not null)
                {
                    if (app.Routing.SetAdvertisedSubnets(asn.Deserialize<List<string>>(ApiJson.Options)) is { } aerr)
                    {
                        return ApiResponse.Err(aerr, ApiStatus.BadRequest);
                    }
                }

                // The exit block: it can fail validation too (rule patterns/gateways, app assignments), and a 400 must never leave a partial save —
                // the app assignments are validated inside the SAME merge (plan static-exit-node-groups), so a bad rule writes no app either.
                // A host that can pick a node per app requires every app assignment to name a gateway (a node or this device).
                // Plan traffic-rules-switches: the per-gateway switches ride on the off-lists and the section switches on the same
                // merge, so a rejected block changes neither; a switches-only body goes through the section setters, which never fail.
                if (defPresent || rules is not null || domainOff is not null || appDtos is not null || appOff is not null)
                {
                    if (app.Routing.MergeExitBlock(defPresent, defValue, rules, domainOff,
                            appGroups, appOff, requireAppGateway: app.Engine.Platform.AppExitNodesUnsupported is null, appRulesEnabled, domainRulesEnabled) is { } err)
                    {
                        return ApiResponse.Err(err, ApiStatus.BadRequest);
                    }
                }
                else
                {
                    if (appRulesEnabled is { } appOn)
                    {
                        app.Routing.SetAppRulesEnabled(appOn);
                    }

                    if (domainRulesEnabled is { } domainOn)
                    {
                        app.Routing.SetDomainRulesEnabled(domainOn); // a live full-tunnel session drops/restores the rules hot
                    }
                }

                // DNS egress (plan client-dns-modes, widened by dns-doh-failover-cache, renamed by dns-forwarding #135):
                // present sets, absent keeps — validated like the blocks above (unknown mode / unresolvable entry = 400,
                // nothing saved). The RETIRED keys `dohProvider` and `dohProviders` are refused by name (deliberate
                // deviation from ignore-unknown-keys: it tells an old client its key died, instead of silently doing nothing).
                string? dnsMode = null;
                IReadOnlyList<string>? dnsProviders = null;
                if (body.TryGetPropertyValue("dnsMode", out var dm) && dm is not null)
                {
                    dnsMode = dm.GetValue<string>();
                }

                if (body.ContainsKey("dohProvider"))
                {
                    return ApiResponse.Err("dohProvider is retired — send dnsProviders, an ordered array of DNS server addresses, provider names or https URLs", ApiStatus.BadRequest);
                }

                if (body.ContainsKey("dohProviders"))
                {
                    return ApiResponse.Err("dohProviders is retired — send dnsProviders, an ordered array of DNS server addresses, provider names or https URLs", ApiStatus.BadRequest);
                }

                if (body.TryGetPropertyValue("dnsProviders", out var dps) && dps is not null)
                {
                    if (DnsListError(dps) is { } psErr)
                    {
                        return ApiResponse.Err(psErr, ApiStatus.BadRequest);
                    }

                    dnsProviders = DnsList(dps);
                }

                if ((dnsMode is not null || dnsProviders is not null)
                    && app.Routing.SetDns(dnsMode, dnsProviders) is { } derr)
                {
                    return ApiResponse.Err(derr, ApiStatus.BadRequest);
                }

                // The filter block, fully validated above — SetInternetFilter keeps absent parts, writes canonical CIDRs,
                // and swapping the policy hot-applies the live session (plan internet-filter #161, no reconnect).
                if ((filterMode is not null || filterDomains is not null || filterCidrs is not null)
                    && app.Routing.SetInternetFilter(filterMode, filterDomains, filterCidrs) is { } ferr)
                {
                    return ApiResponse.Err(ferr, ApiStatus.BadRequest);
                }

                // The other four slots: present sets, absent keeps — plain value semantics.
                if (body.TryGetPropertyValue("localSubnets", out var ls) && ls is not null)
                {
                    app.Routing.SetLocalSubnets(ls.Deserialize<List<string>>(ApiJson.Options) ?? []);
                }

                if (body.TryGetPropertyValue("observeDns", out var od) && od is not null)
                {
                    app.Routing.SetObserveDns(od.GetValue<bool>()); // capture flag — independent of everything else; a live session re-applies its DNS plumbing on the policy swap it causes
                }

                if (transport is not null)
                {
                    app.Routing.SetTransport(transport); // plan tcp-data-transport: validated above; no policy re-apply — the NEXT connect only (a live session keeps its transport)
                }
            }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); }

            return ApiResponse.Ok(new { ok = true });
        })
        { ConsumesJson = true },

        // Dry-run check for the rules editor: per-index pattern errors (the SAME validation the save path runs) plus, when a
        // test domain is given, which rule would win it and the resulting gateway candidates. Nothing is persisted.
        new("POST", "/api/routing/check", async (req, app) =>
        {
            CheckDto body;
            try { body = await req.BindAsync<CheckDto>() ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); } // garbage JSON / wrong types — same 400 contract as every other endpoint

            var rules = body.Rules ?? [];
            // Plan static-exit-node-groups: the draft's switched-off gateways (ordinal, like the store's off-lists) — their rules are
            // still validated below but never match; a gateway not listed is on.
            var offGateways = new HashSet<string>(body.DomainOff ?? [], StringComparer.Ordinal);
            bool? rulesOff = body.DomainRulesEnabled == false ? true : null; // omitted unless the draft's Domain rules switch is off
            var errors = new List<object>();
            var valid = new List<(int Index, ExitNodeRule Rule)>(); // the rules WITHOUT errors, keeping their request index for reporting
            for (var i = 0; i < rules.Count; i++)
            {
                var pattern = rules[i]?.Pattern ?? "";
                if (RoutingSettings.ValidatePattern(pattern) is { } err)
                {
                    errors.Add(new { index = i, message = err });
                }
                else if (!offGateways.Contains((rules[i]?.Gateway ?? "").Trim()))
                {
                    valid.Add((i, new ExitNodeRule("", pattern.Trim(), (rules[i]?.Gateway ?? "").Trim())));
                }
            }

            var domain = (body.Domain ?? "").Trim();

            // Plan internet-filter #161: the draft filter gets the save path's validation (same per-entry wording, nothing
            // persisted), and — when a test domain and/or IPv4 address is given — its verdict. The CIDR side judges without
            // any DNS; a bare test domain probes as if it had just resolved (a domain hit allows under a whitelist even
            // with no CIDR match).
            var filterErrors = new List<object>();
            object? filterAnswer = null;
            if (body.InternetFilter is { } draft)
            {
                var mode = InternetFilterModes.TryParse(draft.Mode);
                if (mode is null && (draft.Mode ?? "").Trim().Length > 0)
                {
                    filterErrors.Add(new { field = "mode", message = $"unknown internet-filter mode '{draft.Mode!.Trim()}' — use all, whitelist, blacklist or off" });
                }

                var fDomains = (draft.Domains ?? []).Select(d => (d ?? "").Trim()).ToList();
                var fCidrs = (draft.Cidrs ?? []).Select(c => (c ?? "").Trim()).ToList();
                var usable = mode is not null || string.IsNullOrWhiteSpace(draft.Mode);
                for (var i = 0; i < fDomains.Count && usable; i++)
                {
                    if (RoutingSettings.ValidatePattern(fDomains[i]) is { } perr)
                    {
                        usable = false;
                        filterErrors.Add(new { field = "domains", index = i, message = $"domain #{i + 1}: {perr}" });
                    }
                }

                for (var i = 0; i < fCidrs.Count && usable; i++)
                {
                    if (!LanCidr.TryParse(fCidrs[i], out _))
                    {
                        usable = false;
                        filterErrors.Add(new { field = "cidrs", index = i, message = $"cidr #{i + 1}: '{fCidrs[i]}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'" });
                    }
                }

                var ipText = (body.Ip ?? "").Trim();
                IPAddress? probeIp = null;
                if (ipText.Length > 0 && !IPAddress.TryParse(ipText, out probeIp))
                {
                    usable = false;
                    filterErrors.Add(new { field = "ip", message = $"'{ipText}' is not an IPv4 address" });
                }

                if (usable && (domain.Length > 0 || ipText.Length > 0))
                {
                    var probe = new InternetFilterPolicy();
                    probe.Set(mode ?? InternetFilterMode.Off, fDomains, fCidrs);
                    var verdict = probe.VerdictFor(probeIp ?? IPAddress.Any, domain.Length > 0 ? [domain] : null);
                    filterAnswer = new { verdict = verdict == FilterVerdict.Block ? "block" : "allow" };
                }
            }

            if (domain.Length == 0)
            {
                return ApiResponse.Ok(new { errors, rulesOff, filterErrors, internetFilter = filterAnswer });
            }

            var def = (body.Default ?? "").Trim();
            var policy = new ExitRoutingPolicy(def.Length > 0 ? def : null, valid.Select(v => v.Rule));
            string[] domains = [domain];
            int? ruleIndex = null;
            string? gateway = null;
            foreach (var (index, rule) in valid) // FirstRuleMatch only yields the gateway — a one-rule policy per rule gives the index with the exact same match semantics
            {
                if (new ExitRoutingPolicy(null, [rule]).FirstRuleMatch(domains) is not null)
                {
                    ruleIndex = index;
                    gateway = rule.Gateway.Length > 0 ? rule.Gateway : null;
                    break;
                }
            }

            // A JsonObject keeps explicit nulls (the POCO contract would omit them) — ruleIndex/gateway are documented as int|null / string|null.
            var match = new JsonObject
            {
                ["ruleIndex"] = ruleIndex,
                ["gateway"] = gateway,
                ["candidates"] = new JsonArray([.. policy.Candidates(domains).Select(c => (JsonNode?)JsonValue.Create(c))]),
            };
            return ApiResponse.Ok(new { errors, match, rulesOff, filterErrors, internetFilter = filterAnswer }); // rulesOff: the match is still computed — the UI marks it "not applied"
        })
        { ConsumesJson = true },
    ];

    /// <summary>The incoming <c>exitNodes.apps</c> flat entries checked against what THIS host can do and turned into the list
    /// <see cref="RoutingSettings.MergeExitBlock"/> stores (plan static-exit-node-groups), COLLECTED PER GATEWAY in first-seen order: an
    /// entry whose gateway is <c>local</c> on a host with
    /// <see cref="IClientPlatform.AppLocalUnsupported"/> is refused; an app id starting with <c>/</c> on a host without
    /// <see cref="IClientPlatform.AppPaths"/> is refused; every other (trimmed, non-empty) app id passes through
    /// <see cref="IClientPlatform.NormalizeAppId"/> and its canonical form is what <paramref name="groups"/> carries — so duplicate
    /// detection in the store runs on normalized ids. The store's own rules (duplicates, gateway required, node limit) are left
    /// to <c>MergeExitBlock</c>. Returns the first error (the PUT's 400 message, nothing written), or null.</summary>
    private static string? HostApps(IReadOnlyList<WireAppDto?> dtos, IClientPlatform platform, out List<AppGroup> groups)
    {
        groups = [];
        var at = new Dictionary<string, int>(StringComparer.Ordinal); // gateway → index in groups (first-seen order)
        var localUnsupported = platform.AppLocalUnsupported; // read once, like DesktopApp.GetState
        foreach (var dto in dtos)
        {
            var gateway = (dto?.Gateway ?? "").Trim();
            if (localUnsupported is not null && gateway == Gateway.Local)
            {
                return $"“this device” is not available on {platform.Name} for app rules — {localUnsupported}";
            }

            var id = (dto?.App ?? "").Trim();
            if (id.Length == 0)
            {
                continue; // the store drops empty ids anyway
            }

            if (id.StartsWith('/') && !platform.AppPaths)
            {
                return $"app “{id}”: paths are not supported on this platform";
            }

            var (normalized, error) = platform.NormalizeAppId(id);
            if (error is not null)
            {
                return error;
            }

            var app = normalized ?? id; // no canonical form offered: the id as given
            if (!at.TryGetValue(gateway, out var i))
            {
                at[gateway] = i = groups.Count;
                groups.Add(new AppGroup(gateway, gateway, []));
            }

            groups[i] = groups[i] with { Apps = [.. groups[i].Apps, app] };
        }

        return null;
    }

    /// <summary>An optional boolean slot of the PUT body (plan traffic-rules-switches): absent or null → <paramref name="value"/> null
    /// (keep the stored value); <c>true</c>/<c>false</c> → that value; any other JSON type → the 400 message.</summary>
    private static string? OptionalFlag(JsonObject body, string key, out bool? value)
    {
        value = null;
        if (!body.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        switch (node.GetValueKind())
        {
            case JsonValueKind.True:
                value = true;
                return null;
            case JsonValueKind.False:
                value = false;
                return null;
            default:
                return $"{key} must be true or false";
        }
    }

    /// <summary>Shape check of a present <c>dnsProviders</c> node (plan dns-doh-failover-cache, renamed by dns-forwarding #135):
    /// an array of strings passes (an empty array is legal — no entries); any other shape returns the 400 message naming the
    /// path/index. Values themselves are validated by <c>RoutingSettings.SetDns</c> — one place, one message.</summary>
    private static string? DnsListError(JsonNode node)
    {
        if (node is not JsonArray array)
        {
            return "dnsProviders must be an array of DNS server addresses, provider names or https URLs";
        }

        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is null || array[i]!.GetValueKind() != JsonValueKind.String)
            {
                return $"dnsProviders[{i}] must be a DNS server address, provider name or https URL string";
            }
        }

        return null;
    }

    private static List<string> DnsList(JsonNode node) => [.. ((JsonArray)node).Select(n => n!.GetValue<string>())];

    /// <summary>Shape check of a present <c>internetFilter.domains</c>/<c>internetFilter.cidrs</c> node (plan internet-filter #161):
    /// an array of strings passes ([] clears the list); any other shape returns the 400 message naming the path/index.
    /// Values themselves are validated by the same store rules the save path uses — one wording, one place.</summary>
    private static string? StringListError(JsonNode node, string path)
    {
        if (node is not JsonArray array)
        {
            return $"{path} must be an array of strings";
        }

        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is null || array[i]!.GetValueKind() != JsonValueKind.String)
            {
                return $"{path}[{i}] must be a string";
            }
        }

        return null;
    }

    private static List<string> StringList(JsonNode node) => [.. ((JsonArray)node).Select(n => n!.GetValue<string>().Trim())];

    /// <summary>Shape check of a present <c>domainOff</c>/<c>appOff</c> node (plan static-exit-node-groups): an array of strings passes;
    /// any other shape (non-array, null element, non-string element) returns the 400 message naming the path.</summary>
    private static string? OffListError(JsonNode node, string path)
    {
        if (node is not JsonArray array)
        {
            return $"{path} must be an array of gateway ids";
        }

        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is null || array[i]!.GetValueKind() != JsonValueKind.String)
            {
                return $"{path}[{i}] must be a gateway id string";
            }
        }

        return null;
    }

    /// <summary>A validated off-list node as strings: entries trimmed, deduped ordinally, order kept; <c>""</c> (the follow-the-target
    /// bucket) is a legitimate member of <c>appOff</c>.</summary>
    private static List<string> OffList(JsonNode node)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. ((JsonArray)node).Select(n => n!.GetValue<string>().Trim()).Where(seen.Add)];
    }
}
