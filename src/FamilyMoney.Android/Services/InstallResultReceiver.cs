using Android.Content;
using Android.Content.PM;
using Android.OS;
using FamilyMoney.Updates;

// GetParcelableExtra(string) используется для совместимости с Android 23–32.
#pragma warning disable CA1422

namespace FamilyMoney.Android.Services;

/// <summary>
/// Результат PackageInstaller. Receiver объявлен в манифесте с exported=false;
/// PendingIntent создаётся приложением, поэтому система может его доставить.
/// </summary>
[BroadcastReceiver(Exported = false)]
public sealed class InstallResultReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent == null)
        {
            return;
        }

        var version = intent.GetStringExtra(AndroidUpdateInstaller.VersionExtra) ?? string.Empty;
        var status = intent.GetIntExtra(PackageInstaller.ExtraStatus, -1);

        if (AndroidUpdateInstaller.IsPendingUserAction(status))
        {
            if (intent.GetParcelableExtra(Intent.ExtraIntent) is Intent pending)
            {
                pending.AddFlags(ActivityFlags.NewTask);
                context?.StartActivity(pending);
            }

            return;
        }

        if (AndroidUpdateInstaller.IsSuccess(status))
        {
            UpdateResultStore.Write(new UpdateResult(
                UpdateResultStatus.Success,
                version,
                "Обновление установлено.",
                DateTimeOffset.UtcNow));
            AndroidUpdateDownloader.ClearStoredRecord();
            return;
        }

        var message = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage)
            ?? AndroidUpdateInstaller.FailureMessage(status);
        UpdateResultStore.Write(new UpdateResult(
            UpdateResultStatus.Failed,
            version,
            message,
            DateTimeOffset.UtcNow));
        AndroidUpdateDownloader.ClearStoredRecord();
    }
}
