using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;

namespace IdNet.Tests;

/// <summary>The single test construction path for <see cref="DesktopApp"/> and <see cref="Engine"/>: requests an
/// OS-assigned ephemeral resolver port (0) by default so concurrent test processes and worktrees never collide on the
/// production <see cref="Engine.LocalDnsPort"/> (15353). Tests read the actual bound port from the live engine
/// (<see cref="Engine.LocalResolverPort"/>, <see cref="Engine.DnsStatus"/>, or the platform's recorded redirect port).
/// The source-guard test rejects direct construction outside this helper.</summary>
internal static class TestClientApp
{
    internal static DesktopApp Create(string? profilesPath = null, string? statsPath = null,
        string? routingPath = null, IClientPlatform? platform = null,
        string? updateSettingsPath = null, string? connectionStatePath = null, Func<int, TimeSpan>? desiredReconnectBackoff = null,
        TimeSpan? updateCheckInterval = null, Func<string, Task<string?>>? manifestFetcher = null,
        Func<Task>? offMeshChecker = null, int resolverBindPort = 0) =>
        DesktopApp.CreateForTests(profilesPath, statsPath, routingPath, platform, updateSettingsPath, connectionStatePath,
            desiredReconnectBackoff, updateCheckInterval, manifestFetcher, offMeshChecker, resolverBindPort);

    internal static Engine CreateEngine(IClientPlatform platform, int resolverBindPort = 0) =>
        new(platform, resolverBindPort);

    /// <summary>Constructs through the PUBLIC production constructor (ResolverBindPort = Engine.LocalDnsPort) — for the
    /// test that pins the production default without bypassing the helper guard.</summary>
    internal static Engine CreateProductionEngine(IClientPlatform platform) => new(platform);

    /// <summary>Constructs through the PUBLIC production DesktopApp constructor (Engine requests Engine.LocalDnsPort).</summary>
    internal static DesktopApp CreateProduction(string profilesPath, IClientPlatform platform) =>
        new(profilesPath, statsPath: profilesPath + "-stats.json", routingPath: profilesPath + "-routing.json",
            platform: platform, updateSettingsPath: profilesPath + "-update-settings.json",
            connectionStatePath: profilesPath + "-connection-state.json",
            manifestFetcher: _ => Task.FromResult<string?>(null));
}
