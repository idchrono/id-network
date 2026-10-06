using Android.App;
using Android.Content;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using IdNet.Core;
using OperationCanceledException = System.OperationCanceledException;

namespace IdNet.Client.Droid;

/// <summary>The mesh peer panel (plan mesh-inter-device-access): every connected device with its overlay IP, DNS name
/// and liveness, plus copy actions (IP / DNS / SSH command) and a per-peer block/unblock quick toggle. Rules persist in
/// SharedPreferences through PeerAccessRules and take effect on the running tunnel immediately — no reconnect.</summary>
[Activity(Label = "Mesh peers", Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class PeerListActivity : Activity
{
    private const int RefreshMs = 5000; // presence changes are not pushed to activities on Android — poll while visible

    private LinearLayout _rows = null!;
    private TextView _empty = null!;
    private CancellationTokenSource? _pollCts;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(32, 96, 32, 128); // top clears status bar; bottom matches main window
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll);

        var title = new TextView(this) { TextSize = 20f }; title.Text = "Mesh peers";
        form.AddView(title);

        _empty = new TextView(this) { TextSize = 13f }; _empty.SetTextColor(Color.ParseColor("#7d8b99"));
        var emptyLp = Lp(LinearLayout.LayoutParams.MatchParent); emptyLp.TopMargin = 24;
        form.AddView(_empty, emptyLp);

        _rows = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var rowsLp = Lp(LinearLayout.LayoutParams.MatchParent); rowsLp.TopMargin = 16;
        form.AddView(_rows, rowsLp);

        var hint = new TextView(this) { TextSize = 11f }; hint.SetTextColor(Color.ParseColor("#7d8b99"));
        hint.Text = "SSH to a peer: ssh user@<dns name> (replace 'user'). Blocking drops direct traffic silently — full-tunnel exit routing is unaffected.";
        var hintLp = Lp(LinearLayout.LayoutParams.MatchParent); hintLp.TopMargin = 24;
        form.AddView(hint, hintLp);

        Refresh();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_pollCts is not null) return; // already polling (config change kept the task alive)
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && !IsFinishing && !IsDestroyed)
            {
                try { await Task.Delay(RefreshMs, cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                if (IsFinishing || IsDestroyed) return;
                RunOnUiThread(() => Refresh()); // row rebuilds must happen on the UI thread
            }
        }, cts.Token);
    }

    protected override void OnPause()
    {
        _pollCts?.Cancel();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _pollCts?.Dispose();
        base.OnDestroy();
    }

    private void Refresh()
    {
        var peers = IdNetVpnService.LivePeers;
        var rules = PeerAccessRules.Load(this);
        _rows.RemoveAllViews();
        if (peers.Count == 0)
        {
            _empty.Text = IdNetVpnService.TunnelUp ? "no other devices connected yet." : "connect first — the peer list is empty while no tunnel is up.";
            return;
        }

        foreach (var p in peers.OrderBy(x => string.IsNullOrEmpty(x.Name) ? 1 : 0).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            _rows.AddView(BuildRow(p, rules));
    }

    private View BuildRow(MeshPeer peer, List<PeerAccessRule> rules)
    {
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(0, 16, 0, 0);

        var line1 = new TextView(this) { TextSize = 15f };
        var onlineColor = peer.Online ? Color.ParseColor("#2e7d32") : Color.ParseColor("#9aa4af");
        line1.Text = (peer.Online ? "● " : "○ ") + (string.IsNullOrEmpty(peer.Name) ? ShortId(peer.NodeIdHex) : peer.Name);
        line1.SetTextColor(onlineColor);
        card.AddView(line1, Lp(LinearLayout.LayoutParams.MatchParent));

        var sub = new TextView(this) { TextSize = 12f }; sub.SetTextColor(Color.ParseColor("#7d8b99"));
        sub.Text = string.Join(" · ", new[] { peer.OverlayIp ?? "—", peer.DnsName }.Where(s => !string.IsNullOrEmpty(s)));
        card.AddView(sub, Lp(LinearLayout.LayoutParams.MatchParent));

        var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        if (!string.IsNullOrEmpty(peer.OverlayIp))
            actions.AddView(SmallButton("IP", () => CopyText(peer.OverlayIp!)));
        if (!string.IsNullOrEmpty(peer.DnsName))
            actions.AddView(SmallButton("DNS", () => CopyText(peer.DnsName!)));
        var sshTarget = peer.DnsName ?? peer.OverlayIp;
        if (!string.IsNullOrEmpty(sshTarget))
            actions.AddView(SmallButton("SSH", () => CopyText($"ssh user@{sshTarget}")));

        // The quick toggle keeps exactly one all-ports rule for the node (same semantics as the desktop web UI).
        var blocked = rules.Any(r => string.Equals(r.NodeId, peer.NodeIdHex, StringComparison.OrdinalIgnoreCase) && r.Action == PeerAccessAction.Block && (r.Ports is null || r.Ports.Count == 0));
        actions.AddView(SmallButton(blocked ? "Unblock" : "Block", () => TogglePeer(peer.NodeIdHex), blocked ? Color.ParseColor("#2e7d32") : Color.ParseColor("#c62828")));

        card.AddView(actions, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent) { TopMargin = 4 });
        return card;
    }

    private void TogglePeer(string nodeIdHex)
    {
        var rules = PeerAccessRules.Load(this);
        var wildcards = rules.Where(r => string.Equals(r.NodeId, nodeIdHex, StringComparison.OrdinalIgnoreCase) && (r.Ports is null || r.Ports.Count == 0)).ToList();
        var blocked = wildcards.Any(r => r.Action == PeerAccessAction.Block); // Block wins ties — deny on ambiguity

        if (wildcards.Count == 1)
        {
            var i = rules.IndexOf(wildcards[0]);
            if (i >= 0) rules[i] = wildcards[0] with { Action = blocked ? PeerAccessAction.Allow : PeerAccessAction.Block };
        }
        else
        {
            foreach (var r in wildcards) rules.Remove(r); // normalize a messy state down to at most one wildcard rule
            if (!blocked) rules.Add(new PeerAccessRule(Guid.NewGuid().ToString("N"), nodeIdHex, PeerAccessAction.Block)); // allow is the default — only materialize when blocking
        }

        PeerAccessRules.Save(this, rules);
        Toast.MakeText(this, blocked ? "peer unblocked" : "peer blocked (direct traffic)", ToastLength.Short)?.Show();
        Refresh();
    }

    private void CopyText(string text)
    {
        var cm = (ClipboardManager?)GetSystemService(ClipboardService);
        if (cm is null) return;
        cm.PrimaryClip = global::Android.Content.ClipData.NewPlainText("idnet", text);
        Toast.MakeText(this, "copied: " + text, ToastLength.Short)?.Show();
    }

    private Button SmallButton(string label, Action onClick, Color? textColor = null)
    {
        var b = new Button(this) { Text = label };
        if (textColor is not null) b.SetTextColor(textColor.Value);
        b.Click += (_, _) => onClick();
        return b;
    }

    private static string ShortId(string nodeIdHex) => nodeIdHex.Length > 8 ? nodeIdHex[..8] + "…" : nodeIdHex;

    private LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
