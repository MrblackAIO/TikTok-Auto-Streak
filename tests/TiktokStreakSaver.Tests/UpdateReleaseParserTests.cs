using System.Text.Json;
using TiktokStreakSaver.Services;
using Xunit;

namespace TiktokStreakSaver.Tests;

public class UpdateReleaseParserTests
{
    [Fact]
    public void UpdateJsonContext_DeserializesGitHubReleaseWithoutReflection()
    {
        const string json = """
            {
              "tag_name": "v2.0.22",
              "body": "Bug fixes and improvements",
              "html_url": "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/tag/v2.0.22",
              "assets": [
                {
                  "name": "TikTok-AutoStreak-v2.0.22.apk",
                  "browser_download_url": "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/download/v2.0.22/TikTok-AutoStreak-v2.0.22.apk",
                  "size": 12345678
                },
                {
                  "name": "TikTok-AutoStreak-v2.0.22.ipa",
                  "browser_download_url": "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/download/v2.0.22/TikTok-AutoStreak-v2.0.22.ipa",
                  "size": 23456789
                }
              ]
            }
            """;

        var release = JsonSerializer.Deserialize(json, UpdateJsonContext.Default.GitHubRelease);
        Assert.NotNull(release);

        var androidInfo = UpdateReleaseParser.ParseRelease(release, "2.0.20", isIos: false);
        Assert.NotNull(androidInfo);
        Assert.True(androidInfo!.HasUpdate);
        Assert.Equal("2.0.22", androidInfo.LatestVersion);
        Assert.EndsWith(".apk", androidInfo.ApkDownloadUrl);

        var sameVersionInfo = UpdateReleaseParser.ParseRelease(release, "2.0.22", isIos: false);
        Assert.NotNull(sameVersionInfo);
        Assert.False(sameVersionInfo!.HasUpdate);
    }

    [Fact]
    public void ParseRelease_RequiresPlatformAsset()
    {
        var release = new GitHubRelease
        {
            TagName = "v2.0.22",
            Assets =
            [
                new GitHubAsset { Name = "notes.txt", BrowserDownloadUrl = "https://example.com/notes.txt" }
            ]
        };

        var info = UpdateReleaseParser.ParseRelease(release, "2.0.20", isIos: false);
        Assert.NotNull(info);
        Assert.False(info!.HasUpdate);
    }

    [Fact]
    public void ParseTagFromRedirectLocation_ExtractsNormalizedVersion()
    {
        var uri = new Uri("https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/tag/v2.0.22?source=latest");
        Assert.Equal("2.0.22", UpdateReleaseParser.ParseTagFromRedirectLocation(uri));

        var relative = new Uri("/MrblackAIO/TikTok-Auto-Streak/releases/tag/v2.0.23/", UriKind.Relative);
        Assert.Equal("2.0.23", UpdateReleaseParser.ParseTagFromRedirectLocation(relative));

        Assert.Null(UpdateReleaseParser.ParseTagFromRedirectLocation(new Uri("https://github.com/MrblackAIO/TikTok-Auto-Streak")));
    }

    [Fact]
    public void BuildFallbackReleaseInfo_SetsHasUpdateOnlyWithVerifiedApkAndNewerVersion()
    {
        var update = UpdateReleaseParser.BuildFallbackReleaseInfo(
            "2.0.22",
            "2.0.20",
            "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/download/v2.0.22/TikTok-AutoStreak-v2.0.22.apk",
            "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/tag/v2.0.22");

        Assert.NotNull(update);
        Assert.True(update!.HasUpdate);
        Assert.Equal("2.0.22", update.LatestVersion);

        var unverified = UpdateReleaseParser.BuildFallbackReleaseInfo(
            "2.0.22",
            "2.0.20",
            null,
            "https://github.com/MrblackAIO/TikTok-Auto-Streak/releases/tag/v2.0.22");
        Assert.NotNull(unverified);
        Assert.False(unverified!.HasUpdate);
    }

    [Fact]
    public void IsHtmlReleaseNotes_DistinguishesHtmlFromMarkdown()
    {
        Assert.True(UpdateReleaseParser.IsHtmlReleaseNotes("<h2>What's New</h2><ul><li>Fix</li></ul>"));
        Assert.False(UpdateReleaseParser.IsHtmlReleaseNotes("## What's New\n- Fix **bug**"));
        Assert.False(UpdateReleaseParser.IsHtmlReleaseNotes("   "));
    }

    [Fact]
    public void SanitizeReleaseHtml_RemovesUnsafeTagsAndLeadingWhatsNewHeading()
    {
        const string dirty = """
            <h2>🔥 What's New in v2.0.23</h2>
            <script>alert('xss')</script>
            <h3>Bug Fixes</h3>
            <ul><li onclick="evil()"><strong>Fix</strong> alert</li></ul>
            """;

        var clean = UpdateReleaseParser.SanitizeReleaseHtml(dirty);
        Assert.DoesNotContain("<script", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("What's New", clean, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<h3>Bug Fixes</h3>", clean);
        Assert.Contains("<li><strong>Fix</strong> alert</li>", clean);
    }
}
