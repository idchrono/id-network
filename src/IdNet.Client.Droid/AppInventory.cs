using Android.Content;
using IdNet.Client.App;

namespace IdNet.Client.Droid;

/// <summary>The Android <see cref="IAppInventory"/> (plan android-web-ui-parity task 09): every launcher-visible package with its
/// display label, exactly what the old AppPickerActivity listed — same PackageManager query (<c>ACTION_MAIN</c> +
/// <c>CATEGORY_LAUNCHER</c>, no QUERY_ALL_PACKAGES permission needed), same per-package dedupe across launch aliases. Order is
/// stable by construction: label first (case-insensitive, like the picker), package as tiebreaker.</summary>
public sealed class PackageManagerAppInventory(Context context) : IAppInventory
{
    private readonly Context _context = context.ApplicationContext ?? context; // application context outlives any activity shell

    public IReadOnlyList<LaunchableApp> ListApps()
    {
        var pm = _context.PackageManager!;
        var byPackage = new Dictionary<string, string>(); // package -> label (a package may expose several launch aliases)
        foreach (var ri in pm.QueryIntentActivities(new Intent(Intent.ActionMain).AddCategory(Intent.CategoryLauncher), 0L) ?? [])
        {
            if (ri.ActivityInfo?.PackageName is { Length: > 0 } pkg)
            {
                byPackage[pkg] = ri.LoadLabel(pm)?.ToString() ?? pkg;
            }
        }

        return [.. byPackage.Select(kv => new LaunchableApp(kv.Value, kv.Key))
                            .OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(a => a.Package, StringComparer.Ordinal)];
    }
}
