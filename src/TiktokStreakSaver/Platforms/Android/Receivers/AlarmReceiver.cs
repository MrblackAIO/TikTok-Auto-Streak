using Android.App;
using Android.Content;
using Android.OS;
using TiktokStreakSaver;
using TiktokStreakSaver.Platforms.Android.Services;
using TiktokStreakSaver.Services;

namespace TiktokStreakSaver.Platforms.Android.Receivers;

[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
[BroadcastReceiver(Name = AppConstants.PackageName + ".Receivers.AlarmReceiver", Enabled = true, Exported = false)]
public class AlarmReceiver : BroadcastReceiver
{
    public const string ActionStreakAlarm = AppConstants.ActionStreakAlarm;
    public const string ActionOfflineRecoveryAlarm = AppConstants.PackageName + ".ACTION_OFFLINE_RECOVERY_ALARM";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent == null) return;

        var action = intent.Action;
        if (action != ActionStreakAlarm && action != ActionOfflineRecoveryAlarm)
            return;

        var settings = new SettingsService();
        var now = AppTime.Now;
        bool isRecovery = action == ActionOfflineRecoveryAlarm
                          || intent.GetBooleanExtra(StreakScheduler.ExtraIsRecovery, false);
        bool isRetry = intent.GetBooleanExtra(StreakScheduler.ExtraIsRetry, false);
        bool isFixedTime = intent.GetBooleanExtra(StreakScheduler.ExtraIsFixedTime, false);
        long targetDateTicks = intent.GetLongExtra(StreakScheduler.ExtraTargetDateTicks, 0L);
        DateTime? targetDate = targetDateTicks > 0L
            ? new DateTime(targetDateTicks, DateTimeKind.Unspecified).Date
            : null;

        if (!settings.IsScheduled())
        {
            settings.ClearRetryAndOfflineRecoveryState();
            OfflineRecoveryJobService.Cancel(context);
            return;
        }

        if (isRecovery)
        {
            if (targetDate != now.Date
                || (!settings.HasPendingOfflineRecoveryToday() && !settings.GetLastRunFailedToday())
                || !settings.IsOfflineRecoveryAllowedForCurrentSchedule(now))
            {
                System.Diagnostics.Debug.WriteLine("AlarmReceiver: discarding stale/ineligible offline recovery alarm");
                settings.ClearRetryAndOfflineRecoveryState();
                OfflineRecoveryJobService.Cancel(context);
                return;
            }
        }
        else
        {
            bool allowed = OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry, isFixedTime, targetDate, now)
                           && (!isRetry || settings.IsOfflineRecoveryAllowedForCurrentSchedule(now));
            if (!allowed)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"AlarmReceiver: discarding cross-midnight/stale alarm (retry={isRetry}, fixed={isFixedTime}, targetDate={targetDate:yyyy-MM-dd}, now={now:yyyy-MM-dd HH:mm})");
                settings.ClearRetryAndOfflineRecoveryState();
                OfflineRecoveryJobService.Cancel(context);
                StreakScheduler.ScheduleNextRun(context);
                return;
            }
        }

        try
        {
            var serviceIntent = new Intent(context, typeof(StreakService));
            serviceIntent.PutExtra(StreakScheduler.ExtraIsRetry, isRetry);
            serviceIntent.PutExtra(StreakScheduler.ExtraIsRecovery, isRecovery);
            if (targetDateTicks > 0L)
                serviceIntent.PutExtra(StreakScheduler.ExtraTargetDateTicks, targetDateTicks);

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                context.StartForegroundService(serviceIntent);
            else
                context.StartService(serviceIntent);
        }
        catch (ForegroundServiceStartNotAllowedException ex) when (Build.VERSION.SdkInt >= BuildVersionCodes.S)
        {
            System.Diagnostics.Debug.WriteLine($"AlarmReceiver FGS blocked: {ex.Message}");
            if (isRecovery)
                NetworkChangeMonitor.NotifyBlockedRecoveryOnceToday(context);
            else
                StreakScheduler.ScheduleNextRun(context);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AlarmReceiver failed to start service: {ex.Message}");
            if (!isRecovery)
            {
                // Reschedule so the daily alarm chain does not die permanently
                StreakScheduler.ScheduleNextRun(context);
            }
        }
    }
}
