using System.Text.Json;

namespace TiktokStreakSaver.Services;

/// <summary>
/// Checks GitHub releases for updates (MrblackAIO/TikTok-Auto-Streak).
/// Uses compile-time JSON source generation for R8/trimming safety and falls back
/// to GitHub's non-API release redirect if api.github.com is rate-limited.
/// </summary>
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public class UpdateService
{
    private static readonly HttpClient HttpClient = CreateApiClient();
    private static readonly HttpClient NoRedirectClient = CreateNoRedirectClient();
    private const string RepoOwner = "MrblackAIO";
    private const string RepoName = "TikTok-Auto-Streak";
    private static readonly string ApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private static readonly string WebLatestUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    private static HttpClient CreateApiClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("User-Agent", "TikTokAutoStreak/2.0");
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return client;
    }

    private static HttpClient CreateNoRedirectClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("User-Agent", "TikTokAutoStreak/2.0");
        return client;
    }

    public async Task<UpdateInfo?> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var currentVersion = AppInfo.Current.VersionString;
#if IOS
        const bool isIos = true;
#else
        const bool isIos = false;
#endif

        try
        {
            using var response = await HttpClient.GetAsync(ApiUrl, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var release = await JsonSerializer.DeserializeAsync(
                    stream,
                    UpdateJsonContext.Default.GitHubRelease,
                    cancellationToken);

                var parsed = UpdateReleaseParser.ParseRelease(release, currentVersion, isIos);
                if (parsed != null)
                    return parsed;
            }
            else
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[UpdateService] GitHub API returned {(int)response.StatusCode} ({response.ReasonPhrase}); trying web redirect fallback");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UpdateService] API check failed: {ex.Message}; trying web redirect fallback");
        }

#if !IOS
        return await TryCheckViaWebRedirectAsync(currentVersion, cancellationToken);
#else
        return null;
#endif
    }

    private static async Task<UpdateInfo?> TryCheckViaWebRedirectAsync(string currentVersion, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, WebLatestUrl);
            using var response = await NoRedirectClient.SendAsync(request, cancellationToken);

            // Some proxies/CDNs disallow HEAD or resolve differently; fall back to header-only GET if not 3xx.
            Uri? location = response.Headers.Location;
            if (location == null && (int)response.StatusCode is not (>= 300 and < 400))
            {
                using var getRequest = new HttpRequestMessage(HttpMethod.Get, WebLatestUrl);
                using var getResponse = await NoRedirectClient.SendAsync(
                    getRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                location = getResponse.Headers.Location;
            }

            var remoteVersion = UpdateReleaseParser.ParseTagFromRedirectLocation(location);
            if (string.IsNullOrEmpty(remoteVersion))
                return null;

            string releasePageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/tag/v{remoteVersion}";
            if (!Version.TryParse(remoteVersion, out var parsedRemote) ||
                !Version.TryParse(UpdateReleaseParser.NormalizeVersion(currentVersion), out var parsedLocal) ||
                parsedRemote <= parsedLocal)
            {
                return UpdateReleaseParser.BuildFallbackReleaseInfo(remoteVersion, currentVersion, null, releasePageUrl);
            }

            string[] candidateAssetUrls =
            [
                $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{remoteVersion}/TikTok-AutoStreak-v{remoteVersion}.apk",
                $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{remoteVersion}/TikTok-AutoStreak.apk"
            ];

            string? verifiedApkUrl = null;
            foreach (var candidateUrl in candidateAssetUrls)
            {
                if (await UrlExistsAsync(candidateUrl, cancellationToken))
                {
                    verifiedApkUrl = candidateUrl;
                    break;
                }
            }

            return UpdateReleaseParser.BuildFallbackReleaseInfo(
                remoteVersion, currentVersion, verifiedApkUrl, releasePageUrl);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UpdateService] Web redirect fallback failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<bool> UrlExistsAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await HttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> DownloadApkAsync(string url, string version, IProgress<double> progress, CancellationToken cancellationToken = default)
    {
        try
        {
            string fileName = $"StreakSaver-{version}.apk";
            string destPath = Path.Combine(FileSystem.CacheDirectory, fileName);

            using var downloadClient = new HttpClient();
            downloadClient.DefaultRequestHeaders.Add("User-Agent", "TiktokStreakSaver/1.0");
            downloadClient.Timeout = TimeSpan.FromMinutes(10);

            using var response = await downloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            long downloadedBytes = 0;

            using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

            byte[] buffer = new byte[8192];
            int bytesRead;
            while ((bytesRead = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                downloadedBytes += bytesRead;
                if (totalBytes > 0)
                    progress.Report((double)downloadedBytes / totalBytes);
            }

            return destPath;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> GetChangelogForVersionAsync(string version)
    {
        try
        {
            string tag = version.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? version : $"v{version}";
            string url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/tags/{tag}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", "TiktokStreakSaver/1.0");

            using var response = await HttpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync();
            var release = await JsonSerializer.DeserializeAsync(stream, UpdateJsonContext.Default.GitHubRelease);
            return string.IsNullOrWhiteSpace(release?.Body) ? null : release.Body;
        }
        catch
        {
            return null;
        }
    }
}
