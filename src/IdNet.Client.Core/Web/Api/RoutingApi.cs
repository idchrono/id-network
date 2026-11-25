using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral routing area of the web API (plan android-web-ui-parity task 03): the machine-wide DNS
/// egress choice (plan client-dns-modes) + the ONE ordered routing table (plan one-routing-table #283), moved verbatim
/// out of <c>RoutingEndpoints</c>' lambdas — validation order and wording are part of the contract. Purely
/// machine-local settings — they have no server-side meaning, so (unlike profiles) they are never imported and live in
/// their own store file (<see cref="RoutingSettings"/>), hot-reloaded into the live session (the DNS choice excepted:
/// it applies at connect). The retired slots — <c>localSubnets</c>, <c>exitNodes</c>, <c>internetFilter</c> and the two
/// section switches — 400 BY NAME naming their replacement (the <c>dohProvider is retired</c> precedent).</summary>
internal static class RoutingApi
{
    /// <summary>One table row as the web UI sends/receives it (plan one-routing-table #283). <c>kind</c> is
    /// <c>app|domain|ip</c>, <c>action</c> is <c>gateway|local|block</c>; only a <c>gateway</c> row carries
    /// <c>nodeId</c>. On PUT <c>id</c> is optional (the store mints one) and <c>enabled</c> absent means on.</summary>
    private sealed record RuleDto(string? Id, string? Kind, string? Match, string? Action, string? NodeId, bool? Enabled);

    /// <summary>The dry-run body of <c>POST /api/routing/check</c> (plan one-routing-table #283): an unsaved working
    /// set of rows + default and the query to ask them (<c>app</c> / <c>domain</c> / <c>ip</c> — any one, they
    /// compose). Nothing in it is persisted.</summary>
    private sealed record CheckDto(List<RuleDto?>? Rules, string? Default, string? App, string? Domain, string? Ip);

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/routing", (_, app) => GetRoutingState(app)),

        new("PUT", "/api/routing", async (req, app) =>
        {
            JsonObject body;
            try { body = await req.BindAsync<JsonObject>() ?? throw new JsonException("body is required"); }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); } // garbage JSON / wrong types — same 400 contract as every other endpoint

            try
            {
                // The retired slots 400 BY NAME naming the replacement (the dohProvider precedent, plan
                // one-routing-table #283): the store drops the keys from files written by older builds, so an old SPA
                // or script must learn the replacement, not silently lose its write.
                if (body.ContainsKey("localSubnets")) { return ApiResponse.Err("localSubnets is retired — an “ip → local” row in the rules table is the LAN bypass now", ApiStatus.BadRequest); }
                if (body.ContainsKey("exitNodes")) { return ApiResponse.Err("exitNodes is retired — the rules table (rows + default) is the routing policy now", ApiStatus.BadRequest); }
                if (body.ContainsKey("internetFilter")) { return ApiResponse.Err("internetFilter is retired — a “block” row in the rules table is the refusal now", ApiStatus.BadRequest); }
                if (body.ContainsKey("appRulesEnabled") || body.ContainsKey("domainRulesEnabled")) { return ApiResponse.Err("the section switches are retired — each rules row carries its own enabled flag", ApiStatus.BadRequest); }
                if (body.ContainsKey("groups")) { return ApiResponse.Err("groups are retired — rows are ordered and name their gateway directly", ApiStatus.BadRequest); }
                if (body.ContainsKey("appGroups")) { return ApiResponse.Err("appGroups is retired — an “app” row in the rules table is the app assignment now", ApiStatus.BadRequest); }

                // Data-plane transport (plan tcp-data-transport): validated before ANY slot is written — an unknown value is a 400 that saves nothing.
                string? transport = null;
                if (body.TryGetPropertyValue("transport", out var tr) && tr is not null)
                {
                    if (tr.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err("transport must be \"udp\" or \"tcp\" (or null)", ApiStatus.BadRequest); }

                    transport = tr.GetValue<string>();
                    if (RoutingSettings.ParseTransport(transport) is null)
                    {
                        return ApiResponse.Err($"unknown transport '{transport?.Trim()}' — use udp or tcp", ApiStatus.BadRequest);
                    }
                }

                // LAN direct path (plan lan-direct #178): validated like transport — checked before ANY slot is written, applies at connect only.
                string? direct = null;
                if (body.TryGetPropertyValue("direct", out var dr) && dr is not null)
                {
                    if (dr.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err("direct must be \"lan\" or \"off\" (or null)", ApiStatus.BadRequest); }

                    direct = dr.GetValue<string>();
                    if ((direct ?? "").Trim().ToLowerInvariant() is not ("lan" or "off"))
                    {
                        return ApiResponse.Err($"unknown direct '{direct?.Trim()}' — use lan or off", ApiStatus.BadRequest);
                    }
                }

                // DNS egress (plan client-dns-modes / dns-doh-failover-cache / dns-forwarding #135): validated like
                // transport — every DNS write checks BOTH values and writes nothing on a bad one.
                string? dnsMode = null;
                IReadOnlyList<string>? dnsProviders = null;
                if (body.TryGetPropertyValue("dnsMode", out var dm) && dm is not null)
                {
                    if (dm.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err("dnsMode must be \"dns-forwarding\" or \"system\" (or null)", ApiStatus.BadRequest); }

                    dnsMode = dm.GetValue<string>();
                    if (ClientDnsModes.TryParse(dnsMode) is null)
                    {
                        return ApiResponse.Err($"unknown DNS mode '{dnsMode?.Trim()}' — use dns-forwarding or system", ApiStatus.BadRequest);
                    }
                }

                // The retired singular key answers BY NAME too — scripts pinned to the old chain API must learn the new name, not silently no-op.
                if (body.ContainsKey("dohProvider")) { return ApiResponse.Err("dohProvider is retired — send dnsProviders instead (a one-element chain resets it to one provider)", ApiStatus.BadRequest); }
                if (body.ContainsKey("dohProviders")) { return ApiResponse.Err("dohProviders is retired — send dnsProviders (the chain kept its meaning, only the name moved)", ApiStatus.BadRequest); }

                if (body.TryGetPropertyValue("dnsProviders", out var dpl) && dpl is not null)
                {
                    var list = new List<string>();
                    if (dpl is not JsonArray arr) { return ApiResponse.Err("dnsProviders must be an array of preset names or http(s) URLs", ApiStatus.BadRequest); }

                    foreach (var item in arr)
                    {
                        if (item is null || item.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"dnsProviders entry “{item?.ToJsonString() ?? "null"}” must be a string", ApiStatus.BadRequest); }

                        var raw = item.GetValue<string>();
                        var entry = raw.Trim();
                        if (!IdNet.Core.Dns.DnsForwarderGrammar.TryParseEntry(entry, out _, out _))
                        {
                            return ApiResponse.Err($"dnsProviders entry “{raw}”: {IdNet.Core.Dns.DnsForwarderGrammar.Error(entry)}", ApiStatus.BadRequest);
                        }

                        list.Add(entry);
                    }

                    dnsProviders = list;
                }

                // The observe-only capture flag (plan exit-node-domain-capture): a plain bool, written before the
                // table so a table-shaped 400 never leaves the flag half-set.
                bool? observe = null;
                if (body.TryGetPropertyValue("observeDns", out var ob) && ob is not null)
                {
                    if (ob.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) { return ApiResponse.Err("observeDns must be true or false", ApiStatus.BadRequest); }

                    observe = ob.GetValue<bool>();
                }

                // The one table (plan one-routing-table #283): `rules` present → wholesale replace, absent → keep;
                // `default` follows the same tri-state (present sets — null/"" clears to auto; absent keeps). Row
                // app ids get the platform's normalizing before the store validates; the platform-only refusals
                // (app→block where flows cannot carry apps, app→local where the OS cannot reflect it) ride the same
                // platform surfaces the old Apps card checked (FilterDomainsUnsupported's pattern — the store cannot
                // know the platform, the API does).
                List<RoutingSettings.RuleRecord>? rules = null;
                if (body.TryGetPropertyValue("rules", out var rulesNode) && rulesNode is not null)
                {
                    if (rulesNode is not JsonArray rulesArr) { return ApiResponse.Err("rules must be an array of {id?, kind, match, action, nodeId?} rows", ApiStatus.BadRequest); }

                    // The block gate (plan refuse-app-block-on-linux #285): hosts whose data path cannot refuse a flow BY app identity —
                    // Linux's cgroup-v2 kernel split above all — answer a 400 instead of storing an unenforceable row (the AppBlockUnsupported
                    // surface; Windows/test fakes ride its mirror of the no-flow-identity gate, Linux names the kernel split, Android stays null).
                    var appBlockUnsupported = app.Engine.Platform.AppBlockUnsupported;
                    var drafts = new List<RoutingSettings.RuleRecord>(rulesArr.Count);
                    for (var i = 0; i < rulesArr.Count; i++)
                    {
                        if (rulesArr[i] is not JsonObject rowObj) { return ApiResponse.Err($"rule #{i + 1}: expected an object of id, kind, match and action", ApiStatus.BadRequest); }

                        if (rowObj.TryGetPropertyValue("kind", out var kindNode) && kindNode is not null && kindNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"rule #{i + 1}: kind must be the string \"app\", \"domain\" or \"ip\"", ApiStatus.BadRequest); }
                        if (rowObj.TryGetPropertyValue("action", out var actNode) && actNode is not null && actNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"rule #{i + 1}: action must be the string \"gateway\", \"local\" or \"block\"", ApiStatus.BadRequest); }
                        if (rowObj.TryGetPropertyValue("match", out var matchNode) && matchNode is not null && matchNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"rule #{i + 1}: match must be a string", ApiStatus.BadRequest); }
                        if (rowObj.TryGetPropertyValue("nodeId", out var nodeNode) && nodeNode is not null && nodeNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"rule #{i + 1}: nodeId must be a string or null", ApiStatus.BadRequest); }
                        if (rowObj.TryGetPropertyValue("id", out var idNode) && idNode is not null && idNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err($"rule #{i + 1}: id must be a string or null", ApiStatus.BadRequest); }
                        if (rowObj.TryGetPropertyValue("enabled", out var enNode) && enNode is not null && enNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) { return ApiResponse.Err($"rule #{i + 1}: enabled must be true or false", ApiStatus.BadRequest); }

                        var kind = (kindNode?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                        var action = (actNode?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                        var nodeId = (nodeNode?.GetValue<string>() ?? "").Trim();
                        var match = (matchNode?.GetValue<string>() ?? "").Trim();

                        if (kind == "app")
                        {
                            if (action == "block" && appBlockUnsupported is not null)
                            {
                                return ApiResponse.Err($"rule #{i + 1}: {appBlockUnsupported}", ApiStatus.BadRequest); // plan refuse-app-block-on-linux #285: the dedicated block gate — an unenforceable row is refused at save, not silently stored
                            }

                            if (action == "local" && app.Engine.Platform.AppLocalUnsupported is { Length: > 0 } localUnsupported)
                            {
                                return ApiResponse.Err($"rule #{i + 1}: “this device” is not available on {app.Engine.Platform.Name} for app rules — {localUnsupported}", ApiStatus.BadRequest); // the exact HostApps wording (plan traffic-rules-app-groups), kept by one-routing-table #283
                            }

                            if (match.StartsWith('/') && !app.Engine.Platform.AppPaths)
                            {
                                return ApiResponse.Err($"rule #{i + 1}: app “{match}”: paths are not supported on this platform", ApiStatus.BadRequest);
                            }

                            var (normalized, normErr) = app.Engine.Platform.NormalizeAppId(match);
                            if (normErr is not null)
                            {
                                return ApiResponse.Err($"rule #{i + 1}: {normErr}", ApiStatus.BadRequest);
                            }

                            match = normalized ?? match; // no canonical form offered: the id as given
                        }

                        var enabled = enNode is JsonValue ev ? ev.GetValue<bool>() : default(bool?);
                        drafts.Add(new RoutingSettings.RuleRecord((idNode?.GetValue<string>() ?? "").Trim(), kind, match, action, nodeId.Length > 0 ? nodeId : null, enabled == false ? (bool?)false : null));
                    }

                    rules = drafts;
                }

                var setDefault = body.ContainsKey("default");
                string? defaultRaw = null;
                if (setDefault)
                {
                    var defNode = body["default"];
                    if (defNode is not null && defNode.GetValueKind() != JsonValueKind.String) { return ApiResponse.Err("default must be a gateway (node id), \"local\", \"block\", \"auto\" or null", ApiStatus.BadRequest); }

                    defaultRaw = defNode?.GetValue<string>();
                }

                // ---- every slot validated; now persist them ----
                // Each store setter re-validates its own slot and the slots land in this order — transport, direct, DNS,
                // observation first, the ONE table (rows + default) LAST as one all-or-nothing merge. A later slot can
                // still be refused after earlier ones wrote: every slot written by then is already valid stored state.
                if (transport is not null) { app.Routing.SetTransport(transport); }

                if (direct is not null) { app.Routing.SetDirect(direct); }

                if (dnsMode is not null || dnsProviders is not null)
                {
                    if (app.Routing.SetDns(dnsMode, dnsProviders) is { } dnsErr) { return ApiResponse.Err(dnsErr, ApiStatus.BadRequest); }
                }

                if (observe is { } on) { app.Routing.SetObserveDns(on); }

                if (rules is not null || setDefault)
                {
                    // One call under the store lock validates the MERGED table (row matrix + ordering law + the
                    // block-needs-the-tunnel-default rule) and persists/compiles it — the packet path sees the new
                    // table the moment this returns.
                    if (app.Routing.MergeRules(rules, setDefault, defaultRaw) is { } err) { return ApiResponse.Err(err, ApiStatus.BadRequest); }
                }
            }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); }

            return await GetRoutingState(app);
        })
        { ConsumesJson = true },

        new("POST", "/api/routing/check", async (req, app) =>
        {
            CheckDto? body;
            try { body = req.Bind<CheckDto>(); }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); } // garbage JSON — same 400 contract as every other endpoint

            if (body is null) { return ApiResponse.Err("body is required", ApiStatus.BadRequest); }

            // The table's dry run (plan one-routing-table #283): rows validated with the store's own rules (index
            // named, nothing persisted), then the compiled answer for the asked query — including the Default
            // fall-through. Replaces both old check halves (exit-rule candidates + the filter verdict) with one
            // ordered-table answer: { errors:[{index,message}], match:{rowIndex,action,nodeId} }.
            var drafts = (body.Rules ?? []).Select((r, i) => (Index: i, r)).Where(x => x.r is not null).Select(x => (Index: x.Index, Row: x.r!)).ToList();
            var errors = new JsonArray();
            var appBlockUnsupported = app.Engine.Platform.AppBlockUnsupported; // plan refuse-app-block-on-linux #285: the dry run answers the save's block refusal too — the editor never shows a draft as saveable that the PUT would 400
            for (var i = 0; i < drafts.Count; i++)
            {
                if (ValidateDraftRow(drafts[i].Row!, i) is { } rowErr)
                {
                    errors.Add(new JsonObject { ["index"] = drafts[i].Index, ["message"] = rowErr });
                }

                if (appBlockUnsupported is not null
                    && (drafts[i].Row.Kind ?? "").Trim().ToLowerInvariant() == "app"
                    && (drafts[i].Row.Action ?? "").Trim().ToLowerInvariant() == "block")
                {
                    errors.Add(new JsonObject { ["index"] = drafts[i].Index, ["message"] = appBlockUnsupported });
                }
            }

            // The stateful laws of the table, answered against the DRAFT itself so the editor sees them live:
            // unique ids, one row per app, local rows leading the flow rows, no block row under a local default (plan #283).
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < drafts.Count; i++)
            {
                var id = (drafts[i].Row.Id ?? "").Trim();
                if (id.Length > 0 && !seenIds.Add(id))
                {
                    errors.Add(new JsonObject { ["index"] = drafts[i].Index, ["message"] = $"the id “{id}” is already used — ids must be unique" });
                }
            }

            var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the save's law, mirrored so a draft error is never the save's surprise
            for (var i = 0; i < drafts.Count; i++)
            {
                var row = drafts[i].Row;
                if ((row.Kind ?? "").Trim().ToLowerInvariant() != "app")
                {
                    continue;
                }

                var appMatch = (row.Match ?? "").Trim();
                if (appMatch.Length > 0 && !seenApps.Add(appMatch))
                {
                    errors.Add(new JsonObject { ["index"] = drafts[i].Index, ["message"] = $"app “{appMatch}” is already assigned — one row per app" });
                }
            }

            var draftRows = drafts.Select(d => (d.Row, d.Index, Enabled: d.Row.Enabled != false,
                Kind: RoutingSettings.ParseKind((d.Row.Kind ?? "").Trim().ToLowerInvariant()),
                Action: RoutingSettings.ParseAction((d.Row.Action ?? "").Trim().ToLowerInvariant()))).ToList();
            var firstFlow = draftRows.Where(x => x.Enabled && x.Kind is not null && x.Action is not null && x.Action != RouteActionKind.Local)
                .Select(x => (int?)x.Index).FirstOrDefault();
            foreach (var x in draftRows.Where(y => y.Enabled && y.Action == RouteActionKind.Local && firstFlow is not null && y.Index > firstFlow))
            {
                errors.Add(new JsonObject { ["index"] = x.Index, ["message"] = "a “local” row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win" });
            }

            // The draft default in the form a save stores it (#317): "LOCAL" IS the local default, never a gateway named "LOCAL" —
            // so the errors below and the verdict further down answer exactly what the PUT would keep.
            var draftDefault = RoutingSettings.CanonicalGatewayWord(body.Default);
            if (draftDefault == Gateway.Local)
            {
                foreach (var x in draftRows.Where(y => y.Enabled && y.Action == RouteActionKind.Block))
                {
                    errors.Add(new JsonObject { ["index"] = x.Index, ["message"] = RoutingSettings.BlockNeedsTunnel });
                }
            }

            var hasProbe = (body.App ?? "").Trim().Length > 0 || (body.Domain ?? "").Trim().Length > 0 || (body.Ip ?? "").Trim().Length > 0;
            JsonObject? match = null;
            IPAddress? probeIp = null;
            var probeOk = true;
            var ipText = (body.Ip ?? "").Trim();
            if (ipText.Length > 0 && !IPAddress.TryParse(ipText, out probeIp))
            {
                errors.Add(new JsonObject { ["index"] = -1, ["message"] = $"'{ipText}' is not an IP address" });
                probeOk = false;
            }

            if (probeOk && hasProbe)
            {
                try
                {
                    // The verdict rides the VALID rows even while the editor still shows errors — an invalid row is
                    // skipped, exactly as it never matches on a saved table (the old exit-rule dry run answered the
                    // same way: errors never hid the match).
                    var valid = drafts.Where(d => ValidateDraftRow(d.Row, d.Index) is null).ToList();
                    // A draft row's node id in the form a save stores it (#317): an all-hex id folds to lowercase (the
                    // store's hex fold, reached through CanonicalGatewayWord — identical to it on all-hex input); any
                    // other id stays trimmed as sent, exactly as the save keeps it.
                    var rows = valid.Select(d => new RouteRule((d.Row.Id ?? "").Trim().Length > 0 ? d.Row.Id!.Trim() : $"draft-{d.Index}", d.Row.Enabled != false,
                        RoutingSettings.ParseKind((d.Row.Kind ?? "").Trim().ToLowerInvariant())!.Value,
                        (d.Row.Match ?? "").Trim(),
                        RoutingSettings.ParseAction((d.Row.Action ?? "").Trim().ToLowerInvariant())!.Value,
                        (d.Row.NodeId ?? "").Trim() is { Length: > 0 } n ? (n.All(char.IsAsciiHexDigit) ? RoutingSettings.CanonicalGatewayWord(n) : n) : null)).ToList();
                    var policy = new RoutePolicy(rows, draftDefault);
                    var q = new RouteQuery
                    {
                        Destination = probeIp,
                        App = (body.App ?? "").Trim().Length > 0 ? body.App!.Trim() : null,
                        Domains = (body.Domain ?? "").Trim().Length > 0 ? [body.Domain!.Trim()] : null,
                    };
                    var d = policy.Effective(q);
                    match = new JsonObject
                    {
                        ["rowIndex"] = d.RowIndex is { } ri ? valid[ri].Index : (int?)null, // the ROW index in the draft as sent — skipped invalid rows never shift it
                        ["action"] = d.Kind switch
                        {
                            RouteActionKind.Gateway => "gateway",
                            RouteActionKind.Local => "local",
                            RouteActionKind.Block => "block",
                            _ => "auto",
                        },
                        ["nodeId"] = d.NodeId,
                    };
                }
                catch (ArgumentException e)
                {
                    errors.Add(new JsonObject { ["index"] = -1, ["message"] = e.Message });
                }
            }

            var verdict = new JsonObject { ["errors"] = errors };
            if (match is not null) { verdict["match"] = match; } // no probe → no key (the editor reads the absence)

            return ApiResponse.Ok(verdict);
        })
        { ConsumesJson = true },
    ];

    /// <summary>The response both GET and a successful PUT answer with (the original shape): the one table in FILE
    /// order, the default key present only when set ("auto" is the absence), the capture flag, the transport, the DNS
    /// egress and this machine's CURRENT system DNS servers (plan system-dns #167; [] when detection cannot answer).</summary>
    private static Task<ApiResponse> GetRoutingState(DesktopApp app)
    {
        var state = new JsonObject
        {
            ["rules"] = new JsonArray([.. app.Routing.Rules.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id,
                ["kind"] = r.Kind,
                ["match"] = r.Match,
                ["action"] = r.Action,
                ["nodeId"] = r.NodeId,
                ["enabled"] = r.IsEnabled,
            })]),
        };
        if (app.Routing.Default is { } def) { state["default"] = def; } // "auto" is the ABSENCE of the key — a null member would emit a literal null
        state["appBlockReason"] = app.Engine.Platform.AppBlockUnsupported; // plan refuse-app-block-on-linux #285: why an app→block row is refused HERE (null = accepted) — the SPA disables the action with this hint, the appExitNodesReason pattern on the table's own surface
        state["observeDns"] = app.Routing.ObserveDns; // capture flag; a pre-feature file reads as false (observation follows domain-row presence)
        state["transport"] = RoutingSettings.TransportName(app.Routing.Transport); // plan tcp-data-transport: "udp" | "tcp" for the next connect — a pre-feature file reads as udp
        state["dnsMode"] = app.Routing.DnsMode.ToWire(); // plan dns-two-mode-unification: machine-wide DNS egress (dns-forwarding | system) — a pre-move file reads as system (default)
        state["dnsProviders"] = new JsonArray([.. app.Routing.DnsProviders.Select(static p => (JsonNode)JsonValue.Create(p)!)]); // ordered forwarder chain (plan dns-doh-failover-cache, renamed by dns-forwarding #135) — never-configured reads as cloudflare, google, adguard
        state["systemDns"] = new JsonArray([.. app.Engine.Platform.DetectSystemDns().Select(s => (JsonNode)new JsonObject { ["address"] = s.Address, ["source"] = s.Source })]); // plan system-dns #167: this machine's CURRENT DNS servers as the platform detects them (the `system` alias expands to exactly these at connect); [] when detection cannot answer
        return Task.FromResult(ApiResponse.Ok(state));
    }

    /// <summary>One draft row's shape check for the dry run (plan one-routing-table #283): kind and action parse, the
    /// matcher matrix holds, matchers are non-empty and compile — the store's own rules, this row at a time, so the
    /// editor gets every problem the save would reject (the ordering law too — it is stateless per row against the
    /// draft's own order). Returns null when clean, else the message.</summary>
    private static string? ValidateDraftRow(RuleDto r, int index)
    {
        var kind = RoutingSettings.ParseKind((r.Kind ?? "").Trim().ToLowerInvariant());
        var action = RoutingSettings.ParseAction((r.Action ?? "").Trim().ToLowerInvariant());
        if (kind is null)
        {
            return "kind must be app, domain or ip";
        }

        if (action is null)
        {
            return "action must be gateway, local or block";
        }

        var match = (r.Match ?? "").Trim();
        if (match.Length == 0)
        {
            return "the match must not be empty";
        }

        var nodeId = (r.NodeId ?? "").Trim();
        switch (action, kind)
        {
            case (RouteActionKind.Gateway, RouteMatchKind.Ip):
                return "an ip row cannot send traffic to a gateway — ip rows go local or block";
            case (RouteActionKind.Gateway, _) when nodeId.Length == 0:
                return "a gateway row must name a node id";
            case (RouteActionKind.Local or RouteActionKind.Block, _) when nodeId.Length > 0:
                return "only a gateway row carries a node id";
        }

        switch (kind)
        {
            case RouteMatchKind.Domain:
                return RoutingSettings.ValidatePattern(match);
            case RouteMatchKind.Ip:
                return Ipv4Cidr.TryParse(match, out _) ? null : $"'{match}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'";
            default:
                return null;
        }
    }
}
