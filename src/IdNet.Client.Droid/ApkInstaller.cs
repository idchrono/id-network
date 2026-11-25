using Android.App;
using Android.Content;
using Android.Content.PM;
using IdNet.Core;

namespace IdNet.Client.Droid;

/// <summary>Installs the staged, hash-verified update APK through a <see cref="PackageInstaller"/> session — the supported self-update path since
/// API 29 deprecated ACTION_INSTALL_PACKAGE (whose intent could end in a silent no-op: no dialog, no error, nothing to log). A session reports
/// every outcome to <see cref="InstallResultReceiver"/>: the confirmation dialog to show, the user's cancel, or a concrete failure such as a
/// signing-key conflict. The user still confirms in the system dialog — no silent install exists here.</summary>
public static class ApkInstaller
{
    /// <summary>Starts installing <paramref name="apkPath"/>. Without the per-app "Install unknown apps" grant the session would be refused, so the
    /// settings page for exactly that toggle opens instead and the UI shows how to continue. The copy into the session runs off the UI thread.
    /// Takes any <see cref="Context"/> (plan android-web-ui-parity task 09: the SPA's Update press answers on the WebView interceptor
    /// thread against whatever shell context stands; a bare application context needs NEW_TASK to open the settings page).</summary>
    public static void Install(Context context, string apkPath)
    {
        var pm = context.PackageManager!;
        if (!pm.CanRequestPackageInstalls())
        {
            UpdateFlow.ReportInstall("allow \"Install unknown apps\" for idnet in the settings page that just opened, then tap Retry");
            var settings = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources, Android.Net.Uri.Parse($"package:{context.PackageName}"));
            if (context is not Activity)
            {
                settings.AddFlags(ActivityFlags.NewTask); // no activity to host it — launch as its own task
            }

            context.StartActivity(settings);
            return;
        }

        var appContext = context.ApplicationContext!;
        _ = Task.Run(() =>
        {
            var installer = appContext.PackageManager!.PackageInstaller;
            int sessionId = -1;
            try
            {
                var sp = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
                sp.SetAppPackageName(context.PackageName);
                sessionId = installer.CreateSession(sp);
                using var session = installer.OpenSession(sessionId);
                var length = new FileInfo(apkPath).Length;
                using (var input = File.OpenRead(apkPath))
                using (var output = session.OpenWrite("base.apk", 0, length))
                {
                    input.CopyTo(output);
                    session.Fsync(output);
                }

                // Explicit component + FLAG_MUTABLE: the installer fills the status extras into this intent, and Android 14 forbids mutable implicit ones.
                var result = new Intent(appContext, typeof(InstallResultReceiver));
                var pending = PendingIntent.GetBroadcast(appContext, sessionId, result, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Mutable)!;
                session.Commit(pending.IntentSender);
                AppLog.Info($"update: install session {sessionId} committed for {Path.GetFileName(apkPath)} — waiting for the system");
                UpdateFlow.ReportInstall(null);
            }
            catch (Exception ex)
            {
                if (sessionId >= 0)
                {
                    try { installer.AbandonSession(sessionId); } catch { /* best effort */ }
                }

                UpdateFlow.ReportInstall($"could not start the installer: {ex.Message}");
            }
        });
    }
}

/// <summary>Receives the install session's status: launches the system confirmation dialog on PENDING_USER_ACTION and surfaces any failure in the
/// update row. Not exported — only our own PendingIntent (filled in by the system installer) reaches it.</summary>
[BroadcastReceiver(Exported = false)]
public sealed class InstallResultReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }

        var status = intent.GetIntExtra(ApkUpdate.ExtraStatus, int.MinValue);
        var message = intent.GetStringExtra(ApkUpdate.ExtraStatusMessage);
        AppLog.Info($"update: install status {status}{(string.IsNullOrWhiteSpace(message) ? "" : $" ({message})")}");

        if (status == ApkUpdate.StatusPendingUserAction)
        {
            var confirm = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent.GetParcelableExtra(ApkUpdate.ExtraIntent, Java.Lang.Class.FromType(typeof(Intent))) as Intent
#pragma warning disable CA1422 // the typed overload above covers API 33+
                : intent.GetParcelableExtra(ApkUpdate.ExtraIntent) as Intent;
#pragma warning restore CA1422
            if (confirm is null)
            {
                UpdateFlow.ReportInstall("the installer asked for confirmation but sent no dialog — tap Retry");
                return;
            }

            confirm.AddFlags(ActivityFlags.NewTask); // started from a receiver context, not an activity
            context.StartActivity(confirm);
            return;
        }

        if (status == ApkUpdate.StatusFailureAborted)
        {
            AppLog.Info("update: install cancelled by the user — Install stays available");
        }

        UpdateFlow.ReportInstall(ApkUpdate.DescribeInstallFailure(status, message));
    }
}
