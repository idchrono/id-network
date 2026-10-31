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
        if (_startupToast == message) return;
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
        var uri = request.Url!;
        var path = uri.Path ?? "/";
        var method = request.Method ?? "GET";
        try
        {
            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                // The bridge transport never fetches this URL; answering loudly beats silently 404-ing a stale page.
                if (path == "/api/events")
                    return Json(501, JsonSerializer.SerializeToUtf8Bytes(new { error = "events are delivered over the native JS bridge" }, ApiJson.Options));
                if (path == "/api/connect" && IsPost(method)) return Connect(request);
                if (path == "/api/disconnect" && IsPost(method)) return Disconnect();
                return Api(request, method, path, uri);
            }

            if (path == "/__idnet/es-open")
            {
                EventBridge.Open(owner, ParseId(uri.GetQueryParameter("id")), uri.GetQueryParameter("url") ?? "");
                return Json(ApiStatus.Ok, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
            }

            if (path == "/__idnet/es-close")
            {
                EventBridge.Close(owner, ParseId(uri.GetQueryParameter("id"))); // dispose the subscription — the disconnect contract
                return Json(ApiStatus.Ok, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
            }

            return Spa();
        }
        catch (Exception e)
        {
            Log($"!! {method} {path}: {e.GetType().Name}: {e.Message}");
            return Json(ApiStatus.InternalServerError, JsonSerializer.SerializeToUtf8Bytes(new { error = e.Message }, ApiJson.Options));
        }
    }

    private static bool IsGet(string m) => string.Equals(m, "GET", StringComparison.OrdinalIgnoreCase);
    private static bool IsPost(string m) => string.Equals(m, "POST", StringComparison.OrdinalIgnoreCase);

    // ---- tunnel lifecycle: consent + service handoff ----------------------------------------------------------

    /// <summary>The tunnel-consent handoff (the task's design point): the SPA just POSTs /api/connect like on desktop;
     /// here a missing system consent is surfaced as the VpnService.Prepare dialog BEFORE the request resolves, and an
     /// accepted dialog proceeds to start the service — one user action end to end. Denied/timed-out → an ordinary API
     /// error the page toasts, so no bespoke failure UI exists.</summary>
    private static WebResourceResponse Connect(IWebResourceRequest request)
    {
        string? profileId = null;
        try { profileId = JsonSerializer.Deserialize<ConnectBody>(ReadBody(request) ?? "", ApiJson.Options)?.ProfileId; }
        catch (JsonException) { /* absent/garbage body → connect with the persisted selection, like RequestConnect(null) */ }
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

    private static WebResourceResponse Disconnect()
    {
        StartVpnService(IdNetVpnService.ActionStop, profileId: null); // clears the desire + tears down in-service, then stops self
        Log("disconnect: tunnel service stop requested");
        return Json(ApiStatus.Accepted, JsonSerializer.SerializeToUtf8Bytes(new { ok = true }, ApiJson.Options));
    }

    private sealed record ConnectBody(string? ProfileId);

    private const int StatusForbidden = 403;

    private static void StartVpnService(string action, string? profileId)
    {
        var intent = new Android.Content.Intent(_context, typeof(IdNetVpnService)).SetAction(action);
        if (profileId is not null) intent.PutExtra(IdNetVpnService.ExtraProfileId, profileId);
        _context.StartForegroundService(intent);
    }

    // ---- registry dispatch ------------------------------------------------------------------------------------

    private static WebResourceResponse Api(IWebResourceRequest request, string method, string path, Android.Net.Uri uri)
    {
        if (!ClientApiRegistry.TryFind(method, path, out var route, out var idPath) || route is null)
            return Json(ApiStatus.NotFound, JsonSerializer.SerializeToUtf8Bytes(new { error = $"no route {method} {path}" }, ApiJson.Options));

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in uri.QueryParameterNames ?? Enumerable.Empty<string>())
            query[key] = uri.GetQueryParameter(key) ?? "";

        var headers = request.RequestHeaders ?? new Dictionary<string, string>();
        if (route.ConsumesJson && !ContentTypeIs(headers, "application/json"))
            return Json(415, JsonSerializer.SerializeToUtf8Bytes(new { error = "Content-Type must be application/json" }, ApiJson.Options));

        var body = ReadBody(request, method);
        var req = new ApiRequest(method, path, query, body, idPath);
        var resp = route.Handler(req, _app).GetAwaiter().GetResult(); // interceptor thread may block — handlers are quick and in-process
        return Render(method, path, resp);
    }

    /// <summary>Reads the intercepted request body: JNI getBody() first (the real channel), base64 header mirror as fallback.</summary>
    private static string? ReadBody(IWebResourceRequest request, string? method = null)
    {
        if (method is not null && (IsGet(method) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)))
            return null;

        var raw = GetBodyViaJni(request);
        if (raw is { Length: > 0 })
            return Encoding.UTF8.GetString(raw);

        foreach (var h in request.RequestHeaders ?? new Dictionary<string, string>())
        {
            if (string.Equals(h.Key, BodyHeader, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(h.Value))
                return Encoding.UTF8.GetString(Convert.FromBase64String(h.Value));
        }

        return null;
    }

    private static byte[]? GetBodyViaJni(IWebResourceRequest request)
    {
        try
        {
            var handle = ((IJavaObject)request).Handle;
            var clazz = JNIEnv.GetObjectClass(handle);
            var mid = JNIEnv.GetMethodID(clazz, "getBody", "()[B");
            if (mid == IntPtr.Zero) return null;
            var result = JNIEnv.CallObjectMethod(handle, mid);
            return result == IntPtr.Zero ? null : JNIEnv.GetArray<byte>(result);
        }
        catch (Exception e)
        {
            Log($"   getBody() JNI unavailable ({e.GetType().Name}) — using the header mirror when present");
            return null;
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
        _spaHtml ??= InjectNativeScript(LoadSpaBundle(), _startupToast);
        return Response(ApiStatus.Ok, "text/html", new MemoryStream(_spaHtml));
    }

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
            sb.Append("window.__IDNET_STARTUP_TOAST__=").Append(JsonSerializer.Serialize(startupToast)).Append(';');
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

    private static WebResourceResponse Response(int status, string? mimeType, Stream? data, IDictionary<string, string>? extraHeaders = null, string? contentDisposition = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cache-Control"] = "no-store", // never let the WebView cache an API answer or a stale page
        };
        if (extraHeaders is not null)
            foreach (var h in extraHeaders)
                headers[h.Key] = h.Value;
        if (contentDisposition is not null)
            headers["Content-Disposition"] = contentDisposition;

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
            if (string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                return (h.Value ?? "").Contains(expected, StringComparison.OrdinalIgnoreCase);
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
