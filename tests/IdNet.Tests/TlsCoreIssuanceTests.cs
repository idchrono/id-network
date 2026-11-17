using System.Net;
using System.Security.Cryptography.X509Certificates;
using IdNet.Server.Tls;

namespace IdNet.Tests;

/// <summary>Built-in Let's Encrypt core — issuance (spec #233 task 01): the ACME HTTP-01 round-trip against the
/// in-repo mock directory (account mint-once, order, live challenge on the public :80, test-CA leaf), the 0600 file
/// family under <c>&lt;data&gt;/tls/</c>, and the public host's TLS presentation. Everything runs against ephemeral
/// ports; the mock CA signs real ECDSA leaves from the order CSRs, and the validation fetch really hits the running
/// <see cref="PublicTlsHost"/>.</summary>
public class TlsCoreIssuanceTests
{
    [Fact]
    public async Task Issuance_Roundtrip_Presents_The_Test_Ca_Leaf_And_Writes_0600_Files()
    {
        var dir = TlsCoreTestKit.TempDir();
        var (service, mock) = Service(dir);
        try
        {
            service.Start("example.test");
            var issued = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued);
            Assert.Equal("example.test", issued.Domain);
            Assert.Contains("IdNet Mock CA", issued.Issuer);
            Assert.True(issued.NotAfter > DateTimeOffset.UtcNow.AddDays(89), $"unexpected expiry {issued.NotAfter}");

            var tls = Path.Combine(dir, "tls");
            var certPath = Path.Combine(tls, CertStore.CertFileName);
            var keyPath = Path.Combine(tls, CertStore.KeyFileName);
            var accountKeyPath = Path.Combine(tls, AcmeAccountStore.FileName);
            Assert.True(File.Exists(certPath));
            Assert.True(File.Exists(keyPath));
            Assert.True(File.Exists(accountKeyPath));
            Assert.Contains("-----BEGIN CERTIFICATE-----", File.ReadAllText(certPath));
            if (!OperatingSystem.IsWindows())
            {
                var secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.Equal(secret, File.GetUnixFileMode(certPath)); // spec #233: the whole family born 0600
                Assert.Equal(secret, File.GetUnixFileMode(keyPath));
                Assert.Equal(secret, File.GetUnixFileMode(accountKeyPath));
            }

            // The mock validated honestly: it fetched the token from the live public :80 and got the key authorization.
            Assert.Equal(1, mock.ServedKeyAuths.Count);
            Assert.NotNull(mock.ServedKeyAuths[0]);
            Assert.Equal(1, mock.OrdersCreated);
            Assert.Equal(1, mock.AccountsCreated);

            var https = service.PublicHttpsPort ?? throw new InvalidOperationException("https host is not up");
            var (leaf, chain, errors) = TlsCoreTestKit.Handshake(https, "example.test", mock.CaPem);
            Assert.Contains("CN=example.test", leaf.Subject);
            Assert.Contains("IdNet Mock CA", leaf.Issuer);
            // Trust-pinned handshake: SslPolicyErrors.None means leaf + intermediate reached the root with NOTHING
            // but what the server presented on the wire (no system store, no downloads) — chain presentation proven.
            Assert.Equal(System.Net.Security.SslPolicyErrors.None, errors);
            Assert.Contains(chain, s => s.Contains("IdNet Mock CA"));
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Public80_Serves_The_Challenge_During_Validation_And_301_Redirects_Everything_Else()
    {
        var dir = TlsCoreTestKit.TempDir();
        var (service, mock) = Service(dir);
        try
        {
            service.Start("example.test");
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued);
            var http = service.PublicHttpPort ?? throw new InvalidOperationException("http host is not up");

            // Every non-challenge path — admin UI, /downloads, /join — 301s to the same URL on https.
            var (status, location) = await TlsCoreTestKit.GetAsync($"http://127.0.0.1:{http}/join/abc?x=1", "example.test");
            Assert.Equal(HttpStatusCode.MovedPermanently, status);
            Assert.Equal("https://example.test/join/abc?x=1", location);

            (status, _) = await TlsCoreTestKit.GetAsync($"http://127.0.0.1:{http}/downloads/manifest.json");
            Assert.Equal(HttpStatusCode.MovedPermanently, status);

            // Unknown challenge tokens answer 404 — and so does the just-served token now that issuance resolved
            // (the challenge slot is retired with the order).
            (status, _) = await TlsCoreTestKit.GetAsync($"http://127.0.0.1:{http}/.well-known/acme-challenge/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, status);
            var served = Assert.Single(mock.ServedKeyAuths);
            Assert.NotNull(served);
            var token = served.Split('.')[0];
            (status, _) = await TlsCoreTestKit.GetAsync($"http://127.0.0.1:{http}/.well-known/acme-challenge/{token}");
            Assert.Equal(HttpStatusCode.NotFound, status);
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static (TlsService Service, MockAcme Mock) Service(string dir)
    {
        var mock = new MockAcme(new TestCa());
        var service = new TlsService(new TlsServiceOptions
        {
            DataDir = dir,
            AcmeDirectoryUrl = new Uri(MockAcme.DirectoryUrl),
            Email = "ops@example.test",
            HttpsPort = 0,
            HttpPort = 0,
            HttpMessageHandlerFactory = _ => mock.Handler(),
        });
        mock.ChallengeFetchPort = () => service.PublicHttpPort; // resolved only after Start bound the http host
        return (service, mock);
    }
}
