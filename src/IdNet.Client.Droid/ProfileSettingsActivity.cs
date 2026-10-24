using Android.App;
using Android.Content;
using IdNet.Core.Coordination;
using Android.OS;
using Android.Text;
using Android.Widget;
using System.Text.Json;

namespace IdNet.Client.Droid;

[Activity(Label = "Profiles", Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class ProfileSettingsActivity : Activity
{
    private const int FilePickRequest = 2;
    private const int EditProfileRequest = 3;

    private List<Profile> _profiles = [];
    private ArrayAdapter<string> _adapter = null!;
    private ListView _list = null!;
    private TextView _hint = null!;
    private EditText _localSubnetsEdit = null!;
    private int _active;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        (_profiles, _active) = ProfileStore.Load(this);

        var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
        col.SetPadding(32, 96, 32, 128);

        var title = new TextView(this) { TextSize = 20f } ; title.Text = "Profiles";
        col.AddView(title);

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
        _adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleListItemSingleChoice, new List<string>());
        _list.Adapter = _adapter;
        _list.ChoiceMode = ChoiceMode.Single;
        _list.ItemClick += (_, e) => { SetActive(e.Position); };
        col.AddView(_list, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0) { Weight = 1 });

        // Machine-local routing setting — NOT per profile: the LAN-bypass subnets apply to every connection from this phone.
        var lsTitle = new TextView(this) { TextSize = 16f }; lsTitle.Text = "Local subnets";
        col.AddView(lsTitle, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent) { TopMargin = 24 });

        _localSubnetsEdit = new EditText(this) { Hint = "e.g. 192.168.1.0/24" };
        col.AddView(_localSubnetsEdit);

        var lsHint = new TextView(this) { TextSize = 11f, Text = "Comma-separated CIDRs that stay on this phone's own network even in full-tunnel mode (LAN, printer…). A device setting — applies to every profile." };
        col.AddView(lsHint);

        var lsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        AddButton(lsRow, "Save subnets", (_, _) => SaveLocalSubnets());
        col.AddView(lsRow);

        _localSubnetsEdit.Text = string.Join(", ", ProfileStore.LoadConnectionSettings(this).LocalSubnets);

        var scroll = new ScrollView(this) { FillViewport = true }; // the list + local-subnet block must never clip on small screens
        scroll.AddView(col);
        SetContentView(scroll);
        Refresh();
    }

    private void SaveLocalSubnets()
    {
        var list = (_localSubnetsEdit.Text?.ToString() ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var settings = ProfileStore.LoadConnectionSettings(this);
        ProfileStore.SaveConnectionSettings(this, settings with { LocalSubnets = list });
        AppLog.Info($"local subnets: {(list.Count == 0 ? "cleared" : string.Join(", ", list))}");
        Toast.MakeText(this, $"local subnets saved ({list.Count})", ToastLength.Short)?.Show();
    }

    private string[] DisplayNames()
    {
        var names = new List<string>();
        foreach (var p in _profiles) names.Add($"{p.Name}   ·   {p.Host}:{p.TcpPort}");
        return [.. names];
    }

    private void Refresh()
    {
        _adapter.Clear(); foreach (var n in DisplayNames()) _adapter.Add(n);
        if (_active >= 0 && _active < _adapter.Count) _list.SetItemChecked(_active, true);

        var p = _active < _profiles.Count ? _profiles[_active] : null;
        _hint.Text = p is null ? "no profiles yet — press New or Import" : $"tap a profile to connect with it · active: {p.Name}";
    }

    private void SetActive(int index)
    {
        _active = index;
        ProfileStore.Save(this, _profiles, _active);
        Refresh();
        if (_active < _profiles.Count)
            Toast.MakeText(this, $"active: {_profiles[_active].Name}", ToastLength.Short)?.Show();
    }

    private void NewProfile()
    {
        var input = new EditText(this) { Hint = "e.g. home-vps", InputType = InputTypes.ClassText };
        var dlg = new AlertDialog.Builder(this);
        dlg.SetTitle("New profile"); dlg.SetView(input);
        dlg.SetPositiveButton("Add", (_, _) =>
            {
                if (input.Text?.Trim() is not ({ Length: > 0 } name)) return;
                var unique = ProfileStore.UniqueName(_profiles, name);
                _profiles.Add(new Profile { Name = unique });
                ProfileStore.Save(this, _profiles, _active);
                Refresh();
                OpenEditor(_profiles.Count - 1);
            });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void ImportConfig()
    {
        var pick = new Intent(Intent.ActionOpenDocument)!;
        pick.AddCategory(Intent.CategoryOpenable);
        pick.SetType("*/*");
        pick.PutExtra(Intent.ExtraMimeTypes, ["application/json", "text/plain", "text/json"]);
        try { StartActivityForResult(pick, FilePickRequest); }
        catch (Exception ex) { AppLog.Error($"file picker error: {ex}"); Toast.MakeText(this, "no file picker available", ToastLength.Long)?.Show(); }
    }

    private void ImportFromUri(global::Android.Net.Uri uri)
    {
        string json;
        try
        {
            using var stream = ContentResolver!.OpenInputStream(uri)!;
            json = new System.IO.StreamReader(stream).ReadToEnd();
        }
        catch (Exception ex)
        {
            AppLog.Error($"config import error: {ex}");
            Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show();
            return;
        }
        _ = Task.Run(() =>
        {
            ClientConfig cfg;
            try { cfg = ClientConfig.Parse(json); }
            catch (Exception ex) { AppLog.Error($"config import error: {ex}"); RunOnUiThread(() => Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show()); return; }
            var imp = ProfileImport.FromConfig(this, _profiles, cfg);
            RunOnUiThread(() => ApplyImport(imp));
        });
    }

    private void PasteLink()
    {
        var clip = (GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager)
            ?.PrimaryClip?.GetItemAt(0)?.CoerceToText(this)?.Trim();
        var input = new EditText(this) { InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine };
        if (clip is not null) input.Text = clip;
        var dlg = new AlertDialog.Builder(this);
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
                ? await ClientConfig.FetchAsync(value)
                : ClientConfig.Parse(value);
        }
        catch (Exception ex)
        {
            AppLog.Error($"paste import: {ex.Message}");
            Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show();
            return;
        }
        var imp = await Task.Run(() => ProfileImport.FromConfig(this, _profiles, cfg));
        ApplyImport(imp);
    }

    private void ApplyImport(ProfileImport imp)
    {
        if (imp.Error is not null)
        {
            AppLog.Error($"import: {imp.Error}");
            Toast.MakeText(this, imp.Error, ToastLength.Long)?.Show();
            return;
        }
        _active = imp.Index;
        Refresh();
        Toast.MakeText(this, $"'{imp.Profile!.Name}' imported — press Connect on the main screen", ToastLength.Long)?.Show();
    }

    private int _editTarget;

    private void OpenEditor(int index)
    {
        if (index < 0 || index >= _profiles.Count) return;
        _editTarget = index;
        var i = new Intent(this, typeof(ProfileEditActivity));
        i.PutExtra(ProfileEditActivity.ExtraProfileJson, JsonSerializer.Serialize(_profiles[index]));
        StartActivityForResult(i, EditProfileRequest);
    }

    private void ConfirmDelete(int index)
    {
        if (index < 0 || index >= _profiles.Count) return;
        if (_profiles.Count <= 1) { Toast.MakeText(this, "cannot delete the last profile", ToastLength.Short)?.Show(); return; }
        var dlg = new AlertDialog.Builder(this);
        dlg.SetTitle($"Delete profile '{_profiles[index].Name}'?");
        dlg.SetMessage("The saved configuration will be removed from this phone.");
        dlg.SetPositiveButton("Delete", (_, _) => DeleteAt(index));
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void DeleteAt(int index)
    {
        _profiles.RemoveAt(index);
        if (_active >= _profiles.Count) _active = _profiles.Count - 1;
        ProfileStore.Save(this, _profiles, _active);
        Refresh();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (resultCode != Result.Ok || data is null) return;

        switch (requestCode)
        {
            case EditProfileRequest:
                if (data.GetBooleanExtra("delete", false)) DeleteAt(_editTarget);
                else if (data.GetStringExtra(ProfileEditActivity.ExtraProfileJson) is string json && JsonSerializer.Deserialize<Profile>(json) is Profile updated)
                    ApplyEdited(updated, _editTarget);
                break;
            case FilePickRequest:
                ImportFromUri(data.Data!);
                break;
        }
    }

    private void ApplyEdited(Profile updated, int idx)
    {
        if (idx < 0 || idx >= _profiles.Count) return;
        var oldName = _profiles[idx].Name;
        if (updated.Name != oldName && _profiles.Any(p => p.Name == updated.Name)) updated = updated with { Name = ProfileStore.UniqueName(_profiles, updated.Name) };
        _profiles[idx] = updated;
        ProfileStore.Save(this, _profiles, _active);
        Refresh();
    }

    private void AddButton(LinearLayout row, string text, EventHandler handler)
    {
        var b = new Button(this) { Text = text };
        b.Click += handler;
        row.AddView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));
        return;
    }
}
