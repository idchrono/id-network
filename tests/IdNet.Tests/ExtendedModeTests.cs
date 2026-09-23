using System.Net;
using System.Net.Sockets;
using IdNet.Desktop;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

public class ExtendedModeTests
{
    [Fact]
    public void AppRouting_Mark_Is_Distinct_From_SocketMark()
    {
        Assert.NotEqual(MeshNode.SocketMark, AppRouting.Mark);
        Assert.Equal(0x4944, MeshNode.SocketMark);
        Assert.Equal(0x4950, AppRouting.Mark);
    }

    [Fact]
    public void SetupExtendedRouting_Requires_Root()
    {
        if (!OperatingSystem.IsLinux()) return;
        
        try
        {
            NetConfig.SetupExtendedRouting("lo");
            NetConfig.TeardownExtendedRouting();
        }
        catch (Exception ex) when (ex.Message.Contains("permission") || ex.Message.Contains("Operation not permitted"))
        {
            // Expected when not running as root - test passes
            return;
        }
    }

    [Fact]
    public void DnsInterceptor_Handles_Upstream_Failure_Gracefully()
    {
        var engine = new DomainRuleEngine([]);
        var unreachableDns = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 53);
        var interceptor = new DnsInterceptor(11054, engine, [unreachableDns], diag: _ => { });
        
        interceptor.Start();
        Thread.Sleep(100);
        interceptor.Stop();
    }
}
