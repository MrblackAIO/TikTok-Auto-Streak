using Android.App;
using Android.Content;
using Android.OS;
using TiktokStreakSaver.Platforms.Android.Services;

namespace TiktokStreakSaver.Platforms.Android.Receivers;

/// <summary>
/// Alarm-driven background update check receiver. Using <see cref="AlarmManager"/> allow-while-idle
/// wakeups grants a brief Doze power and network exemption even when the app has not been opened
/// recently and Android has moved it to a Rare or Restricted App Standby bucket.
/// </summary>
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
[BroadcastReceiver(Name = AppConstants.PackageName + ".Receivers.UpdateCheckReceiver", Enabled = true, Exported = false)]
public class UpdateCheckReceiver : BroadcastReceiver
{
    public const string ActionUpdateCheck = AppConstants.PackageName + ".ACTION_UPDATE_CHECK";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent?.Action != ActionUpdateCheck)
            return;

        var appContext = context.ApplicationContext ?? context;
        var pendingResult = GoAsync();

        PowerManager.WakeLock? wakeLock = null;
        try
        {
            var pm = (PowerManager?)appContext.GetSystemService(Context.PowerService);
            wakeLock = pm?.NewWakeLock(WakeLockFlags.Partial, "TiktokStreakSaver::UpdateCheckWakeLock");
            wakeLock?.Acquire(15L * 1000L);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCheckReceiver WakeLock error: {ex.Message}");
        }

        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                // Re-arm the next 4-hour check immediately so transient failures cannot break the chain.
                UpdateCheckJobService.Schedule(appContext, forceRescheduleAlarm: true);

                if (NetworkConnectivity.HasWifiOrCellularValidatedInternet(appContext))
                {
                    bool checkedOk = await UpdateNotificationHelper.TryCheckAndNotifyUpdateAsync(appContext, cts.Token);
                    if (!checkedOk)
                    {
                        UpdateCheckJobService.ScheduleCatchupOnNetwork(appContext);
                    }
                }
                else
                {
                    UpdateCheckJobService.ScheduleCatchupOnNetwork(appContext);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdateCheckReceiver error: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (wakeLock?.IsHeld == true)
                        wakeLock.Release();
                }
                catch { }

                try
                {
                    pendingResult?.Finish();
                }
                catch { }
            }
        });
    }
}
