using TiktokStreakSaver.Services;
using Xunit;

namespace TiktokStreakSaver.Tests;

public class AutoDisablePolicyTests
{
    [Fact]
    public void GetMaxAttemptsForError_CapsHeaderAndUserNotFoundAndPreservesTransient()
    {
        Assert.Equal(1, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.HeaderUnreadableError, 4));
        Assert.Equal(1, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.PageEdgeError, 4));
        Assert.Equal(1, AutoDisablePolicy.GetMaxAttemptsForError($"{AutoDisablePolicy.PageEdgeError}: Reference #221.abc", 4));
        Assert.Equal(1, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.PageBlockedError, 4));
        Assert.Equal(2, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.UserNotFoundError, 4));
        Assert.Equal(2, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.NoChatItemsError, 4));
        Assert.Equal(1, AutoDisablePolicy.GetMaxAttemptsForError(AutoDisablePolicy.UserNotFoundError, 1));
        Assert.Equal(4, AutoDisablePolicy.GetMaxAttemptsForError("Message input not found", 4));
        Assert.Equal(4, AutoDisablePolicy.GetMaxAttemptsForError("Failed to insert message text", 4));
    }

    [Fact]
    public void IsPageLoadError_RecognizesEdgeAndBlockErrorsWithDetails()
    {
        Assert.True(AutoDisablePolicy.IsPageLoadError(AutoDisablePolicy.PageEdgeError));
        Assert.True(AutoDisablePolicy.IsPageLoadError($"{AutoDisablePolicy.PageEdgeError}: Reference #221.46fbe7da.1798262386.466d9b60"));
        Assert.True(AutoDisablePolicy.IsPageLoadError(AutoDisablePolicy.PageBlockedError));
        Assert.False(AutoDisablePolicy.IsPageLoadError(AutoDisablePolicy.UserNotFoundError));
        Assert.False(AutoDisablePolicy.IsPageLoadError(AutoDisablePolicy.HeaderUnreadableError));
        Assert.False(AutoDisablePolicy.IsPageLoadError(null));
    }

    [Fact]
    public void ComputeNextMissingDays_HandlesFirstSameDayConsecutiveAndGap()
    {
        var day1 = new DateTime(2026, 12, 24);
        var day2 = new DateTime(2026, 12, 25);
        var day3 = new DateTime(2026, 12, 26);

        // First miss
        Assert.Equal(1, AutoDisablePolicy.ComputeNextMissingDays(null, 0, day1));

        // Same-day repeat (e.g. multiple runs/retries on day 1) stays at 1
        Assert.Equal(1, AutoDisablePolicy.ComputeNextMissingDays(day1, 1, day1));

        // Next consecutive day increments to 2, then 3
        Assert.Equal(2, AutoDisablePolicy.ComputeNextMissingDays(day1, 1, day2));
        Assert.Equal(3, AutoDisablePolicy.ComputeNextMissingDays(day2, 2, day3));

        // Gap of >= 2 days resets to 1
        Assert.Equal(1, AutoDisablePolicy.ComputeNextMissingDays(day1, 2, day3));
    }

    [Fact]
    public void ShouldAutoDisable_BlocksHeaderUnreadableRetrySystemicAndNonNotFoundErrors()
    {
        // Header unreadable never disables even at high day count
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.HeaderUnreadableError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 10));

        // Same-day retry/recovery run never disables
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.UserNotFoundError,
            isRetryOrRecoveryRun: true,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 3));

        // Systemic header breakage in the same run never disables
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.UserNotFoundError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: true,
            consecutiveNotFoundDays: 5));

        // Skip unreachable disabled never auto-disables
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: false,
            error: AutoDisablePolicy.UserNotFoundError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 5));

        // Other errors never auto-disable
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: "Message input not found",
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 5));

        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: "No chat items found after wait",
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 5));

        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: $"{AutoDisablePolicy.PageEdgeError}: Reference #221.46fbe7da",
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 5));

        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.PageBlockedError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 5));
    }

    [Fact]
    public void ShouldAutoDisable_DisablesOnlyAtThreeConsecutiveMissingDays()
    {
        Assert.False(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.UserNotFoundError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 2));

        Assert.True(AutoDisablePolicy.ShouldAutoDisable(
            skipUnreachable: true,
            error: AutoDisablePolicy.UserNotFoundError,
            isRetryOrRecoveryRun: false,
            headerDetectionBroken: false,
            consecutiveNotFoundDays: 3));
    }

    [Fact]
    public void EscapeAndInjectAutomationScript_HandlesControlCharsAndLiteralPlaceholders()
    {
        var template = "var u='[UserName]';var m='[Message]';var g='[IsGroup]'==='true';";
        var result = AutoDisablePolicy.InjectAutomationScript(
            template,
            "user'name\\",
            "Line1\r\nLine2\rLine3\u2028End [IsGroup] [UserName]",
            isGroup: true);

        Assert.Equal(
            "var u='user\\'name\\\\';var m='Line1\\r\\nLine2\\rLine3\\u2028End [IsGroup] [UserName]';var g='true'==='true';",
            result);
    }
}
