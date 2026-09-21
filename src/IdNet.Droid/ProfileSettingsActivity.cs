using Android.App;
using Android.Content;
using Android.OS;
using Android.Text;
using Android.Widget;
using System.Text.Json;
using IdNet.Core;

namespace IdNet.Droid;

/// <summary>All profile management in one friendly place: the list (tap = make active), plus New / Import / Edit / Delete.
/// Changes persist to ProfileStore immediately, so MainActivity just reloads them when it resumes.</summary>
[Activity(Label = "Profiles", Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class ProfileSettingsActivity : Activity
{
    private const int FilePickRequest = 2;
    private const int EditProfileRequest = 3;

    private List<Profile> _profiles = [];
    private ArrayAdapter<string> _adapter = null!;
    private ListView _list = null!;
    private TextView _hint = null!;
    private int _active; // index the main screen would connect with (persisted on every change)

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        (_profiles, _active) = ProfileStore.Load(this);

        var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
        col.SetPadding(32, 96, 32, 16); // top padding clears the status bar — controls under it swallow taps

        var title = new TextView(this) { TextSize = 20f } ; title.Text = "Profiles";
        col.AddView(title);

        // Actions sit on top — right under the heading, always reachable without scrolling past a long list.
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var lpRow = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent);
        lpRow.TopMargin = 16; col.AddView(row, lpRow);
        AddButton(row, "New", (_, _) => NewProfile());
        AddButton(row, "Import", (_, _) => ImportConfig());
        AddButton(row, "Paste", (_, _) => PasteLink());
        AddButton(row, "Edit", (_, _) => OpenEditor(_list.CheckedItemPosition >= 0 ? _list.CheckedItemPosition : _active));
        AddButton(row, "Delete", (_, _) => ConfirmDelete(_list.CheckedItemPosition >= 0 ? _list.CheckedItemPosition : _active));

        _hint = new TextView(this) { TextSize = 13f };
        col.AddView(_hint);

        _list = new ListView(this);
        _adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleListItemSingleChoice, new List<string>()); // mutable backing list — the string[] ctor wraps a fixed-size list and clear() would throw
        _list.Adapter = _adapter;
        _list.ChoiceMode = ChoiceMode.Single;
        _list.ItemClick += (_, e) => { SetActive(e.Position); };
        col.AddView(_list, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0) { Weight = 1 });

        SetContentView(col);
        Refresh();
    }

    private string[] DisplayNames() => _profiles.Select(p => $"{p.Name}   ·   {p.Host}:{p.TcpPort}").ToArray();

    private void Refresh()
    {
        _adapter.Clear(); foreach (var n in DisplayNames()) _adapter.Add(n); // rebuild rows from the current list
        if (_active < _profiles.Count) _list.SetItemChecked(_active, true);
        var p = _active < _profiles.Count ? _profiles[_active] : null;
        _hint.Text = p is null ? "no profiles yet — press New or Import" : $"tap a profile to connect with it · active: {p.Name}";
    }

    private void SetActive(int index)
    {
        if (index >= _profiles.Count) return;
        _active = index;
        ProfileStore.Save(this, _profiles, _active); // the main screen picks this up on resume
        Refresh();
        Toast.MakeText(this, $"active: {_profiles[index].Name}", ToastLength.Short)?.Show();
    }

    private void NewProfile()
    {
        var input = new EditText(this) { Hint = "e.g. home-vps", InputType = InputTypes.ClassText };
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle("New profile"); dlg.SetView(input);
        dlg.SetPositiveButton("Add", (_, _) =>
            {
                if (input.Text?.Trim() is not ({ Length: > 0 } name)) return; // positive callback runs on the UI thread after dismiss
                var unique = ProfileStore.UniqueName(_profiles, name);
                _profiles.Add(new Profile { Name = unique });
                ProfileStore.Save(this, _profiles, _active);
                Refresh();
                OpenEditor(_profiles.Count - 1); // a brand-new profile is empty — go straight into filling it in
            });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    /// <summary>Opens the system document picker (visual file browser) to choose a server-generated config JSON
    /// (the web UI's "Add device" — embeds the node key + network PSK). Kills manual hex-key retyping that caused
    /// most "MAC mismatch" failures.</summary>
    private void ImportConfig()
    {
        var pick = new Intent(Intent.ActionOpenDocument)!; // SAF: no storage permission needed, user picks explicitly
        pick.AddCategory(Intent.CategoryOpenable);
        pick.SetType("*/*"); // the concrete filter goes in ExtraMimeTypes — many providers report .json as application/octet-stream
        pick.PutExtra(Intent.ExtraMimeTypes, ["application/json", "text/plain", "text/json"]);
        try { StartActivityForResult(pick, FilePickRequest); }
        catch (Exception ex) { AppLog.Add($"file picker error: {ex}"); Toast.MakeText(this, "no file picker available", ToastLength.Long)?.Show(); } // rare: device without a SAF provider
    }

    private void ImportFromUri(global::Android.Net.Uri uri) // System.Uri vs Android.Net.Uri — both namespaces are imported
    {
        string json;
        try
        {
            using var stream = ContentResolver!.OpenInputStream(uri)!; // SAF content:// grant lives only for this read
            json = new System.IO.StreamReader(stream).ReadToEnd();
        }
        catch (Exception ex) // unreadable file — report, never crash the picker flow
        {
            AppLog.Add($"config import error: {ex}");
            Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show();
            return;
        }
        // Parse + import off the UI thread: the import's hostname fix does a DNS lookup.
        _ = Task.Run(() =>
        {
            ClientConfig cfg;
            try { cfg = ClientConfig.Parse(json); }
            catch (Exception ex) { AppLog.Add($"config import error: {ex}"); RunOnUiThread(() => Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show()); return; }
            var imp = ProfileImport.FromConfig(this, _profiles, cfg);
            RunOnUiThread(() => ApplyImport(imp));
        });
    }

    /// <summary>"Paste": a one-time link (…/join/…) or a raw config JSON typed/pasted (usually copied from a
    /// messenger) — the copy-paste twin of the file Import. A link is fetched (and thereby consumed) first; the
    /// import itself runs off the UI thread (the hostname fix inside it does a DNS lookup).</summary>
    private void PasteLink()
    {
        var clip = (GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager) // not the Android.Text one (IME)
            ?.PrimaryClip?.GetItemAt(0)?.CoerceToText(this)?.Trim();
        var input = new EditText(this) { InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine };
        if (clip is not null) input.Text = clip;
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle("Paste a one-time link or config JSON");
        dlg.SetView(input);
        dlg.SetPositiveButton("Import", (_, _) => _ = ImportPastedAsync(input.Text?.ToString()));
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private async Task ImportPastedAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { Toast.MakeText(this, "nothing to import", ToastLength.Short)?.Show(); return; }
        var value = text.Trim();
        ClientConfig cfg;
        try
        {
            cfg = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? await ClientConfig.FetchAsync(value) // the fetch consumes the one-time token on the server
                : ClientConfig.Parse(value);
        }
        catch (Exception ex) // bad url, 404 (expired/used), unreachable server, or malformed JSON
        {
            AppLog.Add($"paste import: {ex.Message}");
            Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show();
            return;
        }
        var imp = await Task.Run(() => ProfileImport.FromConfig(this, _profiles, cfg));
        ApplyImport(imp);
    }

    /// <summary>Shared tail of every import path (file / paste / deep link): make the new profile active,
    /// refresh, toast — or surface the import's error (e.g. an unresolvable hostname).</summary>
    private void ApplyImport(ProfileImport imp)
    {
        if (imp.Error is not null)
        {
            AppLog.Add($"import: {imp.Error}");
            Toast.MakeText(this, imp.Error, ToastLength.Long)?.Show();
            return;
        }
        _active = imp.Index;
        Refresh();
        Toast.MakeText(this, $"'{imp.Profile!.Name}' imported — press Connect on the main screen", ToastLength.Long)?.Show();
    }

    private int _editTarget; // which list slot the open editor belongs to — CheckedItemPosition alone is unreliable after New

    private void OpenEditor(int index)
    {
        if (index < 0 || index >= _profiles.Count) return;
        _editTarget = index;
        var i = new Intent(this, typeof(ProfileEditActivity));
        i.PutExtra(ProfileEditActivity.ExtraProfileJson, JsonSerializer.Serialize(_profiles[index])); // editor works on a copy; nothing changes until Save
        StartActivityForResult(i, EditProfileRequest);
    }

    private void ConfirmDelete(int index)
    {
        if (index < 0 || index >= _profiles.Count) return;
        if (_profiles.Count <= 1) { Toast.MakeText(this, "cannot delete the last profile", ToastLength.Short)?.Show(); return; }
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle($"Delete profile '{_profiles[index].Name}'?");
        dlg.SetMessage("The saved configuration will be removed from this phone.");
        dlg.SetPositiveButton("Delete", (_, _) => DeleteAt(index));
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void DeleteAt(int index)
    {
        _profiles.RemoveAt(index);
        if (_active >= _profiles.Count) _active = _profiles.Count - 1; // keep the persisted pointer inside the list
        ProfileStore.Save(this, _profiles, _active);
        Refresh(); // ListView redraws from the adapter — no stale rows left behind
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (resultCode != Result.Ok || data is null) return; // cancelled dialogs change nothing

        switch (requestCode)
        {
            case EditProfileRequest:
                if (data.GetBooleanExtra("delete", false)) DeleteAt(_editTarget);
                else if (data.GetStringExtra(ProfileEditActivity.ExtraProfileJson) is string json && JsonSerializer.Deserialize<Profile>(json) is Profile updated)
                    ApplyEdited(updated, _editTarget);
                break;
            case FilePickRequest:
                ImportFromUri(data.Data!); // SAF content:// grant lives only for this read
                break;
        }
    }

    private void ApplyEdited(Profile updated, int idx)
    {
        if (idx < 0 || idx >= _profiles.Count) return;
        var oldName = _profiles[idx].Name;
        if (updated.Name != oldName && _profiles.Any(p => p.Name == updated.Name)) updated = updated with { Name = ProfileStore.UniqueName(_profiles, updated.Name) }; // keep the list unambiguous
        _profiles[idx] = updated;
        ProfileStore.Save(this, _profiles, _active);
        Refresh();
    }

    private void AddButton(LinearLayout row, string text, EventHandler handler)
    {
        var b = new Button(this) { Text = text };
        b.Click += handler;
        row.AddView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f)); // equal-width friendly buttons
    }
}
