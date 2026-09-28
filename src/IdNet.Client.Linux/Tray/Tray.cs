using System.Runtime.InteropServices;

namespace IdNet.Client.Linux.Tray;

/// <summary>System tray icon via libappindicator3 (the StatusNotifier implementation most Linux desktops ship).
/// Entirely OPTIONAL: no library, no display, or any P/Invoke hiccup → the app runs without a tray (a headless
/// server never reaches this at all). The web UI is the primary interface; the tray is a convenience that mirrors
/// the Android client's persistent presence.</summary>
public sealed class Tray
{
    // ---- C ABI (resolved by name at load time, so the soname can vary across distros) ----
    private delegate nint NewIndicator([MarshalAs(UnmanagedType.LPStr)] string id, [MarshalAs(UnmanagedType.LPStr)] string icon, uint category);
    private delegate void SetStatus(nint ind, uint status);
    private delegate void SetLabel(nint ind, [MarshalAs(UnmanagedType.LPStr)] string label);
    private delegate void SetTitle(nint ind, [MarshalAs(UnmanagedType.LPStr)] string title);
    private delegate void SetIconFull(nint ind, [MarshalAs(UnmanagedType.LPStr)] string icon, [MarshalAs(UnmanagedType.LPStr)] string desc);
    private delegate void SetMenu(nint ind, nint menu);
    private delegate void UpdateMenu(nint ind);
    private delegate nint GtkMenuNew();
    private delegate nint GtkMenuItemNewWithLabel([MarshalAs(UnmanagedType.LPStr)] string label);
    private delegate void GtkMenuShellAppend(nint menu, nint child);
    private delegate void GtkShowAll(nint widget);
    private delegate void GtkMenuItemSetLabel(nint item, [MarshalAs(UnmanagedType.LPStr)] string label);
    private delegate nint GtkIconThemeGetDefault();
    private delegate bool GtkIconThemeHasIcon(nint theme, [MarshalAs(UnmanagedType.LPStr)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GCallback(nint instance, nint userData);
    private delegate void GSignalConnect(nint instance, [MarshalAs(UnmanagedType.LPStr)] string signal, GCallback handler, nint data);

    private static readonly string[] LibCandidates =
    [
        "libappindicator3.so.1",
        "libappindicator3.so",
        "libayatana-appindicator3.so.1",
    ];

    // app_indicator statuses
    private const uint StatusPassive = 0, StatusActive = 1, StatusAttention = 2;
    // app_indicator category: system (VPN/monitoring kind of thing)
    private const uint CategorySystem = 2;

    private readonly nint _ind, _menu, _toggleItem;
    // Delegates the GTK/GLib side keeps calling back into — they must outlive the Tray.
    private readonly GCallback _openCb, _toggleCb, _quitCb;
    private readonly SetStatus _setStatus;
    private readonly SetLabel _setLabel;
    private readonly GtkMenuItemSetLabel _itemSetLabel;
    private readonly UpdateMenu _updateMenu;
    private bool _disposed;

    /// <summary>Create the tray when a StatusNotifier library and a desktop are available.
    /// Returns false (tray = null) when unavailable — callers must not treat that as an error.</summary>
    public static bool TryCreate(string id, Action openUi, Action toggleConnect, Action quit, out Tray? tray)
    {
        tray = null;
        IntPtr? lib = null;
        foreach (var name in LibCandidates)
            if (NativeLibrary.TryLoad(name, out var h)) { lib = h; break; }
        if (lib is null) return false;

        try { tray = new Tray(id, lib.Value, openUi, toggleConnect, quit); return true; }
        catch (Exception e) { AppLog.Add($"tray: {e.Message} — continuing without a tray icon"); return false; }
    }

    private Tray(string id, IntPtr lib, Action openUi, Action toggleConnect, Action quit)
    {
        var newInd = Get<NewIndicator>(lib, "app_indicator_new");
        _setStatus = Get<SetStatus>(lib, "app_indicator_set_status");
        _setLabel = Get<SetLabel>(lib, "app_indicator_set_label");
        var setTitle = Get<SetTitle>(lib, "app_indicator_set_title");
        var setMenu = Get<SetMenu>(lib, "app_indicator_set_menu");
        _updateMenu = Get<UpdateMenu>(lib, "app_indicator_update_menu");
        var menuNew = Get<GtkMenuNew>(lib, "gtk_menu_new");
        var itemNew = Get<GtkMenuItemNewWithLabel>(lib, "gtk_menu_item_new_with_label");
        var append = Get<GtkMenuShellAppend>(lib, "gtk_menu_shell_append");
        var showAll = Get<GtkShowAll>(lib, "gtk_menu_show_all");
        _itemSetLabel = Get<GtkMenuItemSetLabel>(lib, "gtk_menu_item_set_label");
        var gconnect = Get<GSignalConnect>(lib, "g_signal_connect");

        _ind = newInd(id, PickIcon(lib), CategorySystem);
        _openCb = (_, _) => openUi();
        _toggleCb = (_, _) => toggleConnect();
        _quitCb = (_, _) => quit();

        _menu = menuNew();
        var openItem = itemNew("Open web UI");
        _toggleItem = itemNew("Connect");
        var quitItem = itemNew("Quit");
        append(_menu, openItem);
        append(_menu, _toggleItem);
        append(_menu, quitItem);
        gconnect(openItem, "activate", _openCb, 0);
        gconnect(_toggleItem, "activate", _toggleCb, 0);
        gconnect(quitItem, "activate", _quitCb, 0);
        showAll(_menu);
        setMenu(_ind, _menu);
        setTitle(_ind, "idnet");
        _setLabel(_ind, "idnet");
        _setStatus(_ind, StatusPassive); // idle until a tunnel is up
    }

    /// <summary>Mirror the tunnel state into the icon: label + status + the Connect/Disconnect menu entry.</summary>
    public void SetState(bool connected, bool error, string label)
    {
        if (_disposed) return;
        try
        {
            _itemSetLabel(_toggleItem, connected ? "Disconnect" : "Connect");
            _setLabel(_ind, label);
            _setStatus(_ind, error ? StatusAttention : connected ? StatusActive : StatusPassive);
            _updateMenu(_ind);
        }
        catch { /* the tray is decorative — never take the app down with it */ }
    }

    public void Dispose() => _disposed = true;

    /// <summary>First themed icon name that actually exists — a missing icon means a broken/empty tray slot.</summary>
    private static string PickIcon(IntPtr lib)
    {
        try
        {
            var getDefault = Get<GtkIconThemeGetDefault>(lib, "gtk_icon_theme_get_default");
            var hasIcon = Get<GtkIconThemeHasIcon>(lib, "gtk_icon_theme_has_icon");
            var theme = getDefault();
            foreach (var name in new[] { "network-vpn-symbolic", "network-vpn", "network-transmit-receive-symbolic", "network-wireless", "network-workgroup", "dialog-information" })
                if (theme != 0 && hasIcon(theme, name)) return name;
        }
        catch { /* fall through to the best-effort name */ }
        return "network-vpn";
    }

    private static T Get<T>(IntPtr lib, string exportName) where T : class
    {
        var ptr = NativeLibrary.GetExport(lib, exportName);
        if (ptr == 0) throw new EntryPointNotFoundException($"'{exportName}' not found in the tray library");
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }
}
