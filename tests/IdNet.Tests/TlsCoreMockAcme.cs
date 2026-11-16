using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Xunit;
using IdNet.Server.Tls;

namespace IdNet.Tests;

/// <summary>Shared fixtures for the built-in TLS core suites (spec #233 task 01): an in-process mock ACME directory
/// (raw <see cref="HttpMessageHandler"/> speaking RFC 8555 shapes Certes consumes, with a BouncyCastle test CA issuing
/// real leaves from the order CSRs), the public-:80 challenge fetch a real CA would perform, and handshake/temp-dir
/// helpers. Kept out of the test classes so all three suites share one faithful CA/directory.</summary>
internal static class TlsCoreTestKit
{
    public static string TempDir() => Directory.CreateTempSubdirectory("idnet-tls-").FullName;

    /// <summary>Polls until <paramref name="pred"/> matches the service state (the loop is background work), failing
    /// the test with the observed state trace once the budget is gone.</summary>
    public static async Task<TlsStateT> WaitForStateAsync<TlsStateT>(IdNet.Server.Tls.TlsService service, Func<TlsState, bool> pred, int timeoutMs = 30000)
        where TlsStateT : IdNet.Server.Tls.TlsState
    {
        var seen = new List<IdNet.Server.Tls.TlsState>();
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (true)
        {
            var state = service.State;
            if (seen.Count == 0 || !seen[^1].Equals(state))
            {
                seen.Add(state);
            }

            if (pred(state))
            {
                return (TlsStateT)state;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"TLS state did not reach the expected value; observed: {string.Join(" -> ", seen)}");
            }

            await Task.Delay(25);
        }
    }

    /// <summary>One real TLS handshake against the ephemeral public https port. The callback accepts any leaf — the
    /// assertions are about what the server PRESENTED, not platform trust. Returns the presented leaf + the subjects
    /// the client's verification chain saw (the test-CA issuer must ride along). The subjects are copied DURING the
    /// callback because the <see cref="X509Chain"/> instance it receives is recycled once the callback returns.</summary>
    public static (X509Certificate2 Leaf, IReadOnlyList<string> ChainSubjects, SslPolicyErrors Errors) Handshake(int port, string targetHost, string? trustedRootPem = null)
    {
        using var tcp = new TcpClient();
        tcp.Connect("127.0.0.1", port);
        IReadOnlyList<string> subjects = [];
        var errors = SslPolicyErrors.None;
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            RemoteCertificateValidationCallback = (_, _, verified, policyErrors) =>
            {
                subjects = verified is null ? [] : verified.ChainElements.Cast<X509ChainElement>().Select(e => e.Certificate.Subject).ToList();
                errors = policyErrors;
                return true;
            },
        };
        if (trustedRootPem is not null)
        {
            // Trust ONLY the pinned root: the chain can build only from what the server presents. No downloads,
            // no system store — `Errors == None` here is the wire-proof that the full chain arrived.
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(string.Concat(trustedRootPem.Split('\n').Where(l => l.Length > 0 && !l.StartsWith("-----"))))));
            options.CertificateChainPolicy = policy;
        }

        using (var ssl = new SslStream(tcp.GetStream(), false))
        {
            ssl.AuthenticateAsClient(options);
            ssl.Flush();
            Assert.NotNull(ssl.RemoteCertificate);
            return new(X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate!.Export(X509ContentType.Cert)), subjects, errors);
        }
    }

    public static async Task<(System.Net.HttpStatusCode Status, string? Location)> GetAsync(string url, string? hostHeader = null)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (hostHeader is not null)
        {
            request.Headers.Host = hostHeader; // the Host a real ACME validator would send for the identifier
        }

        using var response = await http.SendAsync(request);
        return new(response.StatusCode, response.Headers.Location?.ToString());
    }
}

/// <summary>A minimal ECDSA P-256 test CA (BouncyCastle — already a repo dependency): self-signed root + leaf
/// issuance from raw PKCS#10 CSRs with SAN, AKI (so the ARI path is exercisable) and caller-controlled validity —
/// which is how the renewal tests start with an already-aged certificate.</summary>
internal sealed class TestCa
{
    private readonly AsymmetricCipherKeyPair _caKeyPair;
    private readonly AsymmetricCipherKeyPair _intermediateKeyPair;
    private readonly Org.BouncyCastle.X509.X509Certificate _caCert;
    private readonly Org.BouncyCastle.X509.X509Certificate _intermediateCert;
    private long _serial = 1000;

    public TestCa()
    {
        var generator = new ECKeyPairGenerator();
        generator.Init(new ECKeyGenerationParameters(
            new ECDomainParameters(Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256r1")), new SecureRandom()));
        _caKeyPair = generator.GenerateKeyPair();
        _intermediateKeyPair = generator.GenerateKeyPair();
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddYears(5);
        var name = new X509Name("CN=IdNet Mock CA");
        var gen = NewGenerator(BigInteger.ValueOf(1), name, name, notBefore, notAfter, _caKeyPair.Public);
        gen.AddExtension(X509Extensions.BasicConstraints.Id, true, new BasicConstraints(true));
        _caCert = gen.Generate(new Asn1SignatureFactory("SHA256WithECDSA", _caKeyPair.Private));

        // Root → intermediate → leaf: a trust-pinned client can only build the chain if the server PRESENTS the
        // intermediate — the only honest assertion in-suite that the chain rides along on the wire.
        var interName = new X509Name("CN=IdNet Mock CA Intermediate");
        var interGen = NewGenerator(BigInteger.ValueOf(2), _caCert.SubjectDN, interName, notBefore, notAfter, _intermediateKeyPair.Public);
        interGen.AddExtension(X509Extensions.BasicConstraints.Id, true, new BasicConstraints(0));
        interGen.AddExtension(X509Extensions.KeyUsage.Id, true, new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign));
        _intermediateCert = interGen.Generate(new Asn1SignatureFactory("SHA256WithECDSA", _caKeyPair.Private));
    }

    public string CaPem => Pem("CERTIFICATE", _caCert.GetEncoded());

    /// <summary>The chain the CA returns alongside every issued leaf (intermediate first, like a real ACME server).</summary>
    public string ChainPem => Pem("CERTIFICATE", _intermediateCert.GetEncoded()) + Pem("CERTIFICATE", _caCert.GetEncoded());

    /// <summary>Signs the CSR's public key as <paramref name="domain"/>, valid
    /// [<paramref name="notBefore"/>, <paramref name="notAfter"/>], with the AKI the ARI CertID is computed from.</summary>
    public string IssueLeafPem(byte[] csrDer, string domain, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var csr = new Org.BouncyCastle.Pkcs.Pkcs10CertificationRequest(csrDer);
        if (!csr.Verify())
        {
            throw new ArgumentException("mock ACME: CSR signature does not verify");
        }

        // The subject is taken from the order's identifier (what SAN says), not the CSR's CN.
        var gen = NewGenerator(BigInteger.ValueOf(Interlocked.Increment(ref _serial)), _intermediateCert.SubjectDN, new X509Name($"CN={domain}"), notBefore, notAfter, csr.GetPublicKey());
        gen.AddExtension(X509Extensions.BasicConstraints.Id, true, new BasicConstraints(false));
        gen.AddExtension(X509Extensions.KeyUsage.Id, true, new KeyUsage(KeyUsage.DigitalSignature));
        gen.AddExtension(X509Extensions.ExtendedKeyUsage.Id, false, new ExtendedKeyUsage(KeyPurposeID.id_kp_serverAuth));
        gen.AddExtension(X509Extensions.SubjectAlternativeName.Id, false, new GeneralNames([new GeneralName(GeneralName.DnsName, domain)]));
        gen.AddExtension(X509Extensions.AuthorityKeyIdentifier.Id, false, new AuthorityKeyIdentifier(IssuerKeyId()));
        return Pem("CERTIFICATE", gen.Generate(new Asn1SignatureFactory("SHA256WithECDSA", _intermediateKeyPair.Private)).GetEncoded());
    }

    /// <summary>Re-encode EC public keys with the NAMED CURVE (not explicit parameters): OpenSSL 3 refuses to verify
    /// certificates whose SPKI embeds explicit ECC parameters (error 94), and the real CAs use named curves.</summary>
    private static AsymmetricKeyParameter NamedCurve(AsymmetricKeyParameter key) =>
        key is ECPublicKeyParameters ec
            ? new ECPublicKeyParameters("ECDSA", ec.Q, Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetOid("secp256r1"))
            : key;

    private X509V3CertificateGenerator NewGenerator(BigInteger serial, X509Name issuer, X509Name subject, DateTimeOffset notBefore, DateTimeOffset notAfter, AsymmetricKeyParameter publicKey)
    {
        var gen = new X509V3CertificateGenerator();
        gen.SetSerialNumber(serial);
        gen.SetIssuerDN(issuer);
        gen.SetSubjectDN(subject);
        gen.SetNotBefore(notBefore.UtcDateTime);
        gen.SetNotAfter(notAfter.UtcDateTime);
        gen.SetPublicKey(NamedCurve(publicKey));
        return gen;
    }

    private byte[] IssuerKeyId()
    {
        var point = (Org.BouncyCastle.Crypto.Parameters.ECPublicKeyParameters)_intermediateCert.GetPublicKey();
        return DigestUtilities.CalculateDigest("SHA1", point.Q.GetEncoded(false));
    }

    internal static string Pem(string label, byte[] der) =>
        $"-----BEGIN {label}-----\n{Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks)}\n-----END {label}-----\n";
}

/// <summary>The in-repo mock ACME directory (spec #233 task 01): a <see cref="HttpMessageHandler"/> mounted into
/// Certes via the injectable directory URL + transport, implementing directory / newNonce / newAccount / newOrder /
/// authz / challenge / finalize / certificate / renewalInfo far enough for the HTTP-01 flow. Challenge validation is
/// honest — the mock fetches <c>/.well-known/acme-challenge/{token}</c> from the running <c>PublicTlsHost</c> on
/// 127.0.0.1:{port} with the identifier as Host header and requires the exact key authorization. JWS signatures are
/// not verified (the mock is a test fixture), but the account JWK thumbprint IS, because the key authorization is
/// checked against it. Failure knobs: <see cref="RejectNewOrder"/> makes the CA refuse orders with a problem+json
/// detail; <see cref="Validity"/> ages the first leaf to drive renewal; <see cref="ServeRenewalInfo"/> advertises an
/// ARI window. Counters (<see cref="OrdersCreated"/> / <see cref="OrdersAttempted"/> / <see cref="AccountsCreated"/>)
/// back the no-re-order / no-re-registration assertions.</summary>
internal sealed class MockAcme
{
    public const string Base = "http://acme.test";
    public const string DirectoryUrl = Base + "/dir";

    private readonly TestCa _ca;
    private readonly Dictionary<string, int> _accountsByThumbprint = [];
    private readonly Dictionary<string, string> _thumbprintByKid = [];
    private readonly Dictionary<int, OrderState> _orders = [];
    private int _nextOrderId;

    public MockAcme(TestCa ca)
    {
        _ca = ca;
    }

    public int OrdersAttempted { get; private set; }

    public int OrdersCreated { get; private set; }

    public int AccountsCreated { get; private set; }

    /// <summary>The contact array the LAST newAccount registration carried, raw JSON (e.g. <c>["mailto:ops@…"]</c>) —
    /// the proof an account registered from the card's saved email carries that contact (spec #233).</summary>
    public string? LastAccountContact { get; private set; }

    /// <summary>onlyReturnExisting POSTs that found the account already registered — the proof an ACME account is
    /// reused across service instances instead of re-registered.</summary>
    public int AccountLookups { get; private set; }

    /// <summary>Root CA PEM (the trust anchor the handshake tests pin).</summary>
    public string CaPem => _ca.CaPem;

    /// <summary>Problem detail that makes every newOrder POST a 403 (the failure-path knob).</summary>
    public string? RejectNewOrder { get; set; }

    /// <summary>Validity handed to the CA per issuance; default 90 days from now.</summary>
    public Func<(DateTimeOffset NotBefore, DateTimeOffset NotAfter)> Validity { get; set; } =
        () => (DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));

    /// <summary>Where challenge validation fetches the token from — the running PublicTlsHost's resolved http port.
    /// Null while unset, which makes validation fail like an unreachable :80 would.</summary>
    public Func<int?>? ChallengeFetchPort { get; set; }

    /// <summary>The key-authorization bodies the mock fetched from the public :80, in order (null = unreachable).</summary>
    public List<string?> ServedKeyAuths { get; } = [];

    public int ChallengeValidations { get; private set; }

    public bool ServeRenewalInfo { get; set; }

    public TimeSpan AriWindowStart { get; set; } = TimeSpan.FromDays(2);

    public TimeSpan AriWindowEnd { get; set; } = TimeSpan.FromDays(3);

    public string? LastRenewalInfoCertId { get; private set; }

    /// <summary>A fresh handler per AcmeContext (Certes wraps one HttpClient per handler); all state lives here.</summary>
    public System.Net.Http.HttpMessageHandler Handler() => new MockHandler(this);

    internal async Task<System.Net.Http.HttpResponseMessage> HandleAsync(System.Net.Http.HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/dir")
        {
            return Json(200, Dir());
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/renewalInfo/", StringComparison.Ordinal))
        {
            LastRenewalInfoCertId = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]); // base64url certId has no slashes
            var now = DateTimeOffset.UtcNow;
            return ServeRenewalInfo
                ? Json(200, new JsonObject
                {
                    ["suggestedWindow"] = new JsonObject
                    {
                        ["start"] = now.Add(AriWindowStart).ToString("O"),
                        ["end"] = now.Add(AriWindowEnd).ToString("O"),
                    }
                })
                : Problem(404, "urn:ietf:params:acme:error:malformed", "no renewal info");
        }

        if (request.Method == HttpMethod.Head && path == "/nonce")
        {
            return Resp(System.Net.HttpStatusCode.OK);
        }

        if (request.Method != HttpMethod.Post)
        {
            return Problem(405, "urn:ietf:params:acme:error:serverInternal", "unexpected");
        }

        var (protectedHeader, payload) = await ReadJwsAsync(request);
        var thumbprint = protectedHeader.TryGetProperty("jwk", out var jwk) ? JwkThumbprint(jwk) : null;

        switch (path)
        {
            case "/account":
                return Account(thumbprint, payload);
            case "/newOrder":
                return NewOrder(protectedHeader, payload);
            case var _ when path.StartsWith("/order/", StringComparison.Ordinal) && TryOrder(path, out var order):
                return Json(200, order.Json());
            case var _ when path.StartsWith("/authz/", StringComparison.Ordinal) && TryOrder(path, out var authzOrder):
                return Json(200, authzOrder.AuthzJson());
            case var _ when path.StartsWith("/challenge/", StringComparison.Ordinal) && TryOrder(path, out var challengeOrder):
                return await ValidateChallengeAsync(challengeOrder);
            case var _ when path.StartsWith("/finalize/", StringComparison.Ordinal) && TryOrder(path, out var finalizeOrder):
                return Finalize(finalizeOrder, payload);
            case var _ when path.StartsWith("/cert/", StringComparison.Ordinal) && TryOrder(path, out var certOrder):
                return Resp(System.Net.HttpStatusCode.OK, new StringContent(certOrder.CertPem, Encoding.UTF8, "application/pem-certificate-chain"));
            default:
                return Problem(404, "urn:ietf:params:acme:error:malformed", $"unhandled {request.Method} {path}");
        }
    }

    private System.Net.Http.HttpResponseMessage Account(string? thumbprint, JsonElement? payload)
    {
        if (thumbprint is null)
        {
            return Problem(401, "urn:ietf:params:acme:error:malformed", "account POST without jwk");
        }

        var onlyExisting = payload is { } p && p.TryGetProperty("onlyReturnExisting", out var flag) && flag.GetBoolean();
        if (_accountsByThumbprint.TryGetValue(thumbprint, out var id))
        {
            if (onlyExisting)
            {
                AccountLookups++; // the reload path proved it reuses the CA account instead of re-registering
            }

            return AccountResponse(onlyExisting ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Created, id);
        }

        if (onlyExisting)
        {
            return Problem(400, "urn:ietf:params:acme:error:accountDoesNotExist", "no account for this key");
        }

        id = _accountsByThumbprint.Count + 1;
        _accountsByThumbprint[thumbprint] = id;
        AccountsCreated++;
        LastAccountContact = payload is { } reg && reg.TryGetProperty("contact", out var contact) ? contact.GetRawText() : null;
        _thumbprintByKid[$"{Base}/acct/{id}"] = thumbprint;
        return AccountResponse(System.Net.HttpStatusCode.Created, id);
    }

    private System.Net.Http.HttpResponseMessage AccountResponse(System.Net.HttpStatusCode status, int id) =>
        Resp(status,
            new StringContent(JsonSerializer.Serialize(new JsonObject { ["status"] = "valid" }), Encoding.UTF8, "application/json"),
            new Uri($"{Base}/acct/{id}"));

    private System.Net.Http.HttpResponseMessage NewOrder(JsonElement protectedHeader, JsonElement? payload)
    {
        OrdersAttempted++;
        if (RejectNewOrder is { } reject)
        {
            return Problem(403, "urn:ietf:params:acme:error:rejectedIdentifier", reject);
        }

        if (payload is not { } body || !body.TryGetProperty("identifiers", out var identifiers) || identifiers.GetArrayLength() == 0)
        {
            return Problem(400, "urn:ietf:params:acme:error:malformed", "order without identifiers");
        }

        var domain = identifiers[0].GetProperty("value").GetString()!;
        var id = ++_nextOrderId;
        var kid = protectedHeader.TryGetProperty("kid", out var kidElement) ? kidElement.GetString() : null;
        if (kid is null || !_thumbprintByKid.TryGetValue(kid, out var accountThumbprint))
        {
            return Problem(401, "urn:ietf:params:acme:error:unauthorized", "order from an unknown account");
        }

        var order = new OrderState
        {
            Id = id,
            Domain = domain,
            AccountThumbprint = accountThumbprint,
        };
        _orders[id] = order;
        OrdersCreated++;
        return Resp(System.Net.HttpStatusCode.Created,
            new StringContent(order.Json().ToJsonString(), Encoding.UTF8, "application/json"),
            new Uri($"{Base}/order/{id}"));
    }

    private async Task<System.Net.Http.HttpResponseMessage> ValidateChallengeAsync(OrderState order)
    {
        ChallengeValidations++;
        var expected = order.Token + "." + order.AccountThumbprint;
        string? served = null;
        var port = ChallengeFetchPort?.Invoke();
        if (port is { } p)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{p}/.well-known/acme-challenge/{order.Token}");
                request.Headers.Host = order.Domain;
                using var response = await http.SendAsync(request);
                served = await response.Content.ReadAsStringAsync();
            }
            catch (HttpRequestException)
            {
                served = null; // like a real CA recording an unreachable/wrong answer
            }
            catch (TaskCanceledException)
            {
                served = null;
            }
        }

        ServedKeyAuths.Add(served);
        if (served == expected)
        {
            order.ChallengeValid = true;
            return Resp(System.Net.HttpStatusCode.OK, new StringContent(order.ChallengeJson("valid").ToJsonString(), Encoding.UTF8, "application/json"));
        }

        order.Rejected = "unauthorized";
        return Resp(System.Net.HttpStatusCode.OK, new StringContent(order.ChallengeJson("invalid").ToJsonString(), Encoding.UTF8, "application/json"));
    }

    private System.Net.Http.HttpResponseMessage Finalize(OrderState order, JsonElement? payload)
    {
        if (!order.ChallengeValid)
        {
            return Problem(403, "urn:ietf:params:acme:error:unauthorized", "order not ready");
        }

        var csr = Convert.FromBase64String(ToBase64Standard(payload!.Value.GetProperty("csr").GetString()!));
        var (notBefore, notAfter) = Validity();
        order.CertPem = _ca.IssueLeafPem(csr, order.Domain, notBefore, notAfter) + _ca.ChainPem;
        order.Finalized = true;
        return Resp(System.Net.HttpStatusCode.OK, new StringContent(order.Json().ToJsonString(), Encoding.UTF8, "application/json"));
    }

    private JsonObject Dir()
    {
        var dir = new JsonObject
        {
            ["newNonce"] = $"{Base}/nonce",
            ["newAccount"] = $"{Base}/account",
            ["newOrder"] = $"{Base}/newOrder",
        };
        if (ServeRenewalInfo)
        {
            dir["renewalInfo"] = $"{Base}/renewalInfo";
        }

        return dir;
    }

    private static string ToBase64Standard(string base64Url) =>
        base64Url.Replace('-', '+').Replace('_', '/').PadRight(base64Url.Length + (4 - base64Url.Length % 4) % 4, '=');

    private static string Nonce() => Guid.NewGuid().ToString("N");

    /// <summary>Every response carries a fresh <c>Replay-Nonce</c> — Certes stores it for the next POST.</summary>
    private static System.Net.Http.HttpResponseMessage Resp(System.Net.HttpStatusCode status, System.Net.Http.HttpContent? content = null, Uri? location = null)
    {
        var response = new System.Net.Http.HttpResponseMessage(status) { Content = content };
        if (location is not null)
        {
            response.Headers.Location = location;
        }

        response.Headers.TryAddWithoutValidation("Replay-Nonce", Nonce());
        return response;
    }

    private bool TryOrder(string path, out OrderState order)
    {
        order = null!;
        var tail = path[(path.LastIndexOf('/') + 1)..];
        return int.TryParse(tail, out var id) && _orders.TryGetValue(id, out order!) && order is not null;
    }

    private System.Net.Http.HttpResponseMessage Problem(int status, string type, string detail) =>
        Resp((System.Net.HttpStatusCode)status, new StringContent(new JsonObject { ["type"] = type, ["detail"] = detail }.ToJsonString(), Encoding.UTF8, "application/problem+json"));

    private System.Net.Http.HttpResponseMessage Json(int status, JsonObject body) =>
        Resp((System.Net.HttpStatusCode)status, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

    private static async Task<(JsonElement Protected, JsonElement? Payload)> ReadJwsAsync(System.Net.Http.HttpRequestMessage request)
    {
        var body = await request.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var @protected = FromBase64Json(doc.RootElement.GetProperty("protected").GetString()!);
        var payloadB64 = doc.RootElement.GetProperty("payload").GetString();
        return new(@protected, string.IsNullOrEmpty(payloadB64) ? null : FromBase64Json(payloadB64));
    }

    private static JsonElement FromBase64Json(string base64Url) =>
        JsonElement.Parse(Convert.FromBase64String(ToBase64Standard(base64Url)));

    /// <summary>RFC 7638 thumbprint of the JWK Certes sent in the protected header — the same SHA-256 over the
    /// lexically-ordered JWK the client uses to build key authorizations.</summary>
    private static string JwkThumbprint(JsonElement jwk)
    {
        var members = jwk.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"\"{p.Name}\":\"{p.Value.GetString()}\"");
        var canonical = "{" + string.Join(",", members) + "}";
        return Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class OrderState
    {
        public int Id { get; init; }

        public string Domain { get; init; } = "";

        public string AccountThumbprint { get; init; } = "";

        public string Token { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public bool ChallengeValid { get; set; }

        public bool Finalized { get; set; }

        public string? Rejected { get; set; }

        public string CertPem { get; set; } = "";

        public string Status => Finalized ? "valid" : ChallengeValid ? "ready" : Rejected is null ? "pending" : "invalid";

        public JsonObject Json()
        {
            var order = new JsonObject
            {
                ["status"] = Status,
                ["identifiers"] = new JsonArray(new JsonObject { ["type"] = "dns", ["value"] = Domain }),
                ["authorizations"] = new JsonArray($"{MockAcme.Base}/authz/{Id}"),
                ["finalize"] = $"{MockAcme.Base}/finalize/{Id}",
            };
            if (Finalized)
            {
                order["certificate"] = $"{MockAcme.Base}/cert/{Id}";
            }

            return order;
        }

        public JsonObject AuthzJson() => new()
        {
            ["identifier"] = new JsonObject { ["type"] = "dns", ["value"] = Domain },
            ["status"] = ChallengeValid ? "valid" : Rejected is null ? "pending" : "invalid",
            ["challenges"] = new JsonArray(ChallengeJson(ChallengeValid ? "valid" : Rejected is null ? "pending" : "invalid")),
        };

        public JsonObject ChallengeJson(string status)
        {
            var challenge = new JsonObject
            {
                ["type"] = "http-01",
                ["url"] = $"{MockAcme.Base}/challenge/{Id}",
                ["token"] = Token,
                ["status"] = status,
            };
            if (status == "invalid")
            {
                challenge["error"] = new JsonObject { ["type"] = "urn:ietf:params:acme:error:unauthorized", ["detail"] = Rejected ?? "unauthorized" };
            }

            return challenge;
        }
    }
}

/// <summary>The adapter between the mock's HTTP world and <see cref="MockAcme"/> state — one per Certes context.</summary>
internal sealed class MockHandler : System.Net.Http.HttpMessageHandler
{
    private readonly MockAcme _acme;

    public MockHandler(MockAcme acme)
    {
        _acme = acme;
    }

    protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
        await _acme.HandleAsync(request).ConfigureAwait(false);
}

