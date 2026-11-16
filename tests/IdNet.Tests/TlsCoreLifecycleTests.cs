using System.Net.Sockets;
using IdNet.Server.Tls;

namespace IdNet.Tests;

/// <summary>Built-in Let's Encrypt core — lifecycle (spec #233 task 01): renewal hot-swap without a host restart, the
/// ARI renewal window, the failure ladder (CA rejection → <see cref="TlsState.Error"/> with the CA sentence, growing
/// minutes-scale backoff, loop and process alive), and the stop/start semantics (ports refuse new connections, files
/// remain, a stored fresh certificate means NO new order and NO re-registration across service instances).</summary>
public class TlsCoreLifecycleTests
{
    [Fact]
    public async Task Renewal_Hotswaps_The_New_Leaf_Without_Restarting_The_Https_Host()
    {
        var dir = TlsCoreTestKit.TempDir();
        var mock = new MockAcme(new TestCa());
        var service = Build(dir, mock);
        var firstIssuance = true;
        mock.Validity = () =>
        {
            if (firstIssuance)
            {
                firstIssuance = false; // aged leaf: 1 day left of 90 → past the 2/3 threshold → renew immediately
                return (DateTimeOffset.UtcNow.AddDays(-89), DateTimeOffset.UtcNow.AddDays(1));
            }

            return (DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
        };
        try
        {
            service.Start("example.test");
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued i && i.NotAfter < DateTimeOffset.UtcNow.AddDays(30));
            var https = service.PublicHttpsPort ?? throw new InvalidOperationException("https host is not up");
            var original = TlsCoreTestKit.Handshake(https, "example.test").Leaf;

            var renewed = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued i && i.NotAfter > DateTimeOffset.UtcNow.AddDays(80));
            Assert.Equal(2, mock.OrdersCreated); // the second order is the renewal
            Assert.Equal(https, service.PublicHttpsPort); // same bound port — the host was never restarted
            Assert.True(renewed.NotAfter > DateTimeOffset.UtcNow.AddDays(80));
            var current = TlsCoreTestKit.Handshake(https, "example.test").Leaf;
            Assert.NotEqual(original.SerialNumber, current.SerialNumber);
            Assert.Contains("CN=example.test", current.Subject);
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Ari_Suggested_Window_Schedules_The_Next_Renewal()
    {
        var dir = TlsCoreTestKit.TempDir();
        var mock = new MockAcme(new TestCa());
        var service = Build(dir, mock);
        mock.ServeRenewalInfo = true;
        mock.AriWindowStart = TimeSpan.FromDays(2);
        mock.AriWindowEnd = TimeSpan.FromDays(3);
        try
        {
            service.Start("example.test");
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            DateTimeOffset? next;
            do
            {
                next = service.NextAttemptUtc; // ARI overrides the plain threshold (~60 days for a fresh leaf)
                Assert.True(DateTime.UtcNow < deadline, "the renewal loop never planned its next attempt");
                await Task.Delay(25);
            }
            while (next is null || next > DateTimeOffset.UtcNow.AddDays(4) || next < DateTimeOffset.UtcNow.AddDays(1));

            Assert.NotNull(mock.LastRenewalInfoCertId);
            Assert.Matches("^[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+$", mock.LastRenewalInfoCertId); // RFC 9773: b64url(AKI keyid).b64url(serial)
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Order_Rejection_Errors_With_The_Ca_Message_Retries_And_Recovers()
    {
        var dir = TlsCoreTestKit.TempDir();
        var mock = new MockAcme(new TestCa());
        var service = Build(dir, mock);
        mock.RejectNewOrder = "mock rejects: identifier policy";
        try
        {
            service.Start("example.test");
            var error = await TlsCoreTestKit.WaitForStateAsync<TlsState.Error>(service, s => s is TlsState.Error);
            Assert.Contains("mock rejects: identifier policy", error.Message); // the CA sentence reaches the card verbatim
            Assert.NotEmpty(error.Remediation);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (mock.OrdersAttempted < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100); // retries keep coming with the growing backoff — the loop is alive
            }

            Assert.True(mock.OrdersAttempted >= 2, $"only {mock.OrdersAttempted} order attempts — the loop died");
            Assert.IsType<TlsState.Error>(service.State); // and the process/feature stayed in the error posture

            mock.RejectNewOrder = null; // CA recovers (or the operator fixed the setup)
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued);
            Assert.NotNull(service.PublicHttpsPort); // https came up around the eventual issuance
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Backoff_Ladder_Is_Minutes_Scale_Grows_And_Caps()
    {
        var steps = new List<TimeSpan>();
        var current = TimeSpan.FromMinutes(1);
        for (var i = 0; i < 14; i++)
        {
            current = TlsService.NextBackoff(current);
            steps.Add(current);
        }

        Assert.Equal(TimeSpan.FromMinutes(2), steps[0]);
        Assert.Equal(TimeSpan.FromMinutes(4), steps[1]);
        Assert.All(steps, s => Assert.True(s >= TimeSpan.FromMinutes(1), $"backoff fell under a minute: {s}")); // LE rate-limit floor
        Assert.All(steps, s => Assert.True(s <= TimeSpan.FromDays(1)));
        Assert.Equal(TimeSpan.FromDays(1), steps[^1]); // and it quiets down instead of hammering forever
    }

    [Fact]
    public async Task Stop_Refuses_New_Connections_And_Restart_Reuses_Account_And_Stored_Cert_Without_A_New_Order()
    {
        var dir = TlsCoreTestKit.TempDir();
        var mock = new MockAcme(new TestCa());
        var service = Build(dir, mock);
        try
        {
            service.Start("example.test");
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service, s => s is TlsState.Issued);
            var https = service.PublicHttpsPort!.Value;
            var http = service.PublicHttpPort!.Value;
            var original = TlsCoreTestKit.Handshake(https, "example.test").Leaf;
            var accountKeyPath = Path.Combine(dir, "tls", AcmeAccountStore.FileName);
            var accountKeyBefore = File.ReadAllBytes(accountKeyPath);

            service.Stop();
            Assert.IsType<TlsState.Disabled>(service.State);
            Assert.True(mock.OrdersCreated == 1 && mock.AccountsCreated == 1);
            AssertThrowsRefused(http);
            AssertThrowsRefused(https);
            Assert.True(File.Exists(Path.Combine(dir, "tls", CertStore.CertFileName))); // files survive the stop
            Assert.True(File.Exists(accountKeyPath));

            // A fresh TlsService instance over the same data dir: the stored fresh certificate serves immediately,
            // without a new ACME order and without ever touching the CA.
            using var service2 = Build(dir, mock);
            service2.Start("example.test");
            var issued = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service2, s => s is TlsState.Issued);
            Assert.Equal(1, mock.OrdersCreated); // Start() with a still-valid cert must not re-order
            Assert.Equal(1, mock.AccountsCreated); // no re-registration
            Assert.Equal(accountKeyBefore, File.ReadAllBytes(accountKeyPath)); // minted once
            Assert.Contains("IdNet Mock CA", issued.Issuer);
            var restarted = TlsCoreTestKit.Handshake(service2.PublicHttpsPort!.Value, "example.test").Leaf;
            Assert.Equal(original.SerialNumber, restarted.SerialNumber); // the stored leaf, not a new issuance
            service2.Stop();

            // Losing only the CERTIFICATE files must still not re-register: the account key reloads and the CA finds
            // the existing account via onlyReturnExisting instead of creating a second one.
            File.Delete(Path.Combine(dir, "tls", CertStore.CertFileName));
            File.Delete(Path.Combine(dir, "tls", CertStore.KeyFileName));
            using var service3 = Build(dir, mock);
            service3.Start("example.test");
            await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(service3, s => s is TlsState.Issued);
            Assert.Equal(2, mock.OrdersCreated); // the new issuance did place its order…
            Assert.Equal(1, mock.AccountsCreated); // …against the SAME CA account
            Assert.True(mock.AccountLookups >= 1); // found by onlyReturnExisting, not re-registered
            Assert.Equal(accountKeyBefore, File.ReadAllBytes(accountKeyPath)); // account key bytes never changed
        }
        finally
        {
            service.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertThrowsRefused(int port)
    {
        var connected = false;
        try
        {
            using var tcp = new TcpClient();
            connected = tcp.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(3)) && tcp.Connected;
        }
        catch (SocketException)
        {
            connected = false; // connection refused — the expected posture after Stop()
        }
        catch (AggregateException ex) when (ex.InnerException is SocketException)
        {
            connected = false; // the refusal surfaces wrapped through Task.Wait
        }

        Assert.False(connected, $"port {port} still accepts connections after Stop()");
    }

    private static TlsService Build(string dir, MockAcme mock)
    {
        var service = new TlsService(new TlsServiceOptions
        {
            DataDir = dir,
            AcmeDirectoryUrl = new Uri(MockAcme.DirectoryUrl),
            Email = "ops@example.test",
            HttpsPort = 0,
            HttpPort = 0,
            HttpMessageHandlerFactory = _ => mock.Handler(),
            InitialRetryBackoff = TimeSpan.FromMilliseconds(300), // tests shrink the minutes-scale ladder; production default stays
        });
        mock.ChallengeFetchPort = () => service.PublicHttpPort;
        return service;
    }
}
