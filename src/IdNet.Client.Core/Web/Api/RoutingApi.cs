using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral routing area of the web API (plan android-web-ui-parity task 03): local-subnet LAN bypass + the machine-wide
/// DNS egress choice (plan client-dns-modes) + per-domain exit-node rules (plan exit-node-domain-rules), moved verbatim out of
/// <c>RoutingEndpoints</c>' lambdas — validation order and wording are part of the contract. Purely machine-local settings — they
/// have no server-side meaning, so (unlike profiles) they are never imported and live in their own store file
/// (<see cref="RoutingSettings"/>), hot-reloaded into the live session (the DNS choice excepted: it applies at connect).</summary>
internal static class RoutingApi
{
    private sealed record ExitRuleDto(string? Id, string? Pattern, string? Gateway, string? Group);

    /// <summary>A named rule group (plan exit-node-rule-groups): one label + ONE gateway for every member pattern. <c>enabled</c>
    /// (plan traffic-rules-switches): absent/null = on, <c>false</c> keeps the group stored but its rules never match.</summary>
    private sealed record ExitGroupDto(string? Name, string? Gateway, bool? Enabled = null);

    /// <summary>An app group (plan traffic-rules-app-groups): one label + ONE gateway (a node id, <c>local</c> or <c>""</c> = not
    /// chosen) for every member app. <c>enabled</c> (plan traffic-rules-switches): absent/null = on, <c>false</c> keeps the group
    /// stored but its apps are treated as in no group.</summary>
    private sealed record AppGroupDto(string? Name, string? Gateway, List<string?>? Apps, bool? Enabled = null);

    /// <summary>The dry-run body of <c>POST /api/routing/check</c>: an unsaved working set of rules, an optional default
    /// gateway and an optional test domain. Nothing in it is persisted. Plan traffic-rules-switches: the draft's <c>groups</c>
    /// (only name + <c>enabled</c> are read) drop the rules of switched-off groups from the match, and a draft
    /// <c>domainRulesEnabled: false</c> answers <c>rulesOff: true</c>.</summary>
    private sealed record CheckDto(List<ExitRuleDto?>? Rules, string? Default, string? Domain, List<ExitGroupDto?>? Groups = null, bool? DomainRulesEnabled = null);

    /// <summary>The PUT body's slots are all "present sets, absent keeps" — but for the exit block that tri-state is PER KEY: its
    /// <c>default</c>/rules/<c>groups</c>/<c>appGroups</c> keys each keep their stored value when absent (a client that predates rule-groups must not wipe
    /// groups on a plain rules save), and replace/clear it when present. Key PRESENCE only survives in the raw JSON tree — POCO binding
    /// collapses an absent key and an explicit null alike — so the body is parsed as one here rather than into a DTO.</summary>

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/routing", (_, app) => Task.FromResult(ApiResponse.Ok(new
        {
            localSubnets = app.Routing.LocalSubnets,
            advertisedSubnets = app.Routing.AdvertisedSubnets, // plan exit-node-lan-access: the LAN CIDRs this device advertises through its exit node (advertised only while the exit role is active)
            exitRulesEnabled = app.Routing.ExitRoutingEnabled, // retired master switch (plan route-mode-selector) — read and written verbatim, nothing reads it
            appRulesEnabled = app.Routing.AppRulesEnabled,       // plan traffic-rules-switches: the App rules section switch — a keyless file reads as true
            domainRulesEnabled = app.Routing.DomainRulesEnabled, // plan traffic-rules-switches: the Domain rules section switch — a keyless file reads as true
            observeDns = app.Routing.ObserveDns, // capture flag; a pre-feature file reads as false (observation follows rule presence)
            fullTunnel = app.Routing.FullTunnel, // plan mesh-only-mode: since plan route-mode-selector DERIVED (routeMode != mesh) — kept for clients that predate routeMode
            routeMode = app.Routing.RouteMode.ToWire(), // plan route-mode-selector: full | mesh (plan full-tunnel-app-domain-rules) for the next connect — stored, or inferred from FullTunnel for a keyless file
            transport = RoutingSettings.TransportName(app.Routing.Transport), // plan tcp-data-transport: "udp" | "tcp" for the next connect — a pre-feature file reads as udp
            allowedApps = app.Routing.AllowedApps.Count > 0 ? app.Routing.AllowedApps : null, // plan android-web-ui-parity task 09: per-app VPN allowlist — OMITTED (null) when empty; since plan traffic-rules-app-groups a READ-ONLY mirror of the tunnel apps of exitNodes.appGroups (PUT refuses it)
            dnsMode = app.Routing.DnsMode.ToWire(), // plan dns-two-mode-unification: machine-wide DNS egress (direct-doh | system) — a pre-move file reads as system (default)
            dohProvider = app.Routing.DohProvider,  // preset name or https URL — a pre-move file reads as cloudflare
            exitNodes = new
            {
                @default = app.Routing.DefaultExitNodeId, // 'default' is a C# keyword — the serialized key stays plain
                groups = app.Routing.ExitGroups.Select(g => new { name = g.Name, gateway = g.Gateway, enabled = g.IsEnabled }), // plan exit-node-rule-groups; [] when none — enabled always a boolean (plan traffic-rules-switches)
                rules = app.Routing.ExitRules.Select(r => new { r.Id, pattern = r.Pattern, gateway = r.Gateway, group = r.Group }),
                appGroups = app.Routing.AppGroups.Select(g => new { name = g.Name, gateway = g.Gateway, apps = g.Apps, enabled = g.IsEnabled }), // plan traffic-rules-app-groups; [] when none — gateway "" = not chosen; the STORED groups, switched-off ones included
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

                // Route mode (plan route-mode-selector): validated with transport, before ANY slot is written — a non-string or an
                // unknown name is a 400 that saves nothing. When present it wins over the legacy fullTunnel alias below.
                RouteMode? routeMode = null;
                if (body.TryGetPropertyValue("routeMode", out var rm) && rm is not null)
                {
                    if (rm.GetValueKind() != JsonValueKind.String)
                    {
                        return ApiResponse.Err($"routeMode must be a string — use {RouteModes.Names}", ApiStatus.BadRequest);
                    }

                    var raw = rm.GetValue<string>();
                    routeMode = RouteModes.Parse(raw);
                    if (routeMode is null)
                    {
                        // Plan full-tunnel-app-domain-rules: the removed apps/domains get their own "was removed" text.
                        return ApiResponse.Err(RouteModes.IsRemoved(raw) ? RoutingSettings.RemovedRouteModeError(raw) : RoutingSettings.UnknownRouteModeError(raw), ApiStatus.BadRequest);
                    }
                }

                // Plan traffic-rules-app-groups: the flat app list became exitNodes.appGroups — ANY allowedApps key (a stale client's save)
                // is a 400 checked with transport/routeMode, before any slot is written, instead of landing nowhere.
                if (body.ContainsKey("allowedApps"))
                {
                    return ApiResponse.Err("allowedApps was replaced by exitNodes.appGroups", ApiStatus.BadRequest);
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
                // `rules`/`groups`/`appGroups` a present array replaces ([] = clear), absent/null keeps — so a pre-groups client's plain rules save cannot wipe groups,
                // and a domain-rules save without the app part keeps the app groups (plan traffic-rules-app-groups).
                var defPresent = false; string? defValue = null; List<ExitNodeRule>? rules = null; List<ExitGroupDto>? groupDtos = null; List<AppGroupDto?>? appGroupDtos = null;
                if (body.TryGetPropertyValue("exitNodes", out var en) && en is JsonObject eno) // absent or explicit-null → no change to the block at all
                {
                    if (eno.TryGetPropertyValue("default", out var dn)) { defPresent = true; defValue = dn?.GetValueKind() == JsonValueKind.String ? dn.GetValue<string>() : null; }
                    if (eno.TryGetPropertyValue("rules", out var rn) && rn is not null) // an element with no group key stays ungrouped, like a file rule without the key
                    {
                        rules = rn.Deserialize<List<ExitRuleDto>>(ApiJson.Options)?.Select(r => new ExitNodeRule(r.Id ?? "", r.Pattern ?? "", r.Gateway ?? "", r.Group)).ToList();
                    }

                    if (eno.TryGetPropertyValue("groups", out var gn) && gn is not null) // present array replaces ([] clears); absent/null keeps stored — the pre-groups client's save path
                    {
                        if (GroupFlagsError(gn, "exitNodes.groups") is { } gfErr) // plan traffic-rules-switches: a non-boolean `enabled` is a 400 before any write
                        {
                            return ApiResponse.Err(gfErr, ApiStatus.BadRequest);
                        }

                        groupDtos = gn.Deserialize<List<ExitGroupDto>>(ApiJson.Options)?.ToList();
                    }

                    if (eno.TryGetPropertyValue("appGroups", out var agn) && agn is not null) // plan traffic-rules-app-groups: present array replaces ([] clears); absent/null keeps stored
                    {
                        if (GroupFlagsError(agn, "exitNodes.appGroups") is { } agfErr)
                        {
                            return ApiResponse.Err(agfErr, ApiStatus.BadRequest);
                        }

                        appGroupDtos = agn.Deserialize<List<AppGroupDto?>>(ApiJson.Options);
                    }
                }

                // Plan macos-app-groups: the host's app-group capabilities ("this device", path ids) and its canonical app ids are checked
                // here, before the first slot below is written, so such a 400 writes nothing; the normalized ids are what MergeExitBlock
                // stores and validates (duplicates included).
                List<AppGroup>? appGroups = null;
                if (appGroupDtos is not null)
                {
                    if (HostAppGroups(appGroupDtos, app.Engine.Platform, out appGroups) is { } hostErr)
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

                // The exit block: it can fail validation too (group names/refs, regexes, app groups), and a 400 must never leave a partial save —
                // the app groups are validated inside the SAME merge (plan traffic-rules-app-groups), so a bad rule writes no app group either.
                // A host that can pick a node per app requires every app group to name a gateway (a node or this device).
                // Plan traffic-rules-switches: the group switches ride on the groups (absent = on) and the section switches on the same
                // merge, so a rejected block changes neither; a switches-only body goes through the section setters, which never fail.
                if (defPresent || rules is not null || groupDtos is not null || appGroupDtos is not null)
                {
                    if (app.Routing.MergeExitBlock(defPresent, defValue, rules, groupDtos?.Select(g => new ExitNodeGroup(g.Name ?? "", g.Gateway ?? "", g.Enabled)).ToList(),
                            appGroups, requireAppGateway: app.Engine.Platform.AppExitNodesUnsupported is null, appRulesEnabled, domainRulesEnabled) is { } err)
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

                // DNS egress (plan client-dns-modes): present sets, absent keeps — validated like the two blocks above (unknown mode / unresolvable provider = 400, nothing saved).
                string? dnsMode = null, dohProvider = null;
                if (body.TryGetPropertyValue("dnsMode", out var dm) && dm is not null)
                {
                    dnsMode = dm.GetValue<string>();
                }

                if (body.TryGetPropertyValue("dohProvider", out var dp) && dp is not null)
                {
                    dohProvider = dp.GetValue<string>();
                }

                if ((dnsMode is not null || dohProvider is not null)
                    && app.Routing.SetDns(dnsMode, dohProvider) is { } derr)
                {
                    return ApiResponse.Err(derr, ApiStatus.BadRequest);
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

                if (body.TryGetPropertyValue("exitRulesEnabled", out var ee) && ee is not null)
                {
                    app.Routing.SetExitRoutingEnabled(ee.GetValue<bool>()); // master switch — independent of the block above
                }

                if (routeMode is { } mode)
                {
                    app.Routing.SetRouteMode(mode); // plan route-mode-selector: validated above; no policy re-apply — the NEXT connect only (a live session keeps its mode)
                }
                else if (body.TryGetPropertyValue("fullTunnel", out var ft) && ft is not null)
                {
                    app.Routing.SetFullTunnel(ft.GetValue<bool>()); // plan mesh-only-mode alias, via the route-mode shim (false → mesh, true leaves mesh for full); ignored when routeMode is present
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
            // Plan traffic-rules-switches: the draft's switched-off groups (case-insensitive, like the store's refs) — their rules are
            // still validated below but never match; a group not listed, or listed without `enabled`, is on.
            var offGroups = new HashSet<string>((body.Groups ?? []).Where(g => g?.Enabled == false).Select(g => (g!.Name ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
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
                else if (!offGroups.Contains((rules[i]?.Group ?? "").Trim()))
                {
                    valid.Add((i, new ExitNodeRule("", pattern.Trim(), (rules[i]?.Gateway ?? "").Trim())));
                }
            }

            var domain = (body.Domain ?? "").Trim();
            if (domain.Length == 0)
            {
                return ApiResponse.Ok(new { errors, rulesOff });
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
            return ApiResponse.Ok(new { errors, match, rulesOff }); // rulesOff: the match is still computed — the UI marks it "not applied"
        })
        { ConsumesJson = true },
    ];

    /// <summary>The incoming <c>exitNodes.appGroups</c> checked against what THIS host can do and turned into the list
    /// <see cref="RoutingSettings.MergeExitBlock"/> stores (plan macos-app-groups): a group whose gateway is <c>local</c> on a host with
    /// <see cref="IClientPlatform.AppLocalUnsupported"/> is refused; an app id starting with <c>/</c> on a host without
    /// <see cref="IClientPlatform.AppPaths"/> is refused; every other (trimmed, non-empty) app id passes through
    /// <see cref="IClientPlatform.NormalizeAppId"/> and its canonical form is what <paramref name="groups"/> carries — so duplicate
    /// detection in the store runs on normalized ids. Names, gateways and the store's own rules (names, duplicates, node limit) are left
    /// to <c>MergeExitBlock</c>. Returns the first error (the PUT's 400 message, nothing written), or null.</summary>
    private static string? HostAppGroups(IReadOnlyList<AppGroupDto?> dtos, IClientPlatform platform, out List<AppGroup> groups)
    {
        groups = new List<AppGroup>(dtos.Count);
        var localUnsupported = platform.AppLocalUnsupported; // read once, like DesktopApp.GetState
        foreach (var dto in dtos)
        {
            var name = dto?.Name ?? "";
            var gateway = dto?.Gateway ?? "";
            if (localUnsupported is not null && gateway.Trim() == Gateway.Local)
            {
                return $"app group “{name.Trim()}”: this device is not available on {platform.Name} — {localUnsupported}";
            }

            var apps = new List<string>();
            foreach (var raw in dto?.Apps ?? [])
            {
                var id = (raw ?? "").Trim();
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

                apps.Add(normalized ?? id); // no canonical form offered: the id as given
            }

            groups.Add(new AppGroup(name, gateway, apps, dto?.Enabled)); // plan traffic-rules-switches: the switch is carried, absent = on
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

    /// <summary>Checks the <c>enabled</c> key of every element of a present group array (plan traffic-rules-switches) before it is
    /// bound: absent or null (= on) and booleans pass; any other type returns "<paramref name="path"/>[i].enabled must be true or
    /// false". Non-object elements are left to the binder and the store, as before.</summary>
    private static string? GroupFlagsError(JsonNode groups, string path)
    {
        if (groups is not JsonArray array)
        {
            return null;
        }

        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject group && OptionalFlag(group, "enabled", out _) is not null)
            {
                return $"{path}[{i}].enabled must be true or false";
            }
        }

        return null;
    }
}
