// The WebView shell's request host (plan android-web-ui-parity task 08, promoted from the task-04 spike): every
// request the SPA makes to https://idnet.local/ lands here on a WebView network thread — /api/* dispatches IN-PROCESS
// onto ClientApiRegistry against THE shared DesktopApp (no socket, no ASP.NET), everything else serves the embedded
// SPA bundle with a document-start script that flips it into native mode. Deliberate deltas from desktop hosting:
//   • No Authorization anywhere: interception happens inside our own process, so origin IS the trust boundary
//     (the registry handlers are auth-free by design — see TunnelApi's remark).
//   • Live events never come through an intercepted response body: Chromium buffers those until close (task-04 A/B
//     verdict), so GET /api/events is refused and EventBridge carries the identical EventStreams frames over pushed
//     evaluateJavascript calls instead (/__idnet/es-open|es-close control requests from the SPA's bridge transport).
//   • POST /api/connect + /api/disconnect drive IdNetVpnService rather than calling RequestConnect in-place: only the
//     service instance can Establish()/Protect(), and connect first walks the system tunnel-consent dialog via the shell.
//   • JSON request bodies mirror into X-Idnet-Body-B64 from the injected fetch patch because WebResourceRequest
//     .getBody() is not reachable via JNI on this WebView build (task-04 gotcha 3); getBody stays the primary channel.
//   • Blob downloads arrive as chunked intercepted GETs (/__idnet/dl-open|dl-chunk|dl-commit|dl-abort, issue #99): the
//     SPA's `blob:` <a download> clicks are dropped by the WebView, so the transport pushes bytes query-base64 per chunk —
//     the same X-Idnet-Body-B64 trick — and DownloadBridge + the task-06 save dialog turn them back into a saved file.
//   • Every request is copied into a plain-managed snapshot inside Handle's try at entry (plan #2 V3): the Java handles behind
//     IWebResourceRequest die when the native interception callback returns — or mid-call under rapid recreation — so
//     nothing downstream may touch them and no individual read may throw out of the callback.
using System.Text;
using System.Text.Json;
using Android.Runtime;
using Android.Webkit;
using IdNet.Client.App;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Droid;

internal static class ApiDispatcher
{
    /// <summary>The virtual origin every shell page loads from; interception makes it exist.</summary>
    internal const string Origin = "https://idnet.local/";

    /// <summary>Logcat tag for the whole UI stack (shell, dispatcher, event bridge, page console) — kept apart from
    /// AppLog's "idnet" tag ON PURPOSE: AppLog lines fan out as SSE "log" frames, so logging per frame there would feed itself.</summary>
    internal const string LogTag = "idnet-ui";

    private const string BodyHeader = "X-Idnet-Body-B64"; // base64 body mirror — see header comment
    private const int ConsentTimeoutMs = 120_000;          // a consent dialog left untouched must not wedge the request forever

    private static DesktopApp _app = null!;
    private static global::Android.Content.Context _context = null!;
    private static Func<Task<bool>> _ensureVpnConsent = null!;
    private static byte[]? _spaHtml;                     // bundle + injected document-start script, cached per injection set
    private static string? _startupToast;                // one-shot message handed to JoinActivity's import flow

    // The download bridge is the Android-free DownloadBridge.cs (host-testable, #99); it logs through this seam because a
    // pure file cannot call Logcat. Handle only ever runs after this type's static init, so every bridge line has a sink.
    static ApiDispatcher() => DownloadBridge.Logger = Log;

    /// <summary>Wires the dispatcher once per process (the shell activity calls this before loading the page).</summary>
    public static void Init(DesktopApp app, global::Android.Content.Context context, Func<Task<bool>> ensureVpnConsent)
    {
        _app = app;
        _context = context;
        _ensureVpnConsent = ensureVpnConsent;
    }

    /// <summary>The toast the SPA shows on its first render (profile-imported handoff); setting it re-injects the HTML.</summary>
    public static void SetStartupToast(string? message)
    {
        if (_startupToast == message)
        {
            return;
        }

        _startupToast = message;
        _spaHtml = null;
    }

    /// <summary>The live shell context once <see cref="Init"/> ran (plan android-web-ui-parity task 09): the APK update host opens
    /// the system installer/settings flows through it; null before any shell has opened.</summary>
    internal static global::Android.Content.Context? ShellContext => _context;

    internal static void Log(string message) => Android.Util.Log.Info(LogTag, message);

    /// <summary>Entry point from ShouldInterceptRequest. Runs on a WebView network thread — blocking is expected here.</summary>
    public static WebResourceResponse Handle(WebView owner, IWebResourceRequest request)
    {
        // Lifetime rule (plan #2 V3): the Java objects behind `request` (the request itself and its Uri) are only
        // guaranteed valid while this native callback frame runs, so everything downstream needs is copied into a
        // plain-managed snapshot HERE; no IWebResourceRequest reference may escape past this method. The `owner`
        // WebView's lifetime is owned by the shell lifecycle (tasks 02/04), not by anything here.
        // The snapshot sits INSIDE the try on purpose (task 04b): under rapid recreation Chromium delivers stale
        // interceptions whose peers die mid-call, and ANY exception escaping this callback unwinds onto native
        // Chromium's stack as an unhandled FATAL EXCEPTION → process death. Nothing between ShouldInterceptRequest
        // and this catch may throw.
        RequestSnapshot? req = null;
        try
        {
            req = Snapshot(request);
            if (req.Path.StartsWith("/api/", StringComparison.Ordinal))
            {
                // The bridge transport never fetches this URL; answering loudly beats silently 404-ing a stale page.
                if (req.Path == "/api/events")
                {
                    return Json(501, JsonSerializer.SerializeToUtf8Bytes(new { error = "events are delivered over the native JS bridge" }, ApiJson.Options));
                }

                if (req.Path == "/api/connect" && IsPost(req.Method))
                {
                    return Connect(req);
                }

                if (req.Path == "/api/disconnect" && IsPost(req.Method))
                {
                    return Disconnect(req);
                }

                return Api(req);
            }

            if (req.Path == "/__idnet/es-open")
            {
                EventBridge.Open(owner, ParseId(req.Query.GetValueOrDefault("id")), req.Query.GetValueOrDefault("url") ?? "");
                return Json(ApiStatus.Ok, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
            }

            if (req.Path == "/__idnet/es-close")
            {
                EventBridge.Close(owner, ParseId(req.Query.GetValueOrDefault("id"))); // dispose the subscription — the disconnect contract
                return Json(ApiStatus.Ok, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
            }

            if (req.Path.StartsWith("/__idnet/dl-", StringComparison.Ordinal))
            {
                return Download(req); // chunked blob-download sessions — the #99 bridge contract
            }

            return Spa();
        }
        catch (Exception e)
        {
            // "?" fallbacks: when the snapshot itself died with an already-disposed peer there is no method/path to name.
            Log($"!! {req?.Method ?? "?"} {req?.Path ?? "?"}: {e.GetType().Name}: {e.Message}");
            // #105 A-3: a main-frame error body IS the page the WebView paints — JSON there renders as raw JSON.
            // API/bridge routes keep the JSON contract; anything page-shaped answers as the minimal HTML error.
            return req?.Path is { } path && !path.StartsWith("/api/", StringComparison.Ordinal) && !path.StartsWith("/__idnet/", StringComparison.Ordinal)
                ? Html(ApiStatus.InternalServerError, ErrorPage(e))
                : Json(ApiStatus.InternalServerError, JsonSerializer.SerializeToUtf8Bytes(new { error = e.Message }, ApiJson.Options));
        }
    }

    /// <summary>Plain-managed copy of an intercepted request (plan #2 V3): url/path/query, method, headers and body,
    /// all read synchronously while the Java handles are still alive. Downstream handlers consume only this.</summary>
    private sealed record RequestSnapshot(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        IDictionary<string, string> Headers,
        string? Body);

    /// <summary>Copies everything downstream needs out of `request` before any dispatch hop: Uri accessors, the header
    /// map (marshaled to a plain-managed dictionary at call time) and the body via JNI getBody()/base64 mirror — each one a
    /// live-Java-handle operation that must not run after the interceptor callback returns. Every read is individually
    /// guarded (task 04b): during rapid recreation Chromium delivers stale interceptions whose peers die mid-call, so a
    /// dead-peer read degrades to missing/empty data instead of throwing, and even a half-dead request still dispatches
    /// or lands in the ordinary JSON error path.</summary>
    private static RequestSnapshot Snapshot(IWebResourceRequest request)
    {
        var uri = Peek("url", () => request.Url);
        var method = Peek("method", () => request.Method) ?? "GET";
        var path = uri is null ? "/" : Peek("path", () => uri.Path) ?? "/";

        // The whole read sits in ONE try, not just the getter: QueryParameterNames hands back a Java-backed lazy
        // collection whose iterator crosses JNI during enumeration itself (IIteratorInvoker.get_HasNext — task 04b
        // caught this escaping a getter-only guard), so enumerating it needs protection too. Partial results stay.
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (uri is not null)
        {
            try
            {
                foreach (var key in uri.QueryParameterNames ?? Enumerable.Empty<string>())
                {
                    query[key] = uri.GetQueryParameter(key) ?? "";
                }
            }
            catch (Exception e)
            {
                Log($"~ snapshot: query read died after {query.Count} params ({e.GetType().Name}) — stale interception?");
            }
        }

        // The Java-backed map's enumerator is where task 04's ObjectDisposedException fired (IIteratorInvoker.get_HasNext);
        // copying into a managed dictionary here means downstream consumers never touch that peer again. A mid-enumeration
        // death keeps whatever was copied so far — partial headers beat a crashed process.
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var h in request.RequestHeaders ?? new Dictionary<string, string>())
            {
                headers[h.Key] = h.Value;
            }
        }
        catch (Exception e)
        {
            Log($"~ snapshot: header enumeration died after {headers.Count} entries ({e.GetType().Name}) — stale interception?");
        }

        return new RequestSnapshot(method, path, query, headers, ReadBody(request, method, headers));
    }

    /// <summary>Runs one live-Java-handle read against a possibly-dying peer: any marshalling failure yields null
    /// instead of escaping the interceptor callback (see the entry comment on Handle).</summary>
    private static T? Peek<T>(string what, Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception e)
        {
            Log($"~ snapshot: {what} unavailable ({e.GetType().Name}) — stale interception?");
            return default;
        }
    }

    private static bool IsGet(string m) => string.Equals(m, "GET", StringComparison.OrdinalIgnoreCase);
    private static bool IsPost(string m) => string.Equals(m, "POST", StringComparison.OrdinalIgnoreCase);

    // ---- download bridge: /__idnet/dl-* chunked sessions (issue #99) ---------------------------------------------

    /// <summary>The native half of the blob-download contract (canonical text in the #99 task file — task 01's transport
    /// ships against the same wording): open/chunk/commit/abort, bytes riding the query string base64 per chunk because
    /// intercepted request bodies are unreliable on this WebView build (task-04 gotcha 3). All state lives in the pure,
    /// host-tested <see cref="DownloadBridge"/>; this half only reads query params off the managed snapshot — never a
    /// live Java handle — decodes chunks inside Handle's try (a corrupt one aborts its session so the sequence can't
    /// half-apply) and answers through the ordinary Json path, so nothing new may throw out of the interceptor.</summary>
    private static WebResourceResponse Download(RequestSnapshot req)
    {
        if (!int.TryParse(req.Query.GetValueOrDefault("id"), out var id))
        {
            return DlError("id must be an integer");
        }

        switch (req.Path)
        {
            case "/__idnet/dl-open":
                {
                    var error = DownloadBridge.Open(id, req.Query.GetValueOrDefault("name"), req.Query.GetValueOrDefault("mime"));
                    return error is null ? DlOk() : DlError(error);
                }
            case "/__idnet/dl-chunk":
                {
                    if (!int.TryParse(req.Query.GetValueOrDefault("seq"), out var seq))
                    {
                        return DlError("seq must be an integer");
                    }
                    byte[] chunk;
                    try
                    {
                        chunk = Convert.FromBase64String(req.Query.GetValueOrDefault("b64") ?? "");
                    }
                    catch (FormatException)
                    {
                        DownloadBridge.Abort(id); // the sequence can't continue from an unknown state — start over
                        return DlError("b64 is not valid base64");
                    }
                    var error = DownloadBridge.Append(id, seq, chunk);
                    return error is null ? DlOk() : DlError(error);
                }
            case "/__idnet/dl-commit":
                {
                    if (!int.TryParse(req.Query.GetValueOrDefault("seq"), out var seq))
                    {
                        return DlError("seq must be an integer");
                    }
                    return DownloadBridge.Commit(id, seq)
                        ? DlOk()
                        : DlError($"session {id} is not open or received a different number of chunks than seq");
                }
            case "/__idnet/dl-abort":
                DownloadBridge.Abort(id); // idempotent: discarding what is already gone is not an error
                return DlOk();
            default:
                return Json(ApiStatus.NotFound, JsonSerializer.SerializeToUtf8Bytes(new { error = $"no route GET {req.Path}" }, ApiJson.Options));
        }
    }

    private static WebResourceResponse DlOk() => Json(ApiStatus.Ok, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));

    private static WebResourceResponse DlError(string error) => Json(ApiStatus.BadRequest, JsonSerializer.SerializeToUtf8Bytes(new { error }, ApiJson.Options));

    // ---- tunnel lifecycle: consent + service handoff ----------------------------------------------------------

    /// <summary>The tunnel-consent handoff (the task's design point): the SPA just POSTs /api/connect like on desktop;
    /// here a missing system consent is surfaced as the VpnService.Prepare dialog BEFORE the request resolves, and an
    /// accepted dialog proceeds to start the service — one user action end to end. Denied/timed-out → an ordinary API
    /// error the page toasts, so no bespoke failure UI exists.</summary>
    private static WebResourceResponse Connect(RequestSnapshot req)
    {
        string? profileId = null;
        try { profileId = JsonSerializer.Deserialize<ConnectBody>(req.Body ?? "", ApiJson.Options)?.ProfileId; }
        catch (JsonException) { /* absent/garbage body → connect with the ONE stored profile (#351 — RequestConnect resolves any id to it) */ }
        bool granted;
        try
        {
            granted = _ensureVpnConsent().WaitAsync(TimeSpan.FromMilliseconds(ConsentTimeoutMs)).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Log($"connect: consent wait failed — {e.GetType().Name}: {e.Message}");
            granted = false;
        }

        if (!granted)
        {
            Log("connect: tunnel permission denied or timed out");
            return Json(StatusForbidden, JsonSerializer.SerializeToUtf8Bytes(new { error = "tunnel permission denied" }, ApiJson.Options));
        }

        StartVpnService(IdNetVpnService.ActionConnect, profileId); // the service attaches the platform and calls RequestConnect there
        Log($"connect: tunnel service started{(profileId is null ? "" : $" for profile {profileId}")}");
        return Json(ApiStatus.Accepted, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options)); // same 202 shape as desktop TunnelApi
    }

    private static WebResourceResponse Disconnect(RequestSnapshot req)
    {
        // The reconnect banner's drop half carries {"keepLeakGuard":true}: the SERVICE must stay alive then — its blocking
        // interface owns the hold (the desktop twin keeps the firewall block through the same gap), a plain Disconnect
        // stops self as always. Parsing mirrors the desktop TunnelApi (same optional shape, absent/garbage = plain stop).
        var keepGuard = KeepLeakGuardRequested(req.Body);
        StartVpnService(IdNetVpnService.ActionStop, profileId: null, keepGuard);
        Log(keepGuard ? "disconnect: session drop requested — leak guard stands, service stays for the reconnect" : "disconnect: tunnel service stop requested");
        return Json(ApiStatus.Accepted, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
    }

    private sealed record DisconnectBody(bool? KeepLeakGuard);

    private static bool KeepLeakGuardRequested(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try { return JsonSerializer.Deserialize<DisconnectBody>(body, ApiJson.Options)?.KeepLeakGuard ?? false; }
        catch (JsonException) { return false; } // the fail-safe path never throws on an optional flag — plain Disconnect
    }

    private sealed record ConnectBody(string? ProfileId);

    private const int StatusForbidden = 403;

    private static void StartVpnService(string action, string? profileId, bool keepLeakGuard = false)
    {
        var intent = new Android.Content.Intent(_context, typeof(IdNetVpnService)).SetAction(action);
        if (profileId is not null)
        {
            intent.PutExtra(IdNetVpnService.ExtraProfileId, profileId);
        }

        if (keepLeakGuard)
        {
            intent.PutExtra(IdNetVpnService.ExtraKeepLeakGuard, true);
        }

        _context.StartForegroundService(intent);
    }

    // ---- registry dispatch ------------------------------------------------------------------------------------

    private static WebResourceResponse Api(RequestSnapshot req)
    {
        if (!ClientApiRegistry.TryFind(req.Method, req.Path, out var route, out var idPath) || route is null)
        {
            return Json(ApiStatus.NotFound, JsonSerializer.SerializeToUtf8Bytes(new { error = $"no route {req.Method} {req.Path}" }, ApiJson.Options));
        }

        if (route.ConsumesJson && !ContentTypeIs(req.Headers, "application/json"))
        {
            return Json(415, JsonSerializer.SerializeToUtf8Bytes(new { error = "Content-Type must be application/json" }, ApiJson.Options));
        }

        var apiReq = new ApiRequest(req.Method, req.Path, req.Query, req.Body, idPath);
        var resp = route.Handler(apiReq, _app).GetAwaiter().GetResult(); // interceptor thread may block — handlers are quick and in-process
        return Render(req.Method, req.Path, resp);
    }

    /// <summary>Reads the intercepted request body at snapshot time: JNI getBody() first (the real channel), base64 header
    /// mirror as fallback. The mirror reads the already-copied managed headers — no second trip across the JNI boundary.</summary>
    private static string? ReadBody(IWebResourceRequest request, string method, IDictionary<string, string> headers)
    {
        if (IsGet(method) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var raw = GetBodyViaJni(request);
        if (raw is { Length: > 0 })
        {
            return Encoding.UTF8.GetString(raw);
        }

        foreach (var h in headers)
        {
            if (string.Equals(h.Key, BodyHeader, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(h.Value))
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(h.Value));
            }
        }

        return null;
    }

    private static byte[]? GetBodyViaJni(IWebResourceRequest request)
    {
        var clazz = IntPtr.Zero;
        var result = IntPtr.Zero;
        try
        {
            var handle = ((IJavaObject)request).Handle;
            clazz = JNIEnv.GetObjectClass(handle);
            var mid = JNIEnv.GetMethodID(clazz, "getBody", "()[B");
            if (mid == IntPtr.Zero)
            {
                return null;
            }

            result = JNIEnv.CallObjectMethod(handle, mid);
            return result == IntPtr.Zero ? null : JNIEnv.GetArray<byte>(result);
        }
        catch (Exception e)
        {
            Log($"   getBody() JNI unavailable ({e.GetType().Name}) — using the header mirror when present");
            return null;
        }
        finally
        {
            // Raw locals from the JNIEnv calls above are NOT reclaimed until this native callback frame unwinds,
            // and leaking them across repeated interceptions is what corrupted the reference table (plan #2 V3):
            // release every local we took, on all paths including the exception ones. The deletes themselves cross
            // JNI too — with a peer dying mid-call they must not throw out of the interceptor either (task 04b).
            try
            {
                if (result != IntPtr.Zero)
                {
                    JNIEnv.DeleteLocalRef(result);
                }

                if (clazz != IntPtr.Zero)
                {
                    JNIEnv.DeleteLocalRef(clazz);
                }
            }
            catch (Exception e)
            {
                Log($"   getBody() local-ref cleanup failed ({e.GetType().Name}) — dying peer?");
            }
        }
    }

    private static WebResourceResponse Render(string method, string path, ApiResponse resp)
    {
        if (resp.StreamBody is not null)
        {
            // Streamed results (GET /api/logs/download): Chromium delivers an intercepted body only at close, which is
            // exactly fine for whole-file downloads. The task-04 spike's live-SSE-over-pipe experiment is gone with its verdict.
            var pipe = new InterceptedStream();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var net = new PipeOutputStream(pipe);
                    await resp.StreamBody(net, CancellationToken.None);
                    await net.FlushAsync();
                    pipe.Complete();
                }
                catch (Exception e)
                {
                    Log($"stream ended: {e.GetType().Name}: {e.Message}");
                    pipe.Complete();
                }
            });
            return Response(resp.Status, resp.ContentType ?? "application/octet-stream", pipe, contentDisposition: resp.ContentDisposition);
        }

        var bytes = resp.Body is null ? Array.Empty<byte>() : JsonSerializer.SerializeToUtf8Bytes(resp.Body, ApiJson.Options);
        return resp.Body is null
            ? Response(resp.Status, mimeType: null, data: null, contentDisposition: null)
            : Json(resp.Status, bytes);
    }

    // ---- SPA bundle + native-mode injection ---------------------------------------------------------------------

    private static WebResourceResponse Spa()
    {
        byte[] html;
        try
        {
            html = _spaHtml ??= InjectNativeScript(LoadSpaBundle(), _startupToast);
        }
        catch (Exception e)
        {
            // #105 A-3 known cascade: this answer IS the page the WebView paints — an {error:…} JSON body showed
            // up as raw JSON on screen. A 500 that carries a page must BE a page: minimal themed HTML, never JSON.
            Log($"!! SPA load failed: {e.GetType().Name}: {e.Message}");
            return Html(ApiStatus.InternalServerError, ErrorPage(e));
        }
        return Response(ApiStatus.Ok, "text/html", new MemoryStream(html));
    }

    /// <summary>The minimal page shown when the SPA itself cannot be served — palette-pinned (the CSS/custom
    /// resources are exactly what failed), one message, no script. Message HTML-escaped: it embeds an exception.</summary>
    private static string ErrorPage(Exception e) => $$"""
        <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>idnet</title><style>body{background:#101418;color:#e8eaed;font:16px/1.5 system-ui,sans-serif;display:flex;min-height:100vh;margin:0;align-items:center;justify-content:center;text-align:center;padding:24px}p{max-width:32em}</style>
        </head><body><p><b>idnet could not open the page</b><br>{{System.Net.WebUtility.HtmlEncode(e.Message)}}<br><small>Close and reopen the app; if it keeps happening, the app log has the detail.</small></p></body></html>
        """;

    /// <summary>Document-start script (must run BEFORE the bundle scripts): flips window.__IDNET_NATIVE__ so the SPA
    /// picks its transport and skips the token gate; mirrors string fetch bodies into a header (getBody() JNI gap);
    /// logs the color scheme so dark-mode following leaves text evidence. The optional startup toast rides along.</summary>
    private static byte[] InjectNativeScript(byte[] bundle, string? startupToast)
    {
        var html = Encoding.UTF8.GetString(bundle);
        var at = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            Log("! SPA has no <head>; native script NOT injected");
            return bundle;
        }

        var sb = new StringBuilder();
        sb.Append("window.__IDNET_NATIVE__=true;");
        if (!string.IsNullOrEmpty(startupToast))
        {
            sb.Append("window.__IDNET_STARTUP_TOAST__=").Append(JsonSerializer.Serialize(startupToast)).Append(';');
        }

        sb.Append("""
                  try{var mq=matchMedia("(prefers-color-scheme: dark)");console.log("idnet-native color-scheme dark="+mq.matches);mq.addEventListener("change",function(){console.log("idnet-native color-scheme changed dark="+mq.matches)});}catch(e){}
                  (function(){var f=window.fetch;if(!f)return;window.fetch=function(i,init){try{if(init&&typeof init.body==="string"){init.headers=init.headers||{};init.headers["X-Idnet-Body-B64"]=btoa(unescape(encodeURIComponent(init.body)));}}catch(e){}return f.apply(this,arguments)};})();
                  """);

        var tag = "<script>" + sb + "</script>";
        Log($"native-mode script injected into <head> (+{tag.Length}B{(startupToast is null ? "" : ", startup toast")})");
        return Encoding.UTF8.GetBytes(html.Insert(at + "<head>".Length, "\n" + tag + "\n"));
    }

    private static byte[] LoadSpaBundle()
    {
        var asm = typeof(EventStreams).Assembly;
        using var spaStream = asm.GetManifestResourceStream("IdNet.Client.Web.static.index.html")
            ?? throw new InvalidOperationException($"embedded SPA missing; have: {string.Join(", ", asm.GetManifestResourceNames())}");
        using var ms = new MemoryStream();
        spaStream.CopyTo(ms);
        Log($"SPA bundle loaded from embedded resource: {ms.Length}B");
        return ms.ToArray();
    }

    // ---- response helpers ----------------------------------------------------------------------------------------

    private static WebResourceResponse Json(int status, byte[] utf8) => Response(status, "application/json", new MemoryStream(utf8));

    private static WebResourceResponse Html(int status, string html) => Response(status, "text/html", new MemoryStream(Encoding.UTF8.GetBytes(html)));

    private static WebResourceResponse Response(int status, string? mimeType, Stream? data, IDictionary<string, string>? extraHeaders = null, string? contentDisposition = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cache-Control"] = "no-store", // never let the WebView cache an API answer or a stale page
        };
        if (extraHeaders is not null)
        {
            foreach (var h in extraHeaders)
            {
                headers[h.Key] = h.Value;
            }
        }

        if (contentDisposition is not null)
        {
            headers["Content-Disposition"] = contentDisposition;
        }

        return new WebResourceResponse(mimeType, mimeType is null ? null : "utf-8", status, Reason(status), headers, data ?? new MemoryStream());
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        401 => "Unauthorized",
        404 => "Not Found",
        409 => "Conflict",
        415 => "Unsupported Media Type",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        _ => "",
    };

    private static bool ContentTypeIs(IDictionary<string, string> headers, string expected)
    {
        foreach (var h in headers)
        {
            if (string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                return (h.Value ?? "").Contains(expected, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static int ParseId(string? raw) => int.TryParse(raw, out var v) ? v : -1;

    /// <summary>Adapts ApiResponse.StreamBody's write contract onto InterceptedStream's Push side.</summary>
    private sealed class PipeOutputStream : Stream
    {
        private readonly InterceptedStream _pipe;
        public PipeOutputStream(InterceptedStream pipe) => _pipe = pipe;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_pipe.Abandoned;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            var chunk = new byte[count];
            Array.Copy(buffer, offset, chunk, 0, count);
            _pipe.Push(chunk);
        }
    }
}
