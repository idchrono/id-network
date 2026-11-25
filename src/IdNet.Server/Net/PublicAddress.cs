using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace IdNet.Server.Net;

/// <summary>The server's best-known WAN (public) IPv4 address, stamped into generated client configs and join links
/// (plan auto-server-address) — the operator should not have to know or type the server's public address.
/// Two sources, by priority:
/// 1. <c>pin</c> — the IDNET_PUBLIC_IP / settings.json <c>publicIpPin</c> value (spec #236: the flag is gone, the Web UI edits
///    the pin live through <see cref="SetPin"/>); always wins while pinned (the escape hatch for tunneled egress, multiple
///    egress IPs, CGNAT and hosts without egress internet, where auto-detection cannot work).
/// 2. <c>http</c> — an IP-echo probe (ifconfig.me, then api.ipify.org) at startup and on a refresh loop; works
///    anywhere with egress internet, including Docker.
/// Client traffic is never a source (#315): a client datagram's source is the client's address, not the server's.
/// When neither yields a value, <see cref="Current"/> is null, <see cref="Source"/> is <c>none</c> and the web layer
/// falls back to the request's Host header (the pre-feature behavior) with a visible warning in the UI; the first
/// refresh pass that ends that way logs one startup Warn (<see cref="StartRefreshLoop"/>).</summary>
/// <summary>The read-only view of the server's WAN address that consumers (the web layer) depend on — best-known
/// host + its source, with a change notification. Implemented by <see cref="PublicAddress"/>; tests and callers
/// program against this seam instead of the detector's concrete type.</summary>
public interface IServerAddress
{
    /// <summary>Best-known WAN host, or null (the caller then falls back to its own default).</summary>
    string? Current { get; }

    /// <summary>Where <see cref="Current"/> came from: "pin" | "http" | "none".</summary>
    string Source { get; }

    /// <summary>Raised whenever <see cref="Current"/> actually changes (re-asserting the same value never fires).</summary>
    event Action Changed;
}

public sealed class PublicAddress : IServerAddress
{
    private static readonly string[] EchoUrls = ["https://ifconfig.me/ip", "https://api.ipify.org"];

    private readonly object _gate = new();
    private readonly HttpClient _http;
    private readonly TimeSpan _refreshEvery;
    private readonly Action<string>? _diag;
    private string? _host;
    private string _source = "none";

    private PublicAddress(HttpClient http, TimeSpan refreshEvery, Action<string>? diag)
    {
        _http = http;
        _refreshEvery = refreshEvery;
        _diag = diag;
    }

    private static readonly TimeSpan DefaultRefreshEvery = TimeSpan.FromMinutes(10);

    /// <summary>Creates the detector. <paramref name="pinned"/> (--public-ip / IDNET_PUBLIC_IP) must be a parseable
    /// IPv4 when present — it may be a CGNAT/LAN address on purpose, that is the point of the pin — and always wins
    /// over every other source. <paramref name="http"/> is injectable for tests (a default ~5 s timeout client is
    /// built when absent); <paramref name="refreshEvery"/> is the probe period (null = 10 min, injectable for
    /// tests).</summary>
    public static PublicAddress Create(string? pinned, HttpClient? http = null, TimeSpan? refreshEvery = null, Action<string>? diag = null)
    {
        refreshEvery ??= DefaultRefreshEvery;
        if (refreshEvery <= TimeSpan.Zero)
        {
            throw new ArgumentException("refreshEvery must be positive");
        }

        var det = new PublicAddress(http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, refreshEvery.Value, diag);
        if (pinned is not null)
        {
            if (!IPAddress.TryParse(pinned.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new ArgumentException($"IDNET_PUBLIC_IP '{pinned}' is not an IPv4 address");
            }

            det._host = ip.ToString();
            det._source = "pin";
        }
        return det;
    }

    /// <summary>Best-known WAN host, or null (the caller then falls back to the request's Host header).</summary>
    public string? Current { get { lock (_gate) { return _host; } } }

    /// <summary>Where <see cref="Current"/> came from: "pin" | "http" | "none" (nothing detected yet).
    /// The request-Host fallback is not a state here — it is decided per request in the web layer.</summary>
    public string Source { get { lock (_gate) { return _source; } } }

    /// <summary>Raised (from the setting thread) whenever <see cref="Current"/> actually changes — re-asserting the
    /// same value never fires (no event storm from the refresh loop).</summary>
    public event Action? Changed;

    /// <summary>Sets or clears the pin at runtime (spec #236 task 02: <c>PUT /api/settings/public-ip</c>). Same contract as
    /// the boot pin — an IPv4 literal, CGNAT/LAN allowed on purpose — and the same precedence: while pinned, auto-detection
    /// never overwrites it. This is deliberately weaker than the env's BOOT precedence: an operator sitting in front of the
    /// Web UI outranks a stale unit-file value for the rest of this process, so a runtime pin replaces an env pin (and
    /// clearing one falls back to auto-detection even when IDNET_PUBLIC_IP is set — the env value only re-seeds at the next
    /// boot; the boot-time order stays env &gt; settings &gt; auto). Raises <see cref="Changed"/> when the effective value
    /// moves (re-asserting the same pin is silent), and a clear kicks an immediate http probe so auto-detection resumes at
    /// once. Throws <see cref="ArgumentException"/> naming the value for a malformed pin — nothing changes then.</summary>
    public void SetPin(string? ip)
    {
        string? host = null;
        if (!string.IsNullOrWhiteSpace(ip))
        {
            if (!IPAddress.TryParse(ip.Trim(), out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new ArgumentException($"public-ip '{ip}' is not an IPv4 address");
            }

            host = parsed.ToString();
        }

        var resumeProbe = false;
        lock (_gate)
        {
            if (host is null)
            {
                if (_source != "pin")
                {
                    return; // clearing when not pinned changes nothing — the auto-detector keeps running
                }

                _host = null;
                _source = "none";
                resumeProbe = true;
            }
            else if (_source == "pin" && _host == host)
            {
                return; // same pin re-asserted — no event
            }
            else
            {
                _host = host;
                _source = "pin";
            }
        }

        Changed?.Invoke();
        _diag?.Invoke(host is null ? "public address: pin cleared — auto-detection resumes" : $"public address: pinned {host} via the web ui");
        if (resumeProbe)
        {
            _ = Task.Run(RefreshFromHttpAsync); // don't wait for the next loop pass — resume auto-detection now
        }
    }

    /// <summary>One probe of the IP-echo URL chain: the first 200 whose body is a public IPv4 wins; a non-200 or a
    /// non-IPv4 (e.g. an IPv6 egress) answer moves to the next URL. Every failure is swallowed (the stale value
    /// stays) and diag-logged only — a dead egress must not take the server down.</summary>
    public async Task RefreshFromHttpAsync()
    {
        if (_source == "pin")
        {
            return; // the pin always wins — probing would be wasted egress
        }

        foreach (var url in EchoUrls)
        {
            try
            {
                using var res = await _http.GetAsync(url).ConfigureAwait(false);
                if (res.StatusCode != HttpStatusCode.OK)
                {
                    _diag?.Invoke($"public address: {url} -> {(int)res.StatusCode}, trying the next");
                    continue;
                }
                var text = (await res.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
                if (TryParsePublicIp(text, out var ip))
                {
                    SetHttp(ip.ToString());
                    return;
                }
                _diag?.Invoke($"public address: {url} answered '{text}' — not a public IPv4, ignored");
            }
            catch (Exception ex) { _diag?.Invoke($"public address: {url} failed: {ex.Message}"); }
        }
    }

    /// <summary>Probes once immediately, then every <see cref="Create(refreshEvery:)" /> period, so a dynamic WAN
    /// IP follows along. Each pass is a no-op while pinned (including a runtime pin, spec #236) and resumes detection once
    /// the pin clears — that is why the loop itself starts regardless of the boot pin. When the FIRST pass ends with no
    /// pin and no http result, <paramref name="warn"/> gets exactly one startup hint (#315); later passes never repeat
    /// it. Never throws.</summary>
    public void StartRefreshLoop(CancellationToken ct, Action<string>? warn = null)
    {
        _ = Task.Run(async () =>
        {
            var first = true;
            while (!ct.IsCancellationRequested)
            {
                await RefreshFromHttpAsync().ConfigureAwait(false);
                if (first)
                {
                    first = false;
                    if (Current is null)
                    {
                        try { warn?.Invoke(UnknownWarning); }
                        catch { /* a logging fault must not stop the refresh loop */ }
                    }
                }
                try { await Task.Delay(_refreshEvery, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }, ct);
    }

    /// <summary>The one startup Warn when the first refresh pass found no address (#315).</summary>
    internal const string UnknownWarning = "public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); new join links fall back to the address you browse from";

    private void SetHttp(string host)
    {
        Action? changed;
        lock (_gate)
        {
            if (_source == "pin")
            {
                return;
            }

            if (_host == host)
            {
                return; // the same value re-asserted on a refresh — no event
            }

            _host = host;
            _source = "http";
            changed = Changed;
        }
        changed?.Invoke();
        _diag?.Invoke($"public address: http echo says {host}");
    }

    /// <summary>A public (routable) IPv4 — 0.0.0.0/8, 10/8, 100.64/10 (CGNAT), 127/8, 169.254/16 (link-local),
    /// 172.16/12, 192.168/16 and 240/4 are filtered, because clients dial this exact address over the public
    /// internet; that set is exactly what can show up as a non-dial-able source (LAN, Docker bridge, loopback,
    /// link-local, CGNAT). (The pin is validated separately and may be any IPv4 on purpose.)</summary>
    public static bool IsPublicIp(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] b = ip.GetAddressBytes();
        return b[0] is not (0 or 10 or 127 or 240 or 255)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            && !(b[0] == 192 && b[1] == 168)
            && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    private static bool TryParsePublicIp(string text, [NotNullWhen(true)] out IPAddress? ip)
    {
        ip = null;
        if (!IPAddress.TryParse(text, out var parsed) || parsed is null || !IsPublicIp(parsed))
        {
            return false;
        }

        ip = parsed;
        return true;
    }
}
