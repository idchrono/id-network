namespace IdNet.Client.Droid;

/// <summary>Spec #337: the reason Android answers to the network-settings reset capability — the remedy is desktop-only
/// because the VpnService owns the tunnel's routes, so there is no host routing/firewall state for a web action to
/// drain here. Deliberately carries no Android types so it links into the host test suite (the ApkUpdate.cs /
/// JoinConfirm.cs pattern); <c>AndroidPlatform</c> returns the sentence verbatim.</summary>
public static class NetworkResetWhy
{
    /// <summary>The capability sentence the web action shows instead of a button on a phone.</summary>
    public const string DesktopOnly = "network settings reset is desktop-only — VpnService owns the tunnel routes";
}
