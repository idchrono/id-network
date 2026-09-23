using Android.App;
using Android.Content;
using Android.OS;
using Android.Text;
using Android.Widget;
using System.Text.Json;
using IdNet.Core;

namespace IdNet.Droid;

[Activity(Label = "Profiles", Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class ProfileSettingsActivity : Activity
{
    private const int FilePickRequest = 2;
    private const int EditProfileRequest = 3;

    private List<Profile> _profiles = [];
    private List<ChainProfile> _chains = [];
    private ArrayAdapter<string> _adapter = null!;
    private ListView _list = null!;
    private TextView _hint = null!;
    private int _active;
    private int _activeChain = -1;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        (_profiles, _active, _chains, _activeChain) = ProfileStore.Load(this);

        var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
        col.SetPadding(32, 96, 32, 16);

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

        var chainTitle = new TextView(this) { TextSize = 20f }; chainTitle.Text = "Chains";
        var chainTopLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent);
        chainTopLp.TopMargin = 24; col.AddView(chainTitle, chainTopLp);

        var chainRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var chainRowLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent);
        chainRowLp.TopMargin = 8; col.AddView(chainRow, chainRowLp);
        AddButton(chainRow, "New Chain", (_, _) => ShowChainDialog());
        AddButton(chainRow, "Edit Chain", (_, _) => EditChain());
        AddButton(chainRow, "Delete Chain", (_, _) => ConfirmDeleteChain());

        _hint = new TextView(this) { TextSize = 13f };
        col.AddView(_hint);

        _list = new ListView(this);
        _adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleListItemSingleChoice, new List<string>());
        _list.Adapter = _adapter;
        _list.ChoiceMode = ChoiceMode.Single;
        _list.ItemClick += (_, e) => { SetActive(e.Position); };
        col.AddView(_list, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0) { Weight = 1 });

        SetContentView(col);
        Refresh();
    }

    private string[] DisplayNames()
    {
        var names = new List<string>();
        foreach (var p in _profiles) names.Add($"{p.Name}   ·   {p.Host}:{p.TcpPort}");
        foreach (var c in _chains) names.Add($"⛓ {c.Name}");
        return [.. names];
    }

    private void Refresh()
    {
        _adapter.Clear(); foreach (var n in DisplayNames()) _adapter.Add(n);
        var selIndex = _activeChain >= 0 ? _profiles.Count + _activeChain : _active;
        if (selIndex >= 0 && selIndex < _adapter.Count) _list.SetItemChecked(selIndex, true);

        if (_activeChain >= 0 && _activeChain < _chains.Count)
        {
            var c = _chains[_activeChain];
            var hop0Name = FindProfileName(c.ProfileIds.ElementAtOrDefault(0)) ?? "?";
            var hop1Name = FindProfileName(c.ProfileIds.ElementAtOrDefault(1)) ?? "?";
            _hint.Text = $"chain active: {c.Name} ({hop0Name} → {hop1Name})";
        }
        else
        {
            var p = _active < _profiles.Count ? _profiles[_active] : null;
            _hint.Text = p is null ? "no profiles yet — press New or Import" : $"tap a profile to connect with it · active: {p.Name}";
        }
    }

    private string? FindProfileName(string? profileId)
    {
        if (profileId is null) return null;
        for (int i = 0; i < _profiles.Count; i++)
            if (_profiles[i].ClientId == profileId || _profiles[i].NodeKeyHex == profileId) return _profiles[i].Name;
        return null;
    }

    private void SetActive(int index)
    {
        if (index < _profiles.Count)
        {
            _active = index;
            _activeChain = -1;
        }
        else
        {
            _activeChain = index - _profiles.Count;
        }
        ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
        Refresh();
        if (_activeChain >= 0 && _activeChain < _chains.Count)
            Toast.MakeText(this, $"active chain: {_chains[_activeChain].Name}", ToastLength.Short)?.Show();
        else if (_active < _profiles.Count)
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
                ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
                Refresh();
                OpenEditor(_profiles.Count - 1);
            });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void ShowChainDialog(ChainProfile? existing = null)
    {
        if (_profiles.Count < 2) { Toast.MakeText(this, "need at least 2 profiles to create a chain", ToastLength.Long)?.Show(); return; }

        var nameInput = new EditText(this) { Hint = "Chain name", InputType = InputTypes.ClassText };
        var hop0Spinner = new Spinner(this);
        var hop1Spinner = new Spinner(this);
        var profileNames = _profiles.Select(p => $"{p.Name} ({p.Host})").ToList();
        var adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, profileNames);
        adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        hop0Spinner.Adapter = adapter;
        hop1Spinner.Adapter = adapter;

        if (existing is not null)
        {
            nameInput.Text = existing.Name;
            for (int i = 0; i < _profiles.Count; i++)
            {
                if (_profiles[i].NodeKeyHex == existing.ProfileIds.ElementAtOrDefault(0)) hop0Spinner.SetSelection(i);
                if (_profiles[i].NodeKeyHex == existing.ProfileIds.ElementAtOrDefault(1)) hop1Spinner.SetSelection(i);
            }
        }
        else if (_profiles.Count > 1) hop1Spinner.SetSelection(1);

        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(32, 16, 32, 0);
        layout.AddView(new TextView(this) { Text = "Name:" });
        layout.AddView(nameInput);
        layout.AddView(new TextView(this) { Text = "Hop 0 (entry):" });
        layout.AddView(hop0Spinner);
        layout.AddView(new TextView(this) { Text = "Hop 1 (exit):" });
        layout.AddView(hop1Spinner);

        var dlg = new AlertDialog.Builder(this);
        dlg.SetTitle(existing is not null ? "Edit chain" : "New chain"); dlg.SetView(layout);
        dlg.SetPositiveButton(existing is not null ? "Save" : "Create", (_, _) =>
        {
            var name = nameInput.Text?.Trim();
            if (string.IsNullOrWhiteSpace(name)) { Toast.MakeText(this, "name is required", ToastLength.Short)?.Show(); return; }
            var hop0Idx = hop0Spinner.SelectedItemPosition;
            var hop1Idx = hop1Spinner.SelectedItemPosition;
            if (hop0Idx == hop1Idx) { Toast.MakeText(this, "hop 0 and hop 1 must be different profiles", ToastLength.Long)?.Show(); return; }

            if (existing is not null)
            {
                var idx = _chains.IndexOf(existing);
                if (idx >= 0)
                {
                    _chains[idx] = existing with { Name = name, ProfileIds = [_profiles[hop0Idx].NodeKeyHex, _profiles[hop1Idx].NodeKeyHex] };
                    ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
                    Refresh();
                    Toast.MakeText(this, $"chain '{name}' updated", ToastLength.Short)?.Show();
                }
            }
            else
            {
                var chain = new ChainProfile
                {
                    Name = name,
                    ProfileIds = [_profiles[hop0Idx].NodeKeyHex, _profiles[hop1Idx].NodeKeyHex]
                };
                _chains.Add(chain);
                _activeChain = _chains.Count - 1;
                ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
                Refresh();
                Toast.MakeText(this, $"chain '{name}' created", ToastLength.Short)?.Show();
            }
        });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void EditChain()
    {
        if (_activeChain < 0 || _activeChain >= _chains.Count) { Toast.MakeText(this, "select a chain first", ToastLength.Short)?.Show(); return; }
        ShowChainDialog(_chains[_activeChain]);
    }

    private void ConfirmDeleteChain()
    {
        if (_activeChain < 0 || _activeChain >= _chains.Count) { Toast.MakeText(this, "select a chain first", ToastLength.Short)?.Show(); return; }
        var chain = _chains[_activeChain];
        var dlg = new AlertDialog.Builder(this);
        dlg.SetTitle($"Delete chain '{chain.Name}'?");
        dlg.SetMessage("The chain configuration will be removed. Profiles are not affected.");
        dlg.SetPositiveButton("Delete", (_, _) =>
        {
            _chains.RemoveAt(_activeChain);
            _activeChain = -1;
            ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
            Refresh();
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
        catch (Exception ex) { AppLog.Add($"file picker error: {ex}"); Toast.MakeText(this, "no file picker available", ToastLength.Long)?.Show(); }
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
            AppLog.Add($"config import error: {ex}");
            Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show();
            return;
        }
        _ = Task.Run(() =>
        {
            ClientConfig cfg;
            try { cfg = ClientConfig.Parse(json); }
            catch (Exception ex) { AppLog.Add($"config import error: {ex}"); RunOnUiThread(() => Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show()); return; }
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
            AppLog.Add($"paste import: {ex.Message}");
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
            AppLog.Add($"import: {imp.Error}");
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
        ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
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
        ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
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
