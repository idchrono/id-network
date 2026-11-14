using IdNet.Core.Coordination;
using IdNet.Server.Proxy;

namespace IdNet.Server;

/// <summary>Host wiring for a client identity rotation (#197): the join-link re-issue that replaces an already-connected
/// device's identity raises <see cref="ClientStore.ClientIdentityRotated"/> after the new keypair is persisted, and the
/// superseded identity must stop being live at that instant — its session is evicted (its next handshake is refused as an
/// unknown key) and node-id-keyed state follows it to the new identity. A named seam instead of two lambdas in Program so
/// the production behavior is testable against a real store, server and <see cref="ProxyService"/>.</summary>
public static class ClientIdentityRotation
{
    /// <summary>Subscribes to the store's rotation event. <paramref name="evictMember"/> is the coordination server's
    /// eviction (the revoke path's call); <paramref name="proxy"/> may be null (the proxy is always constructed in
    /// production, but the seam stays optional like the rest of the web wiring). <paramref name="log"/> receives one
    /// leveled line per rotation; null = silent.</summary>
    public static void Wire(ClientStore clients, Action<string> evictMember, ProxyService? proxy, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(evictMember);

        clients.ClientIdentityRotated += e =>
        {
            evictMember(e.OldNodeIdHex); // the superseded identity's live session — dropped now, refused on its next attempt
            var migrated = proxy?.ReplaceAllowedDeviceNodeId(e.OldNodeIdHex, e.NewNodeIdHex) == true;
            log?.Invoke($"[mesh] client {e.ClientId} ({Short(e.OldNodeIdHex)}) identity replaced — live session evicted{(migrated ? ", proxy allow-list migrated" : "")}");
        };
    }

    private static string Short(string nodeIdHex) => nodeIdHex[..Math.Min(8, nodeIdHex.Length)];
}
