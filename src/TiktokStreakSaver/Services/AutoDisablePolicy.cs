namespace TiktokStreakSaver.Services;

/// <summary>
/// Pure, platform-independent rules governing per-error in-run retry limits,
/// JS string-literal escaping/substitution, and Option A auto-disable safety
/// (3 consecutive distinct calendar days of genuine missing-user failures on
/// non-retry runs with working header detection).
/// </summary>
#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public static class AutoDisablePolicy
{
    public const string UserNotFoundError = "User not found in chat list";
    public const string HeaderUnreadableError = "Unable to read chat header username";
    public const string PageEdgeError = "TikTok edge/server error page";
    public const string PageBlockedError = "TikTok verification or access block";
    public const string NoChatItemsError = "No chat items found after wait";
    public const int DefaultMissingDaysThreshold = 3;

    public static bool IsUserNotFoundError(string? error) =>
        string.Equals(error?.Trim(), UserNotFoundError, StringComparison.Ordinal);

    public static bool IsHeaderUnreadableError(string? error) =>
        string.Equals(error?.Trim(), HeaderUnreadableError, StringComparison.Ordinal);

    public static bool IsPageLoadError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;

        var trimmed = error.Trim();
        return trimmed.StartsWith(PageEdgeError, StringComparison.Ordinal)
            || trimmed.StartsWith(PageBlockedError, StringComparison.Ordinal);
    }

    public static bool IsNoChatItemsError(string? error) =>
        string.Equals(error?.Trim(), NoChatItemsError, StringComparison.Ordinal);

    /// <summary>
    /// Returns the maximum in-run attempts for a given error message:
    /// - PageEdgeError / PageBlockedError: 1 (abort/reload page at service level, never loop per friend)
    /// - HeaderUnreadableError: 1 (fail fast instead of re-scanning the entire list)
    /// - UserNotFoundError / NoChatItemsError: at most 2 (1 initial + 1 retry)
    /// - All other transient errors: <paramref name="defaultMaxAttempts"/>
    /// </summary>
    public static int GetMaxAttemptsForError(string? error, int defaultMaxAttempts)
    {
        if (IsPageLoadError(error) || IsHeaderUnreadableError(error))
            return 1;

        if (IsUserNotFoundError(error) || IsNoChatItemsError(error))
            return Math.Min(Math.Max(1, defaultMaxAttempts), 2);

        return Math.Max(1, defaultMaxAttempts);
    }

    /// <summary>
    /// Computes the updated consecutive distinct calendar days a friend was genuinely missing
    /// from the chat list. Calling multiple times on the same calendar day preserves the count
    /// so hourly retries never advance the streak prematurely.
    /// </summary>
    public static int ComputeNextMissingDays(
        DateTime? lastNotFoundDate,
        int currentConsecutiveNotFoundDays,
        DateTime today)
    {
        var todayDate = today.Date;
        if (!lastNotFoundDate.HasValue)
            return 1;

        var lastDate = lastNotFoundDate.Value.Date;
        if (lastDate == todayDate)
            return Math.Max(1, currentConsecutiveNotFoundDays);

        if (lastDate == todayDate.AddDays(-1))
            return Math.Max(0, currentConsecutiveNotFoundDays) + 1;

        return 1;
    }

    /// <summary>
    /// Returns true only when:
    /// 1. Skip Unreachable Users is enabled,
    /// 2. The error is specifically <see cref="UserNotFoundError"/>,
    /// 3. The run is NOT an automated retry/recovery run,
    /// 4. Header detection did NOT fail systemically during this run, and
    /// 5. The friend has been missing for at least <paramref name="threshold"/> consecutive distinct calendar days.
    /// </summary>
    public static bool ShouldAutoDisable(
        bool skipUnreachable,
        string? error,
        bool isRetryOrRecoveryRun,
        bool headerDetectionBroken,
        int consecutiveNotFoundDays,
        int threshold = DefaultMissingDaysThreshold)
    {
        if (!skipUnreachable || !IsUserNotFoundError(error))
            return false;

        if (isRetryOrRecoveryRun || headerDetectionBroken)
            return false;

        return consecutiveNotFoundDays >= Math.Max(1, threshold);
    }

    /// <summary>
    /// Escapes a string value safely for embedding inside a single-quoted JavaScript string literal,
    /// covering backslashes, quotes, CR/LF, and JS line separators U+2028/U+2029.
    /// </summary>
    public static string EscapeJavaScriptString(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new System.Text.StringBuilder(value.Length + 8);
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Performs single-pass placeholder substitution so user content containing literal
    /// tokens like <c>[IsGroup]</c> or <c>[Message]</c> is never re-expanded.
    /// </summary>
    public static string InjectAutomationScript(string baseScript, string target, string message, bool isGroup)
    {
        var escapedTarget = EscapeJavaScriptString(target);
        var escapedMessage = EscapeJavaScriptString(message);
        var groupLiteral = isGroup ? "true" : "false";

        return System.Text.RegularExpressions.Regex.Replace(
            baseScript,
            @"\[UserName\]|\[Message\]|\[IsGroup\]",
            match => match.Value switch
            {
                "[UserName]" => escapedTarget,
                "[Message]" => escapedMessage,
                "[IsGroup]" => groupLiteral,
                _ => match.Value
            });
    }
}
