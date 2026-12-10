using TiktokStreakSaver.Services;
using Xunit;

namespace TiktokStreakSaver.Tests;

public class OfflineRecoveryPolicyTests
{
    [Fact]
    public void CanScheduleHourlyRetry_AllowsThreeSameDayRetriesFromMorningFailure()
    {
        var day1 = new DateTime(2026, 12, 10);

        Assert.True(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(8), 1, 3));
        Assert.True(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(9), 2, 3));
        Assert.True(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(10), 3, 3));
        Assert.False(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(11), 4, 3));
    }

    [Fact]
    public void CanScheduleHourlyRetry_BlocksRetriesThatCrossMidnight()
    {
        var day1 = new DateTime(2026, 12, 10);

        // 11:00 PM + 1h = 12:00 AM next day -> must not schedule past 12:00 AM
        Assert.False(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(23), 1, 3));
        Assert.False(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(23).AddMinutes(30), 1, 3));

        // 10:30 PM -> 11:30 PM is same day (allowed), then 11:30 PM -> 12:30 AM is blocked
        Assert.True(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(22).AddMinutes(30), 1, 3));
        Assert.False(OfflineRecoveryPolicy.CanScheduleHourlyRetry(day1.AddHours(23).AddMinutes(30), 2, 3));
    }

    [Fact]
    public void IsRecoveryAllowedForSchedule_Blocks5AmRecoveryWhenFixedScheduleIs11Pm()
    {
        var day2_5am = new DateTime(2026, 12, 11, 5, 0, 0);
        var day1_11pm30 = new DateTime(2026, 12, 10, 23, 30, 0);
        var day1_11pm00 = new DateTime(2026, 12, 10, 23, 0, 0);

        Assert.False(OfflineRecoveryPolicy.IsRecoveryAllowedForSchedule(day2_5am, useFixedTime: true, fixedHour: 23, fixedMinute: 0));
        Assert.True(OfflineRecoveryPolicy.IsRecoveryAllowedForSchedule(day1_11pm00, useFixedTime: true, fixedHour: 23, fixedMinute: 0));
        Assert.True(OfflineRecoveryPolicy.IsRecoveryAllowedForSchedule(day1_11pm30, useFixedTime: true, fixedHour: 23, fixedMinute: 0));
    }

    [Fact]
    public void IsRecoveryAllowedForSchedule_AllowsIntervalModeAtAnySameDayHour()
    {
        var day2_5am = new DateTime(2026, 12, 11, 5, 0, 0);
        Assert.True(OfflineRecoveryPolicy.IsRecoveryAllowedForSchedule(day2_5am, useFixedTime: false, fixedHour: 23, fixedMinute: 0));
    }

    [Fact]
    public void ShouldExecuteAlarm_RejectsCrossMidnightRetriesAndStaleFixedAlarms()
    {
        var day1 = new DateTime(2026, 12, 10);
        var day2_1201am = new DateTime(2026, 12, 11, 0, 1, 0);
        var day2_5am = new DateTime(2026, 12, 11, 5, 0, 0);
        var day1_10am = new DateTime(2026, 12, 10, 10, 0, 0);

        // Day 1 retry arriving after 12:00 AM on Day 2 -> rejected
        Assert.False(OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry: true, isFixedTime: true, day1, day2_1201am));
        Assert.False(OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry: true, isFixedTime: false, day1, day2_5am));

        // Day 1 fixed-time alarm delayed until Day 2 -> rejected
        Assert.False(OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry: false, isFixedTime: true, day1, day2_5am));

        // Same-day retry -> allowed
        Assert.True(OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry: true, isFixedTime: true, day1, day1_10am));

        // Interval alarm (non-retry) -> allowed across midnight
        Assert.True(OfflineRecoveryPolicy.ShouldExecuteAlarm(isRetry: false, isFixedTime: false, day1, day2_5am));
    }

    [Fact]
    public void ShouldMarkNoNetworkForNavigationFailure_RequiresValidatedInternet()
    {
        Assert.True(OfflineRecoveryPolicy.ShouldMarkNoNetworkForNavigationFailure(hasInternet: false, hasValidatedInternet: false));
        Assert.True(OfflineRecoveryPolicy.ShouldMarkNoNetworkForNavigationFailure(hasInternet: true, hasValidatedInternet: false));
        Assert.False(OfflineRecoveryPolicy.ShouldMarkNoNetworkForNavigationFailure(hasInternet: true, hasValidatedInternet: true));
    }

    [Fact]
    public void AreAllTargetsSentToday_MatchesOnlyWhenEveryEnabledTargetWasSentToday()
    {
        var today = new DateTime(2026, 12, 10);
        var yesterday = today.AddDays(-1);

        Assert.False(OfflineRecoveryPolicy.AreAllTargetsSentToday(Array.Empty<DateTime?>(), today));
        Assert.False(OfflineRecoveryPolicy.AreAllTargetsSentToday(new DateTime?[] { today.AddHours(8), null }, today));
        Assert.False(OfflineRecoveryPolicy.AreAllTargetsSentToday(new DateTime?[] { today.AddHours(8), yesterday.AddHours(23) }, today));
        Assert.True(OfflineRecoveryPolicy.AreAllTargetsSentToday(new DateTime?[] { today.AddHours(8) }, today));
        Assert.True(OfflineRecoveryPolicy.AreAllTargetsSentToday(new DateTime?[] { today.AddHours(8), today.AddHours(9) }, today));
    }
}
