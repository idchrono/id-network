using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Web;

/// <summary>The routing area of the web API: local-subnet LAN bypass + the machine-wide DNS egress choice (plan
/// client-dns-modes) + per-domain exit-node rules (plan exit-node-domain-rules). Purely machine-local settings — they
/// have no server-side meaning, so (unlike profiles) they are never imported and live in their own store file
/// (<see cref="RoutingSettings"/>), hot-reloaded into the live session (the DNS choice excepted: it applies at connect).</summary>
internal static class RoutingEndpoints
{
    private sealed record ExitRuleDto(string? Id, string? Pattern, string? Gateway, string? Group);

    /// <summary>A named rule group (plan exit-node-rule-groups): one label + ONE gateway for every member pattern.</summary>
    private sealed record ExitGroupDto(string? Name, string? Gateway);

    /// <summary>The dry-run body of <c>POST /api/routing/check</c>: an unsaved working set of rules, an optional default
    /// gateway and an optional test domain. Nothing in it is persisted.</summary>
    private sealed record CheckDto(List<ExitRuleDto?>? Rules, string? Default, string? Domain);

    /// <summary>The PUT body's slots are all "present sets, absent keeps" — but for the exit block that tri-state is PER KEY: its
    /// <c>default</c>/rules/<c>groups</c> keys each keep their stored value when absent (a client that predates rule-groups must not wipe
    /// groups on a plain rules save), and replace/clear it when present. Key PRESENCE only survives in the raw JSON tree — POCO binding
    /// collapses an absent key and an explicit null alike — so the body is parsed as one here rather than into a DTO.</summary>

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/routing", (HttpContext ctx) => ApiResults.Authorized(ctx, o.Token) ? ApiResults.Ok(ctx, new
        {
            localSubnets = o.App.Routing.LocalSubnets,
            advertisedSubnets = o.App.Routing.AdvertisedSubnets, // plan exit-node-lan-access: the LAN CIDRs this device advertises through its exit node (advertised only while the exit role is active)
            exitRulesEnabled = o.App.Routing.ExitRoutingEnabled, // master switch; a pre-toggle file reads as true
            observeDns = o.App.Routing.ObserveDns, // capture flag; a pre-feature file reads as false (observation follows rule presence)
            fullTunnel = o.App.Routing.FullTunnel, // plan mesh-only-mode: the connect-mode choice — a pre-feature file reads as true (full tunnel, exactly as before)
            transport = RoutingSettings.TransportName(o.App.Routing.Transport), // plan tcp-data-transport: "udp" | "tcp" for the next connect — a pre-feature file reads as udp
            dnsMode = o.App.Routing.DnsMode.ToWire(), // plan client-dns-modes: machine-wide DNS egress (direct-doh | tunnel-doh | gateway | system) — a pre-move file reads as direct-doh
            dohProvider = o.App.Routing.DohProvider,  // preset name or https URL — a pre-move file reads as cloudflare
            exitNodes = new
            {
                @default = o.App.Routing.DefaultExitNodeId, // 'default' is a C# keyword — the serialized key stays plain
                groups = o.App.Routing.ExitGroups.Select(g => new { name = g.Name, gateway = g.Gateway }), // plan exit-node-rule-groups; [] when none
                rules = o.App.Routing.ExitRules.Select(r => new { r.Id, pattern = r.Pattern, gateway = r.Gateway, group = r.Group }),
            },
        }) : ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized));

        app.MapPut("/api/routing", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            JsonObject body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(ApiResults.Json) ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); } // garbage JSON / wrong types — same 400 contract as every other endpoint

            try
            {
                // Data-plane transport (plan tcp-data-transport): validated before ANY slot is written — an unknown value is a 400 that saves nothing.
                string? transport = null;
                if (body.TryGetPropertyValue("transport", out var tr) && tr is not null)
                {
                    transport = tr.GetValue<string>();
                    if (RoutingSettings.ParseTransport(transport) is null)
                    {
                        return ApiResults.Err(ctx, $"unknown transport '{transport.Trim()}' — use udp or tcp", StatusCodes.Status400BadRequest);
                    }
                }

                // The exit block: per-key tri-state. `default` present-string sets it, present-null/"" clears it, ABSENT keeps the stored pick;
                // `rules`/`groups` a present array replaces ([] = clear), absent/null keeps — so a pre-groups client's plain rules save cannot wipe groups.
                var defPresent = false; string? defValue = null; List<ExitNodeRule>? rules = null; List<ExitGroupDto>? groupDtos = null;
                if (body.TryGetPropertyValue("exitNodes", out var en) && en is JsonObject eno) // absent or explicit-null → no change to the block at all
                {
                    if (eno.TryGetPropertyValue("default", out var dn)) { defPresent = true; defValue = dn?.GetValueKind() == JsonValueKind.String ? dn.GetValue<string>() : null; }
                    if (eno.TryGetPropertyValue("rules", out var rn) && rn is not null) // an element with no group key stays ungrouped, like a file rule without the key
                    {
                        rules = rn.Deserialize<List<ExitRuleDto>>(ApiResults.Json)?.Select(r => new ExitNodeRule(r.Id ?? "", r.Pattern ?? "", r.Gateway ?? "", r.Group)).ToList();
                    }

                    if (eno.TryGetPropertyValue("groups", out var gn) && gn is not null) // present array replaces ([] clears); absent/null keeps stored — the pre-groups client's save path
                    {
                        groupDtos = gn.Deserialize<List<ExitGroupDto>>(ApiResults.Json)?.ToList();
                    }
                }

                // Advertised LAN subnets (plan exit-node-lan-access): a present array replaces ([] clears), absent/null keeps. It can FAIL validation like the exit block below, so it lands first — a 400 must never leave a partial save.
                if (body.TryGetPropertyValue("advertisedSubnets", out var asn) && asn is not null)
                {
                    if (o.App.Routing.SetAdvertisedSubnets(asn.Deserialize<List<string>>(ApiResults.Json)) is { } aerr)
                    {
                        return ApiResults.Err(ctx, aerr, StatusCodes.Status400BadRequest);
                    }
                }

                // The exit block: it can fail validation too (group names/refs, regexes), and a 400 must never leave a partial save.
                if (defPresent || rules is not null || groupDtos is not null)
                {
                    if (o.App.Routing.MergeExitBlock(defPresent, defValue, rules, groupDtos?.Select(g => new ExitNodeGroup(g.Name ?? "", g.Gateway ?? "")).ToList()) is { } err)
                    {
                        return ApiResults.Err(ctx, err, StatusCodes.Status400BadRequest);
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
                    && o.App.Routing.SetDns(dnsMode, dohProvider) is { } derr)
                {
                    return ApiResults.Err(ctx, derr, StatusCodes.Status400BadRequest);
                }

                // The other four slots: present sets, absent keeps — plain value semantics.
                if (body.TryGetPropertyValue("localSubnets", out var ls) && ls is not null)
                {
                    o.App.Routing.SetLocalSubnets(ls.Deserialize<List<string>>(ApiResults.Json) ?? []);
                }

                if (body.TryGetPropertyValue("observeDns", out var od) && od is not null)
                {
                    o.App.Routing.SetObserveDns(od.GetValue<bool>()); // capture flag — independent of everything else; a live session re-applies its DNS plumbing on the policy swap it causes
                }

                if (body.TryGetPropertyValue("exitRulesEnabled", out var ee) && ee is not null)
                {
                    o.App.Routing.SetExitRoutingEnabled(ee.GetValue<bool>()); // master switch — independent of the block above
                }

                if (body.TryGetPropertyValue("fullTunnel", out var ft) && ft is not null)
                {
                    o.App.Routing.SetFullTunnel(ft.GetValue<bool>()); // plan mesh-only-mode: no policy re-apply — the value shapes the NEXT connect only (a live session keeps its mode)
                }

                if (transport is not null)
                {
                    o.App.Routing.SetTransport(transport); // plan tcp-data-transport: validated above; no policy re-apply — the NEXT connect only (a live session keeps its transport)
                }
            }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); }

            return ApiResults.Ok(ctx, new { ok = true });
        });

        // Dry-run check for the rules editor: per-index pattern errors (the SAME validation the save path runs) plus, when a
        // test domain is given, which rule would win it and the resulting gateway candidates. Nothing is persisted.
        app.MapPost("/api/routing/check", async (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            CheckDto body;
            try { body = await ctx.Request.ReadFromJsonAsync<CheckDto>(ApiResults.Json) ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResults.Err(ctx, e.Message, StatusCodes.Status400BadRequest); } // garbage JSON / wrong types — same 400 contract as every other endpoint

            var rules = body.Rules ?? [];
            var errors = new List<object>();
            var valid = new List<(int Index, ExitNodeRule Rule)>(); // the rules WITHOUT errors, keeping their request index for reporting
            for (var i = 0; i < rules.Count; i++)
            {
                var pattern = rules[i]?.Pattern ?? "";
                if (RoutingSettings.ValidatePattern(pattern) is { } err)
                {
                    errors.Add(new { index = i, message = err });
                }
                else
                {
                    valid.Add((i, new ExitNodeRule("", pattern.Trim(), (rules[i]?.Gateway ?? "").Trim())));
                }
            }

            var domain = (body.Domain ?? "").Trim();
            if (domain.Length == 0)
            {
                return ApiResults.Ok(ctx, new { errors });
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
            return ApiResults.Ok(ctx, new { errors, match });
        });
    }
}
