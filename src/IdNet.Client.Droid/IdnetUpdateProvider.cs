using Android.Content;
using Android.Database;

namespace IdNet.Client.Droid;

/// <summary>Serves the downloaded update APK as a content:// URI for the system package installer. The installer
/// requires a URI with granted read permission — a file:// URI is rejected (FileUriExposedException since API 24)
/// — and the project deliberately stays AndroidX-free (framework APIs only), so this is a minimal in-house
/// stand-in for androidx.core.content.FileProvider scoped to exactly one file: the one in <c>File</c>, which the
/// VPN service points it at before launching the installer. The provider is not exported; the activity grants
/// temporary read permission per install intent. Write methods exist only because ContentProvider declares them
/// abstract — this provider serves exactly one read-only file.</summary>
[ContentProvider([IdnetUpdateProvider.Authority], Exported = false, GrantUriPermissions = true)]
public sealed class IdnetUpdateProvider : ContentProvider
{
    // Both constants bind to the pure spec in ApkUpdate (host-tested) — authority and MIME can never drift from what the install intent declares.
    public const string Authority = ApkUpdate.ProviderAuthority;
    public const string ApkMimeType = ApkUpdate.ApkMimeType;

    /// <summary>Absolute path of the single file this provider serves (the downloaded APK). Set by the VPN
    /// service right before the install intent goes out; the system instantiates the provider lazily in our own
    /// process, so the static is visible to it.</summary>
    public static string? File;

    public override bool OnCreate() => true;

    /// <summary>URI -> the one known file. Anything else is a 404: this provider exists to hand ONE artifact to
    /// the installer, not to be a file browser (and a path traversal through it would be pointless and unsafe).</summary>
    private string Resolve(Android.Net.Uri uri)
    {
        var f = File;
        var name = uri.LastPathSegment;
        if (f is null || !string.Equals(name, Path.GetFileName(f), StringComparison.Ordinal))
            throw new FileNotFoundException("not the served file");
        return f;
    }

    // The package installer may enumerate via a cursor (display name, size) before opening the stream.
    // Column names are literals: the binding has no CursorItemColumns/OpenableColumns constants.
    public override ICursor? Query(Android.Net.Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder)
    {
        var fi = new Java.IO.File(Resolve(uri));
        if (!fi.Exists()) return null;
        var cur = new MatrixCursor(new[] { "_id", "_data", "_display_name", "display_name", "size" }, 1);
        cur.AddRow(new Java.Lang.Object[] { 0L, fi.Path!, fi.Name!, fi.Name!, fi.Length() });
        return cur;
    }

    public override Android.OS.ParcelFileDescriptor OpenFile(Android.Net.Uri uri, string mode) =>
        Android.OS.ParcelFileDescriptor.Open(new Java.IO.File(Resolve(uri)), Android.OS.ParcelFileDescriptor.ParseMode(mode)!)
            ?? throw new FileNotFoundException("open failed");

    public override string? GetType(Android.Net.Uri uri)
    {
        var f = File;
        return f is not null && string.Equals(uri.LastPathSegment, Path.GetFileName(f), StringComparison.Ordinal) ? ApkMimeType : null;
    }

    // ---- write methods: not a database, not a store — refuse loudly -------------------------

    public override Android.Net.Uri? Insert(Android.Net.Uri uri, ContentValues? values) =>
        throw new NotSupportedException("read-only provider");

    public override int Update(Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) =>
        throw new NotSupportedException("read-only provider");

    public override int Delete(Android.Net.Uri uri, string? selection, string[]? selectionArgs) =>
        throw new NotSupportedException("read-only provider");
}
