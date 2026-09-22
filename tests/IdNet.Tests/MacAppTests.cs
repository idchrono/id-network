using IdNet.Core;
using IdNet.Mac;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS client's app layer: one-time-config import (the config IS the credential), profile
/// roundtrips, and — importantly — that a connect attempt degrades to a readable error (never a crash) on a host
/// that cannot create a utun, so a service launched with a config stays up for the web UI to retry.</summary>
public class MacAppTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), "idnet-mac-test-" + Guid.NewGuid().ToString("N") + ".json");

    private static ClientConfig Cfg(string name = "mac-pc", string clientId = "c-1") => new()
    {
        Server = "192.0.2.50",
        TcpPort = 7443,
        UdpPort = 7443,
        PskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
        Stealth = true,
        Name = name,
        Network = "default",
        ClientId = clientId,
        NodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant(),
    };

    [Fact]
    public void Import_Makes_The_Config_The_Active_Profile()
    {
        var path = TempPath();
        try
        {
            var app = new MacApp(path);
            var imported = app.ImportConfig(Cfg("mac-pc", "c-1").ToJson());
            Assert.Equal(imported.Id, app.GetActiveProfileId());
            Assert.Equal("192.0.2.50", imported.Host);
            Assert.True(imported.Stealth);
            // The config carries no DNS anymore (plan server-controlled-dns): the Mac keeps its own resolver
            // list (out of scope for the change), and an import starts it empty.
            Assert.Empty(imported.Dns);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reimport_Of_The_Same_Device_Updates_In_Place()
    {
        var path = TempPath();
        try
        {
            var app = new MacApp(path);
            var first = app.ImportConfig(Cfg("mac-pc", "c-1").ToJson());
            var second = app.ImportConfig(Cfg("mac-pc-2", "c-1").ToJson()); // same clientId, new display name
            Assert.Equal(first.Id, second.Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RequestConnect_With_An_Empty_Psk_Returns_A_Human_Error()
    {
        var path = TempPath();
        try
        {
            var app = new MacApp(path);
            var p = app.UpsertProfile(new Profile { Name = "x", Host = "192.0.2.1" }); // no PSK
            var err = app.RequestConnect(p);
            Assert.NotNull(err);
            Assert.Contains("PSK", err);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RequestConnect_On_A_NonMacos_Host_Returns_A_Utun_Error_Instead_Of_Crashing()
    {
        if (OperatingSystem.IsMacOS()) return; // the real utun path is only exercised on macOS (and as root)
        var path = TempPath();
        try
        {
            var app = new MacApp(path);
            var imported = app.ImportConfig(Cfg("mac-pc", "c-1").ToJson());
            var err = app.RequestConnect(imported);
            Assert.NotNull(err);
            Assert.Contains("utun", err, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }
}
