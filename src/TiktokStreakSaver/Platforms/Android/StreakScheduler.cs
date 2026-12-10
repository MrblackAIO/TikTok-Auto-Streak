using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using TiktokStreakSaver;
using TiktokStreakSaver.Platforms.Android.Receivers;
using TiktokStreakSaver.Platforms.Android.Services;
using TiktokStreakSaver.Services;

namespace TiktokStreakSaver.Platforms.Android;

/// <summary>
/// Manages alarm scheduling for the streak service
/// </summary>
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public static class StreakScheduler
{
    public const string ExtraTargetFriendIds = "target_friend_ids";
    public const string ExtraIsRetry = "is_retry";
    public const string ExtraIsRecovery = "is_recovery";
    public const string ExtraIsFixedTime = "is_fixed_time";
    public const string ExtraTargetDateTicks = "target_date_ticks";
    public const string ExtraOverrideCooldown = "override_cooldown";
    private const int AlarmRequestCode = 1001;
    private const int RecoveryAlarmRequestCode = 1002;

    /// <summary>
    /// Schedule the next streak run based on settings
    /// </summary>
    public static void ScheduleNextRun(Context context)
    {
        var settingsService = new SettingsService();
        DateTime nextRunTime;

        if (settingsService.GetUseFixedTime())
        {
            // Fixed daily mode: today's target time, or tomorrow if it's already past.
            var now = AppTime.Now;
            var hour = settingsService.GetFixedTimeHour();
            var minute = settingsService.GetFixedTimeMinute();
            nextRunTime = now.Date.AddHours(hour).AddMinutes(minute);
            if (nextRunTime <= now)
                nextRunTime = nextRunTime.AddDays(1);
        }
        else
        {
            var intervalHours = settingsService.GetIntervalHours();
            var lastRun = settingsService.GetLastRunTime();

            if (lastRun.HasValue)
            {
                nextRunTime = lastRun.Value.AddHours(intervalHours);
                // If the calculated time is in the past, schedule for now + small delay
                if (nextRunTime < AppTime.Now)
                {
                    nextRunTime = AppTime.Now.AddMinutes(1);
                }
            }
            else
            {
                // First run - schedule for interval from now
                nextRunTime = AppTime.Now.AddHours(intervalHours);
            }
        }

        ScheduleAt(context, nextRunTime, isRetry: false, isFixedTime: settingsService.GetUseFixedTime());
        settingsService.SetScheduled(true);
        OfflineRecoveryJobService.SyncWithPendingState(context, settingsService);
    }

    /// <summary>
    /// When the device is offline, retry the streak check in one hour without changing last-run time,
    /// provided the retry falls on the same calendar day (before 12:00 AM).
    /// </summary>
    public static void ScheduleRetryInOneHour(Context context)
    {
        var now = AppTime.Now;
        var retryTime = now.AddHours(1);
        if (retryTime.Date != now.Date)
        {
            System.Diagnostics.Debug.WriteLine("StreakScheduler: skipping 1-hour retry because it would cross midnight");
            return;
        }

        var settings = new SettingsService();
        ScheduleAt(context, retryTime, isRetry: true, isFixedTime: settings.GetUseFixedTime());
        settings.SetScheduled(true);
    }

    /// <summary>
    /// Either schedule a 1-hour retry (if we haven't exhausted the daily retry budget yet
    /// and +1 hour stays before 12:00 AM) or fall back to the normal next-run slot.
    /// Tags <see cref="SettingsService.SetLastRunFailed"/> so listeners know whether a recovery attempt is wanted.
    /// </summary>
    /// <param name="context">Android context used to schedule the alarm.</param>
    /// <param name="reason">Why the run failed (e.g. <see cref="SettingsService.FailureReasonNoNetwork"/>).</param>
    /// <returns>
    /// The 1-based retry attempt number when a retry was scheduled, or 0 when the daily
    /// budget is exhausted (or +1 hour would cross midnight) and the next normal-slot run was scheduled instead.
    /// </returns>
    public static int TryScheduleRetryOrGiveUp(Context context, string reason)
    {
        var settings = new SettingsService();
        var now = AppTime.Now;
        var isNoNetwork = string.Equals(reason, SettingsService.FailureReasonNoNetwork, StringComparison.Ordinal);
        if (isNoNetwork)
        {
            settings.MarkOfflineRecoveryPendingToday();
            OfflineRecoveryJobService.Schedule(context);
        }

        var attempt = settings.IncrementTodayRetryCount();

        if (OfflineRecoveryPolicy.CanScheduleHourlyRetry(now, attempt, SettingsService.MaxRetriesPerDay))
        {
            ScheduleRetryInOneHour(context);
            settings.SetLastRunFailed(true, reason);
            System.Diagnostics.Debug.WriteLine(
                $"StreakScheduler: hourly retry {attempt}/{SettingsService.MaxRetriesPerDay} scheduled (reason: {reason})");
            return attempt;
        }

        // Daily hourly retry budget exhausted or +1 hour would cross midnight (12:00 AM).
        // Stop hourly alarm retries and re-arm the normal cadence; same-day no_network recovery
        // stays active via pending_offline_recovery_date + OfflineRecoveryJobService until 11:59:59 PM today.
        settings.SetLastRunFailed(false, null);
        ScheduleNextRun(context);
        System.Diagnostics.Debug.WriteLine(
            attempt <= SettingsService.MaxRetriesPerDay
                ? "StreakScheduler: +1h retry would cross midnight; falling back to normal next-run slot"
                : $"StreakScheduler: retry budget exhausted ({SettingsService.MaxRetriesPerDay}), falling back to normal next-run slot");
        return 0;
    }

    /// <summary>
    /// Schedule a run at a specific time
    /// </summary>
    public static void ScheduleAt(Context context, DateTime triggerTime, bool isRetry = false, bool isFixedTime = false)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null) return;

        var intent = new Intent(context, typeof(AlarmReceiver));
        intent.SetAction(AlarmReceiver.ActionStreakAlarm);
        intent.PutExtra(ExtraIsRetry, isRetry);
        intent.PutExtra(ExtraIsFixedTime, isFixedTime);
        intent.PutExtra(ExtraTargetDateTicks, triggerTime.Date.Ticks);

        var pendingIntent = PendingIntent.GetBroadcast(
            context,
            AlarmRequestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
        );

        if (pendingIntent == null) return;

        // Convert to milliseconds since epoch anchored in the effective app timezone (device or PHT fallback).
        var triggerAtMillis = AppTime.ToAppDateTimeOffset(triggerTime).ToUnixTimeMilliseconds();
        ScheduleExactOrFallback(alarmManager, triggerAtMillis, pendingIntent);

        System.Diagnostics.Debug.WriteLine($"StreakScheduler: Scheduled next run at {triggerTime} (retry={isRetry}, fixed={isFixedTime})");
    }

    /// <summary>
    /// Schedules a 1-second one-shot exact alarm on a dedicated request code to launch same-day
    /// offline recovery with Android 12+'s exact-alarm foreground service exemption without
    /// overwriting the primary daily/retry alarm.
    /// </summary>
    internal static bool ScheduleImmediateRecoveryAlarm(Context context)
    {
        try
        {
            var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
            if (alarmManager == null || !CanScheduleExactAlarms(context))
                return false;

            var now = AppTime.Now;
            var intent = new Intent(context, typeof(AlarmReceiver));
            intent.SetAction(AlarmReceiver.ActionOfflineRecoveryAlarm);
            intent.PutExtra(ExtraIsRecovery, true);
            intent.PutExtra(ExtraTargetDateTicks, now.Date.Ticks);

            var pendingIntent = PendingIntent.GetBroadcast(
                context,
                RecoveryAlarmRequestCode,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            if (pendingIntent == null)
                return false;

            var triggerAtMillis = AppTime.ToAppDateTimeOffset(now.AddSeconds(1)).ToUnixTimeMilliseconds();
            ScheduleExactOrFallback(alarmManager, triggerAtMillis, pendingIntent);
            System.Diagnostics.Debug.WriteLine("StreakScheduler: Scheduled immediate exact recovery alarm (+1s)");
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StreakScheduler.ScheduleImmediateRecoveryAlarm failed: {ex.Message}");
            return false;
        }
    }

    private static void ScheduleExactOrFallback(AlarmManager alarmManager, long triggerAtMillis, PendingIntent pendingIntent)
    {
        // Use exact alarm for precise timing. Some Android 12+ / HyperOS builds throw
        // SecurityException from SetExact* even after CanScheduleExactAlarms() is true.
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                if (alarmManager.CanScheduleExactAlarms())
                {
                    alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                }
                else
                {
                    alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                }
            }
            else if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
            {
                alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }
            else if (Build.VERSION.SdkInt >= BuildVersionCodes.Kitkat)
            {
                alarmManager.SetExact(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }
            else
            {
                alarmManager.Set(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StreakScheduler alarm fallback: {ex.Message}");
            try
            {
                alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }
            catch
            {
                alarmManager.Set(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }
        }
    }

    /// <summary>
    /// Cancel any scheduled alarm
    /// </summary>
    public static void CancelSchedule(Context context)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager != null)
        {
            CancelAlarmIntent(context, alarmManager, AlarmReceiver.ActionStreakAlarm, AlarmRequestCode);
            CancelAlarmIntent(context, alarmManager, AlarmReceiver.ActionOfflineRecoveryAlarm, RecoveryAlarmRequestCode);
        }

        OfflineRecoveryJobService.Cancel(context);

        var settingsService = new SettingsService();
        settingsService.ClearRetryAndOfflineRecoveryState();
        settingsService.SetScheduled(false);

        System.Diagnostics.Debug.WriteLine("StreakScheduler: Schedule cancelled");
    }

    private static void CancelAlarmIntent(Context context, AlarmManager alarmManager, string action, int requestCode)
    {
        var intent = new Intent(context, typeof(AlarmReceiver));
        intent.SetAction(action);

        var pendingIntent = PendingIntent.GetBroadcast(
            context,
            requestCode,
            intent,
            PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);

        if (pendingIntent != null)
        {
            alarmManager.Cancel(pendingIntent);
            pendingIntent.Cancel();
        }
    }

    /// <summary>
    /// Run the service immediately. Returns false if automation is already running.
    /// The existing daily schedule is left intact.
    /// </summary>
    public static bool RunNow(Context context, bool overrideCooldown = false)
    {
        if (StreakService.IsRunning)
            return false;

        var serviceIntent = new Intent(context, typeof(StreakService));
        if (overrideCooldown)
            serviceIntent.PutExtra(ExtraOverrideCooldown, true);

        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(serviceIntent);
        else
            context.StartService(serviceIntent);

        return true;
    }

    /// <summary>
    /// Runs automation only for the enabled targets identified by stable friend IDs.
    /// The existing daily schedule is left intact.
    /// </summary>
    public static bool RunFailedTargets(Context context, IEnumerable<string> friendIds)
    {
        if (StreakService.IsRunning)
            return false;

        var ids = friendIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
            return false;

        var serviceIntent = new Intent(context, typeof(StreakService));
        serviceIntent.PutExtra(ExtraTargetFriendIds, string.Join(",", ids));

        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(serviceIntent);
        else
            context.StartService(serviceIntent);

        return true;
    }

    /// <summary>
    /// Request the running StreakService to stop gracefully.
    /// </summary>
    public static void StopService(Context context)
    {
        var serviceIntent = new Intent(context, typeof(StreakService));
        serviceIntent.SetAction("STOP_SERVICE");

        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(serviceIntent);
        else
            context.StartService(serviceIntent);
    }

    /// <summary>
    /// Check if exact alarms can be scheduled (Android 12+)
    /// </summary>
    public static bool CanScheduleExactAlarms(Context context)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.S)
        {
            return true;
        }

        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        return alarmManager?.CanScheduleExactAlarms() ?? false;
    }

    /// <summary>
    /// Open settings to allow exact alarms (Android 12+)
    /// </summary>
    public static void RequestExactAlarmPermission(Context context)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
        {
            var intent = new Intent(Settings.ActionRequestScheduleExactAlarm);
            var packageName = context.PackageName;
            if (!string.IsNullOrEmpty(packageName))
                intent.SetData(global::Android.Net.Uri.Parse($"package:{packageName}"));
            intent.SetFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
        }
    }

    /// <summary>
    /// Request to ignore battery optimizations
    /// </summary>
    public static void RequestBatteryOptimizationExemption(Context context)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
        {
            var powerManager = (PowerManager?)context.GetSystemService(Context.PowerService);
            var packageName = context.PackageName;

            if (powerManager != null && packageName != null && !powerManager.IsIgnoringBatteryOptimizations(packageName))
            {
                var intent = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(global::Android.Net.Uri.Parse($"package:{packageName}"));
                intent.SetFlags(ActivityFlags.NewTask);
                context.StartActivity(intent);
            }
        }
    }

    /// <summary>
    /// Check if app is exempted from battery optimization
    /// </summary>
    public static bool IsIgnoringBatteryOptimizations(Context context)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
        {
            var powerManager = (PowerManager?)context.GetSystemService(Context.PowerService);
            var packageName = context.PackageName;

            return powerManager?.IsIgnoringBatteryOptimizations(packageName) ?? false;
        }
        return true;
    }

    /// <summary>
    /// Returns true if Android 9+ (API 28+) explicitly restricts background activity for this app.
    /// </summary>
    public static bool IsBackgroundRestricted(Context context)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.P)
        {
            var activityManager = (ActivityManager?)context.GetSystemService(Context.ActivityService);
            if (activityManager?.IsBackgroundRestricted == true)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Open the system App Info page where the user can enable Auto-Start
    /// and unrestricted background activity on any Android device.
    /// </summary>
    public static void OpenAppBackgroundSettings(Context context)
    {
        try
        {
            var intent = new Intent(Settings.ActionApplicationDetailsSettings);
            var packageName = context.PackageName;
            if (!string.IsNullOrEmpty(packageName))
                intent.SetData(global::Android.Net.Uri.Parse($"package:{packageName}"));
            intent.SetFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OpenAppBackgroundSettings error: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the alarm is armed if scheduling is enabled in preferences.
    /// </summary>
    public static void EnsureScheduled(Context context)
    {
        var settingsService = new SettingsService();
        if (settingsService.IsScheduled())
        {
            // Preserve an active in-day 1-hour retry alarm rather than overwriting it with tomorrow's slot.
            bool activeInDayRetry = IsAlarmArmed(context) && settingsService.GetLastRunFailedToday();
            if (!activeInDayRetry)
            {
                ScheduleNextRun(context);
            }
        }
        OfflineRecoveryJobService.SyncWithPendingState(context, settingsService);
    }

    /// <summary>
    /// Checks whether an alarm PendingIntent is currently active in the OS AlarmManager.
    /// </summary>
    public static bool IsAlarmArmed(Context context)
    {
        var intent = new Intent(context, typeof(AlarmReceiver));
        intent.SetAction(AlarmReceiver.ActionStreakAlarm);

        var pendingIntent = PendingIntent.GetBroadcast(
            context,
            AlarmRequestCode,
            intent,
            PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable
        );

        return pendingIntent != null;
    }
}









