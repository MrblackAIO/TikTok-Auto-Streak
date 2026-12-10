using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TiktokStreakSaver.Services;

#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public class GitHubAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = string.Empty;

    [JsonPropertyName("assets")]
    public GitHubAsset[] Assets { get; set; } = [];
}

#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public class UpdateInfo
{
    public bool HasUpdate { get; set; }
    public string LatestVersion { get; set; } = string.Empty;
    public string Changelog { get; set; } = string.Empty;
    public string ReleaseUrl { get; set; } = string.Empty;
    public string? ApkDownloadUrl { get; set; }
    public string? IpaDownloadUrl { get; set; }
}

[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(GitHubAsset))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
internal partial class UpdateJsonContext : JsonSerializerContext;

/// <summary>
/// Pure helper methods for parsing GitHub release payloads and redirect tags without reflection.
/// </summary>
#if ANDROID || IOS
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
#endif
public static class UpdateReleaseParser
{
    public static string NormalizeVersion(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? string.Empty
            : raw.Trim().TrimStart('v', 'V');

    public static UpdateInfo? ParseRelease(GitHubRelease? release, string? currentVersionStr, bool isIos)
    {
        if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            return null;

        string remoteVersionStr = NormalizeVersion(release.TagName);
        string localVersionStr = NormalizeVersion(currentVersionStr);

        if (!Version.TryParse(remoteVersionStr, out var remoteVersion) ||
            !Version.TryParse(localVersionStr, out var localVersion))
        {
            return null;
        }

        var assets = release.Assets ?? [];
        var apkAsset = assets.FirstOrDefault(a =>
                (a.Name.StartsWith("TikTok-AutoStreak", StringComparison.OrdinalIgnoreCase) ||
                 a.Name.StartsWith("StreakSaver-", StringComparison.OrdinalIgnoreCase)) &&
                a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a =>
                a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));

        var ipaAsset = assets.FirstOrDefault(a =>
            a.Name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase));

        bool hasPlatformRelease = isIos ? ipaAsset != null : apkAsset != null;

        return new UpdateInfo
        {
            HasUpdate = hasPlatformRelease && remoteVersion > localVersion,
            LatestVersion = remoteVersionStr,
            Changelog = release.Body ?? string.Empty,
            ReleaseUrl = release.HtmlUrl ?? string.Empty,
            ApkDownloadUrl = apkAsset?.BrowserDownloadUrl,
            IpaDownloadUrl = ipaAsset?.BrowserDownloadUrl
        };
    }

    public static string? ParseTagFromRedirectLocation(Uri? location)
    {
        if (location == null)
            return null;

        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        if (string.IsNullOrWhiteSpace(path))
            return null;

        const string marker = "/releases/tag/";
        var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        var tag = path[(idx + marker.Length)..].Trim().TrimEnd('/');
        var queryIdx = tag.IndexOf('?');
        if (queryIdx >= 0)
            tag = tag[..queryIdx];

        var normalized = NormalizeVersion(tag);
        return Version.TryParse(normalized, out _) ? normalized : null;
    }

    public static UpdateInfo? BuildFallbackReleaseInfo(
        string? remoteVersionStr,
        string? currentVersionStr,
        string? verifiedApkUrl,
        string releasePageUrl)
    {
        var remoteNorm = NormalizeVersion(remoteVersionStr);
        var localNorm = NormalizeVersion(currentVersionStr);

        if (!Version.TryParse(remoteNorm, out var remoteVersion) ||
            !Version.TryParse(localNorm, out var localVersion))
        {
            return null;
        }

        return new UpdateInfo
        {
            HasUpdate = !string.IsNullOrWhiteSpace(verifiedApkUrl) && remoteVersion > localVersion,
            LatestVersion = remoteNorm,
            Changelog = string.Empty,
            ReleaseUrl = releasePageUrl,
            ApkDownloadUrl = verifiedApkUrl
        };
    }

    /// <summary>
    /// Returns true when the GitHub release body contains block-level HTML formatting tags
    /// (e.g. &lt;h2&gt;, &lt;ul&gt;, &lt;li&gt;, &lt;p&gt;, &lt;blockquote&gt;, &lt;hr&gt;).
    /// </summary>
    public static bool IsHtmlReleaseNotes(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return false;

        return Regex.IsMatch(
            content,
            @"<\s*(h[1-6]|ul|ol|li|p|div|blockquote|hr|details|summary|table)\b",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Strips active content (&lt;script&gt;, &lt;style&gt;, &lt;iframe&gt;, inline event handlers,
    /// javascript: URLs) and removes a redundant leading "What's New" heading before rendering
    /// release-note HTML inside the themed WebView.
    /// </summary>
    public static string SanitizeReleaseHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        string cleaned = Regex.Replace(
            html,
            @"<\s*(script|style|iframe|object|embed|form)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
            string.Empty,
            RegexOptions.IgnoreCase);

        cleaned = Regex.Replace(
            cleaned,
            @"<\s*(script|style|iframe|object|embed)\b[^>]*\/?>",
            string.Empty,
            RegexOptions.IgnoreCase);

        cleaned = Regex.Replace(
            cleaned,
            @"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
            string.Empty,
            RegexOptions.IgnoreCase);

        cleaned = Regex.Replace(
            cleaned,
            @"javascript\s*:",
            string.Empty,
            RegexOptions.IgnoreCase);

        // Strip leading redundant "What's New..." heading (already shown in dialog header).
        cleaned = Regex.Replace(
            cleaned,
            @"^\s*<\s*h[12]\b[^>]*>[^<]*what['’]?s\s+new[^<]*<\s*/\s*h[12]\s*>",
            string.Empty,
            RegexOptions.IgnoreCase);

        return cleaned.Trim();
    }
}
