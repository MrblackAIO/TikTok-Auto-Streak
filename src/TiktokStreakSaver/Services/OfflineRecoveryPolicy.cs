namespace TiktokStreakSaver.Services;

/// <summary>
/// Pure, platform-independent rules governing same-day offline recovery,
/// midnight retry cutoffs, fixed-schedule protection, and cooldown overrides.
/// </summary>
#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public static class OfflineRecoveryPolicy
{
    /// <summary>
    /// Returns true only when an hourly retry is within the daily budget AND the +1 hour
    /// trigger stays on the same calendar day (never scheduling retries past 12:00 AM).
    /// </summary>
    public static bool CanScheduleHourlyRetry(DateTime now, int nextAttempt, int maxRetries)
    {
        if (nextAttempt <= 0 || nextAttempt > maxRetries)
            return false;

        return now.AddHours(1).Date == now.Date;
    }

    /// <summary>
    /// In fixed-time mode, automatic retry/recovery runs are only permitted once today's
    /// configured scheduled time has arrived (preventing e.g. a 5:00 AM recovery ahead of
    /// an 11:00 PM schedule). In interval mode, same-day recovery is unrestricted by clock hour.
    /// </summary>
    public static bool IsRecoveryAllowedForSchedule(
        DateTime now,
        bool useFixedTime,
        int fixedHour,
        int fixedMinute)
    {
        if (!useFixedTime)
            return true;

        var clampedHour = Math.Clamp(fixedHour, 0, 23);
        var clampedMinute = Math.Clamp(fixedMinute, 0, 59);
        var scheduledToday = now.Date.AddHours(clampedHour).AddMinutes(clampedMinute);
        return now >= scheduledToday;
    }

    /// <summary>
    /// Validates whether an AlarmManager alarm is still eligible to execute at <paramref name="now"/>:
    /// - Retry alarms must execute on the exact calendar day they originated (never past midnight).
    /// - Fixed-time alarms must execute on their target calendar day (never after midnight).
    /// </summary>
    public static bool ShouldExecuteAlarm(
        bool isRetry,
        bool isFixedTime,
        DateTime? targetOrOriginDate,
        DateTime now)
    {
        if (isRetry)
            return targetOrOriginDate.HasValue && targetOrOriginDate.Value.Date == now.Date;

        if (isFixedTime && targetOrOriginDate.HasValue)
            return targetOrOriginDate.Value.Date == now.Date;

        return true;
    }

    /// <summary>
    /// Returns true when a WebView navigation failure should be treated as an offline/network
    /// outage (so same-day offline recovery is armed) rather than a generic send error.
    /// </summary>
    public static bool ShouldMarkNoNetworkForNavigationFailure(
        bool hasInternet,
        bool hasValidatedInternet)
    {
        return !hasInternet || !hasValidatedInternet;
    }

    /// <summary>
    /// Returns true when there is at least one enabled target and every target was already
    /// messaged on <paramref name="today"/>.
    /// </summary>
    public static bool AreAllTargetsSentToday(
        IReadOnlyList<DateTime?> lastMessageSentDates,
        DateTime today)
    {
        if (lastMessageSentDates == null || lastMessageSentDates.Count == 0)
            return false;

        var targetDate = today.Date;
        for (int i = 0; i < lastMessageSentDates.Count; i++)
        {
            var sent = lastMessageSentDates[i];
            if (!sent.HasValue || sent.Value.Date != targetDate)
                return false;
        }

        return true;
    }
}
