using Android.Content;
using IdNet.Client.App;
using IdNet.Client.Web.Api;

namespace IdNet.Client.Droid;

/// <summary>The Android <see cref="IClientUpdateHost"/> (plan android-web-ui-parity task 09): the standard updates contract served
/// from the APK update flow instead of desktop's download + self-replace pipeline. GET mirrors <c>UpdateFlow</c>'s state in the exact
/// wire shape UpdatesCard renders (offer = the announcement's "android" artifact, error = last download/install failure); POST run
/// stages the verified APK (waiting out a pre-download still in flight, retrying a failed one) and hands it to the system package
/// installer — the user confirms in the OS dialog, the process dies on replace, and desired-state restoration handles the restart.
/// Desktop registers nothing and keeps its byte-identical pipeline.</summary>
public sealed class ApkUpdateHost : IClientUpdateHost
{
    /// <summary>Wall-clock budget a single press waits for staging (download + hash verify) before answering — same as UpdateFlow's own client timeout.</summary>
    private static readonly TimeSpan StageBudget = TimeSpan.FromMinutes(11); // slightly over UpdateFlow's 10-minute download budget so ITS error wins a slow-fail race

    public object GetSnapshot(DesktopApp app)
    {
        var s = UpdateFlow.Current();
        var source = app.UpdateSettings.Source; // the single announcement-fed update source (plan #53) — same projection as desktop's UpdatesApi.Snapshot
        return new
        {
            currentVersion = app.Updates.CurrentVersion,   // same build stamp desktop reports (ApkUpdate compares offers against it)
            latestVersion = app.Updates.LatestVersion,     // UpdateService tracks announced stamps regardless of RID — "server latest" works identically here
            state = s.Error is not null ? "error" : s.Offer is not null ? "update-available" : "up-to-date",
            version = s.Offer?.Version,                    // offer fields survive an Error exactly like desktop's snapshot — retry stays visible
            url = s.Offer?.Url,
            error = s.Error,                               // includes install-session failures reported through ReportInstall
            autoUpdate = app.IsAutoUpdateEnabled,          // the file/CLI/env precedence is shared; on Android "auto" means pre-download + persistent prompt
            source,                                        // the single update source (omitted with none) — same projection as desktop's UpdatesApi.Snapshot (plan #53)
            sourceInsecure = source?.StartsWith("http://", StringComparison.Ordinal), // nullable on purpose: only rides with a source
        };
    }

    public async Task<ApiResponse> RunAsync(DesktopApp app)
    {
        if (UpdateFlow.Current().Offer is null)
        {
            return ApiResponse.Err("no update available — nothing to apply", ApiStatus.Conflict); // mirrors desktop's wording for the same situation
        }

        var staged = UpdateFlow.StagedApkForInstall();
        if (staged is null)
        {
            UpdateFlow.EnsureDownloading(); // pre-download still running → wait it out; a failed run → retry now (the resume-path behavior, driven by the press)
            staged = await WaitForStagedAsync().ConfigureAwait(false);
        }

        if (staged is null)
        {
            var err = UpdateFlow.Current().Error;
            return ApiResponse.Err(err ?? "the APK download did not finish in time — keep the tunnel up and try again", ApiStatus.BadGateway);
        }

        ApkInstaller.Install(PickContext(), staged); // opens the system install prompt (or the unknown-sources settings page with an actionable message)
        AppLog.Info($"update: install flow started for {Path.GetFileName(staged)} via the updates surface");
        return ApiResponse.Ok(new { ok = true }); // same shape as desktop; the SPA's restart overlay ends when this process dies on replace
    }

    public IDisposable SubscribeChanged(Action onChanged)
    {
        UpdateFlow.Changed += onChanged; // fires from control/download threads — EventBridge marshals frames to the UI thread
        return new Subscription(() => UpdateFlow.Changed -= onChanged);
    }

    /// <summary>Waits until a verified APK is staged or the current run fails; null on failure/budget exhaustion.</summary>
    private static async Task<string?> WaitForStagedAsync()
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            var s = UpdateFlow.Current();
            if (s.StagedApkPath is { } p && File.Exists(p))
            {
                tcs.TrySetResult(p);
            }
            else if (!s.Downloading && s.Error is not null)
            {
                tcs.TrySetResult(null); // a settled failed run — waiting longer changes nothing
            }
        }

        UpdateFlow.Changed += OnChanged;
        try
        {
            OnChanged(); // settle immediately if state moved between the caller's check and this subscription
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(StageBudget)).ConfigureAwait(false);
            return finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
        }
        finally
        {
            UpdateFlow.Changed -= OnChanged;
        }
    }

    /// <summary>The live shell activity when one stands (best UX: settings/installer open inside our task), else the application context.</summary>
    private static Context PickContext() => ApiDispatcher.ShellContext ?? global::Android.App.Application.Context;

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
