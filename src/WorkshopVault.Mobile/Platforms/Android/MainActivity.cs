using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidUri = Android.Net.Uri;

namespace WorkshopVault.Mobile;

[Activity(
    Theme = "@style/WorkshopVault.MainTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize
        | ConfigChanges.Orientation
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density)]
public sealed class MainActivity : MauiAppCompatActivity
{
#pragma warning disable CA1422 // OnActivityResult remains required for broad API 24+ SAF compatibility in MAUI Activities.
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (requestCode != SafPickerBridge.SafTreePickerRequestCode)
            return;

        if (resultCode == Result.Ok && data?.Data is { } treeUri)
        {
            var grantedFlags = data.Flags & (ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            if (grantedFlags == 0)
                grantedFlags = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;

            try
            {
                ContentResolver?.TakePersistableUriPermission(treeUri, grantedFlags);
            }
            catch (Java.Lang.SecurityException)
            {
                // Some OEM document providers deny persistable URI grants while honoring session grants.
            }

            SafPickerBridge.Complete(treeUri);
            return;
        }

        SafPickerBridge.Complete(null);
    }
#pragma warning restore CA1422
}

/// <summary>
/// Coordinates <see cref="Intent.ActionOpenDocumentTree"/> between <see cref="MainActivity"/> and async MAUI callers.
/// </summary>
internal static class SafPickerBridge
{
    internal const int SafTreePickerRequestCode = 0x5756;

    private static readonly object Gate = new();
    private static TaskCompletionSource<AndroidUri?>? _pendingTcs;

    public static async Task<AndroidUri?> PickTreeUriAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
            ?? throw new InvalidOperationException("当前没有可用的 Android 活动窗口。");

        var tcs = new TaskCompletionSource<AndroidUri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AndroidUri?>? previous;
        lock (Gate)
        {
            previous = _pendingTcs;
            _pendingTcs = tcs;
        }

        previous?.TrySetCanceled();

        using var reg = ct.Register(() =>
        {
            lock (Gate)
            {
                if (ReferenceEquals(_pendingTcs, tcs))
                    _pendingTcs = null;
            }
            tcs.TrySetCanceled(ct);
        });

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            try
            {
                using var intent = new Intent(Intent.ActionOpenDocumentTree);
                intent.AddFlags(
                    ActivityFlags.GrantReadUriPermission
                    | ActivityFlags.GrantWriteUriPermission
                    | ActivityFlags.GrantPersistableUriPermission
                    | ActivityFlags.GrantPrefixUriPermission);
#pragma warning disable CA1422
                activity.StartActivityForResult(intent, SafTreePickerRequestCode);
#pragma warning restore CA1422
            }
            catch (Exception ex)
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_pendingTcs, tcs))
                        _pendingTcs = null;
                }
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    internal static void Complete(AndroidUri? treeUri)
    {
        TaskCompletionSource<AndroidUri?>? tcs;
        lock (Gate)
        {
            tcs = _pendingTcs;
            _pendingTcs = null;
        }

        tcs?.TrySetResult(treeUri);
    }
}
