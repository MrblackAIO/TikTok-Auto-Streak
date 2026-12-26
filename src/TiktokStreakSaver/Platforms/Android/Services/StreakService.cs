using Android.App;
using Android.Content;
using Android.OS;
using Android.Webkit;
using Android.Runtime;
using AndroidX.Core.App;
using Android.Content.PM;
using Java.Interop;
using TiktokStreakSaver.Models;
using TiktokStreakSaver.Services;
using TiktokStreakSaver.Platforms.Android;
using WebView = Android.Webkit.WebView;

namespace TiktokStreakSaver.Platforms.Android.Services;

[Service(Name = AppConstants.PackageName + ".Services.StreakService", ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync)]
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public class StreakService : Service
{
    private const string ChannelId = "streak_service_channel";
    private const string ChannelName = "Streak Service";
    /// <summary>Ongoing foreground + completion / offline alerts that should be visible (not Low importance).</summary>
    private const string StatusChannelId = "streak_status_channel";
    private const string StatusChannelName = "Streak status";
    private const int NotificationId = 1001;

    private WebView? _webView;
    private Handler? _mainHandler;
    private SettingsService? _settingsService;
    private SessionService? _sessionService;
    private List<FriendConfig>? _friendsToProcess;
    private int _currentFriendIndex;
    private StreakRunResult? _runResult;
    private HashSet<string>? _targetFriendIds;
    private PowerManager.WakeLock? _wakeLock;
    private string _baseScript = string.Empty;
    private readonly List<string> _disabledUsernames = new();
    private bool _headerDetectionBroken = false;

    private const string MessagesUrlClean = "https://www.tiktok.com/messages";
    private const string MessagesUrlLangEn = "https://www.tiktok.com/messages?lang=en";
    private const int MaxPageLoadAttempts = 3;
    private int _pageLoadAttempts = 0;
    private int _navGeneration = 0;
    private int _lastMainFrameHttpStatus = 0;
    private string? _lastMainFrameError = null;

    // ── Randomized Normal Messages state ──
    private List<string>? _shuffledNormalMessages;
    private int _normalMessageIndex = 0;

    private readonly Random _rng = new();

    // ── Service lifecycle flags ──
    private bool _isCancelRequested = false;
    private bool _automationStarted = false;
    private bool _isCompleted = false;
    private bool _overrideCooldown = false;
    private bool _isRetryOrRecoveryRun = false;
    private DateTime? _expectedTargetDate = null;

    // ── Run-level mutex: prevents concurrent automation sessions ──
    private static volatile bool _isRunning = false;
    private static int _runGeneration = 0;
    private static readonly object _runLock = new();

    /// <summary>
    /// True while an automation session is active. Checked by StreakScheduler.RunNow
    /// and OnStartCommand to prevent overlapping runs.
    /// </summary>
    public static bool IsRunning => _isRunning;

    private int _cooldownSkippedCount = 0;

    private int _failureAttemptsForCurrentFriend;
    private const int MaxSendAttemptsPerFriend = 4;
    private bool _allowSendRetries = true;

    private static readonly object LogLock = new();
    private static readonly List<string> _logs = new();

    public static List<string> GetLogs()
    {
        lock (LogLock)
            return new List<string>(_logs);
    }

    public static void ClearLogs()
    {
        lock (LogLock)
            _logs.Clear();
    }

    private static void AppLog(string phase, string username, string message)
    {
        var entry = $"[{AppTime.Now:HH:mm:ss}] [{phase}] [{username}] {message}";
        lock (LogLock)
            _logs.Add(entry);
        System.Diagnostics.Debug.WriteLine(entry);
    }

    public override void OnCreate()
    {
        base.OnCreate();

        // Create notification channel FIRST before anything else
        CreateNotificationChannel();
        CreateStatusNotificationChannel();
        StreakSoundNotificationHelper.CreateStreakNotificationChannel(this);

        _mainHandler = new Handler(Looper.MainLooper!);
        _settingsService = new SettingsService();
        _sessionService = new SessionService();
        AcquireWakeLock();

        // Start foreground IMMEDIATELY in OnCreate to avoid ANR
        StartForegroundServiceImmediate();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == "STOP_SERVICE")
        {
            _isCancelRequested = true;
            AppLog("SYSTEM", "-", "Service stop requested by user");
            CompleteService(false, "Run stopped by user.");
            return StartCommandResult.NotSticky;
        }

        // Ensure we're in foreground mode (in case OnCreate didn't complete it)
        StartForegroundServiceImmediate();

        bool isRetry = intent?.GetBooleanExtra(StreakScheduler.ExtraIsRetry, false) ?? false;
        bool isRecovery = intent?.GetBooleanExtra(StreakScheduler.ExtraIsRecovery, false) ?? false;
        long targetDateTicks = intent?.GetLongExtra(StreakScheduler.ExtraTargetDateTicks, 0L) ?? 0L;
        DateTime? expectedTargetDate = targetDateTicks > 0L
            ? new DateTime(targetDateTicks, DateTimeKind.Unspecified).Date
            : null;
        bool isRetryOrRecovery = isRetry || isRecovery;

        if (isRetryOrRecovery)
        {
            var settings = _settingsService ?? new SettingsService();
            var now = AppTime.Now;
            bool dateMismatch = expectedTargetDate.HasValue && expectedTargetDate.Value.Date != now.Date;
            if (dateMismatch || !settings.IsOfflineRecoveryAllowedForCurrentSchedule(now))
            {
                AppLog("SYSTEM", "-", "Discarded stale/cross-midnight retry or recovery run");
                settings.ClearRetryAndOfflineRecoveryState();
                OfflineRecoveryJobService.Cancel(this);
                if (!_isRunning)
                {
                    _isCompleted = true;
                    StopForeground(StopForegroundFlags.Remove);
                    StopSelf();
                }
                return StartCommandResult.NotSticky;
            }
        }

        // ── Run-level mutex: ignore duplicate starts while a session is active ──
        // IMPORTANT: Do not StopSelf() here — a second start (e.g. alarm + Run now) would kill the in-flight run.
        lock (_runLock)
        {
            if (_isRunning)
            {
                AppLog("SYSTEM", "-", "OnStartCommand ignored — automation already running");
                return StartCommandResult.NotSticky;
            }
            _isRunning = true;
            _runGeneration++;
        }

        _overrideCooldown = intent?.GetBooleanExtra(StreakScheduler.ExtraOverrideCooldown, false) ?? false;
        _isRetryOrRecoveryRun = isRetryOrRecovery;
        _expectedTargetDate = expectedTargetDate;

        var targetIds = intent?.GetStringExtra(StreakScheduler.ExtraTargetFriendIds);
        _targetFriendIds = string.IsNullOrWhiteSpace(targetIds)
            ? null
            : targetIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
        _isCancelRequested = false;

        // Start the WebView automation on main thread
        _mainHandler?.Post(StartWebViewAutomation);

        // Sticky: if Android kills the service mid-run, the system will recreate
        // the service so the run can resume.
        return StartCommandResult.Sticky;
    }

    private void StartForegroundServiceImmediate()
    {
        try
        {
            var notification = CreateNotification("Preparing to send streaks...");

            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                // Android 10+ requires specifying the foreground service type
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StartForeground error: {ex.Message}");
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        // Safety net: release the run-level mutex if the service is destroyed
        // without CompleteService being called (e.g. system kill while WebView is loading).
        lock (_runLock)
        {
            _isRunning = false;
        }

        // Re-arm AlarmManager if destroyed prematurely while scheduling is enabled
        try
        {
            if (!_isCompleted && (_settingsService?.IsScheduled() ?? new SettingsService().IsScheduled()))
            {
                StreakScheduler.ScheduleNextRun(this);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"StreakService OnDestroy reschedule error: {ex.Message}");
        }

        ReleaseWakeLock();
        CleanupWebView();
        base.OnDestroy();
    }

    private void AcquireWakeLock()
    {
        var powerManager = (PowerManager?)GetSystemService(PowerService);
        _wakeLock = powerManager?.NewWakeLock(WakeLockFlags.Partial, "TiktokStreakSaver::StreakWakeLock");
        // 30 minute ceiling — generous upper bound for a normal run with a large friend list.
        _wakeLock?.Acquire(30L * 60 * 1000);
    }

    private void ReleaseWakeLock()
    {
        if (_wakeLock?.IsHeld == true)
        {
            _wakeLock.Release();
        }
    }

    private void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
            if (notificationManager == null) return;

            // Check if channel already exists
            var existingChannel = notificationManager.GetNotificationChannel(ChannelId);
            if (existingChannel != null) return;

            var channel = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
            {
                Description = "Notification channel for streak service"
            };
            channel.SetShowBadge(false);

            notificationManager?.CreateNotificationChannel(channel);
        }
    }

    private void CreateStatusNotificationChannel()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
            if (notificationManager == null) return;

            if (notificationManager.GetNotificationChannel(StatusChannelId) != null) return;

            var channel = new NotificationChannel(StatusChannelId, StatusChannelName, NotificationImportance.Default)
            {
                Description = "Run results and connection issues"
            };
            notificationManager.CreateNotificationChannel(channel);
        }
    }

    private Notification CreateNotification(string message)
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        var pendingIntent = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle("TikTok AutoStreak")
            .SetContentText(message)
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(message))
            .SetSmallIcon(Resource.Drawable.ic_notification)
            .SetContentIntent(pendingIntent)
            .SetOngoing(true)
            .SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate)
            .SetCategory(NotificationCompat.CategoryService)
            .SetPriority(NotificationCompat.PriorityLow)
            .SetProgress(0, 0, true);

        return builder.Build()!;
    }

    private void UpdateNotification(string message, int progress = -1, int max = 0)
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        var pendingIntent = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle("TikTok AutoStreak")
            .SetContentText(message)
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(message))
            .SetSmallIcon(Resource.Drawable.ic_notification)
            .SetContentIntent(pendingIntent)
            .SetOngoing(true)
            .SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate)
            .SetCategory(NotificationCompat.CategoryService)
            .SetPriority(NotificationCompat.PriorityLow);

        if (progress >= 0 && max > 0)
            builder!.SetProgress(max, progress, false);
        else
            builder!.SetProgress(0, 0, true);

        var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
        notificationManager?.Notify(NotificationId, builder.Build()!);
    }

    private async void StartWebViewAutomation()
    {
        try
        {
            _automationStarted = false;
            _headerDetectionBroken = false;
            _disabledUsernames.Clear();
            _failureAttemptsForCurrentFriend = 0;
            _pageLoadAttempts = 0;
            _navGeneration = 0;
            _lastMainFrameHttpStatus = 0;
            _lastMainFrameError = null;

            _currentFriendIndex = 0;
            var isTargetedRetry = _targetFriendIds is { Count: > 0 };
            _runResult = new StreakRunResult { IsTargetedRetry = isTargetedRetry };
            _cooldownSkippedCount = 0;
            ClearLogs();

            _friendsToProcess = new List<FriendConfig>();

            var allEnabled = _settingsService?.GetEnabledFriends() ?? new List<FriendConfig>();
            if (isTargetedRetry)
            {
                allEnabled = allEnabled
                    .Where(friend => _targetFriendIds!.Contains(friend.Id))
                    .ToList();
                AppLog("SYSTEM", "-", $"Targeted retry requested for {_targetFriendIds!.Count} IDs; {allEnabled.Count} enabled targets matched");
            }
            var today = AppTime.Today;

            if (_overrideCooldown)
            {
                AppLog("SYSTEM", "-", "Manual Override active — ignoring same-day cooldown");
            }

            foreach (var friend in allEnabled)
            {
                if (!isTargetedRetry &&
                    !_overrideCooldown &&
                    friend.LastMessageSent.HasValue &&
                    friend.LastMessageSent.Value.Date == today)
                {
                    _cooldownSkippedCount++;
                    AppLog("SKIP", $"@{friend.Username}",
                        $"Already messaged today at {friend.LastMessageSent.Value:HH:mm}");
                }
                else
                {
                    _friendsToProcess.Add(friend);
                }
            }

            ApplyChatPriority(_friendsToProcess);

            // Initialize randomized message pool if user opted in.
            if (_settingsService?.GetRandomizeNormalMessages() == true)
            {
                _shuffledNormalMessages = new List<string>(SettingsService.BuiltInStreakMessages);
                ShuffleList(_shuffledNormalMessages);
                _normalMessageIndex = 0;
                AppLog("SYSTEM", "-", $"Randomized messages enabled: {_shuffledNormalMessages.Count} variants loaded");
            }
            else
            {
                _shuffledNormalMessages = null;
            }

            AppLog("SYSTEM", "-",
                $"Starting automation: {_friendsToProcess.Count} to process, {_cooldownSkippedCount} skipped (already sent today)");

            if (_friendsToProcess.Count == 0)
            {
                var msg = _cooldownSkippedCount > 0
                    ? $"All {_cooldownSkippedCount} friends already messaged today"
                    : isTargetedRetry
                        ? "No matching enabled retry targets"
                    : "No friends configured";
                CompleteService(_cooldownSkippedCount > 0, msg);
                return;
            }

            if (!NetworkConnectivity.HasWifiOrCellularInternet(this))
            {
                CompleteSkippedNoNetwork();
                return;
            }

            UpdateNotification("Preparing automation...");

            using var resourceStream = await FileSystem.OpenAppPackageFileAsync("tiktok_automation.js");
            using var reader = new StreamReader(resourceStream);
            this._baseScript = await reader.ReadToEndAsync();
            this._baseScript = string.Join("\n", this._baseScript.Split('\n').Where(line => !line.TrimStart().StartsWith("//")));
            this._baseScript = System.Text.RegularExpressions.Regex.Replace(this._baseScript, @"\s+", " ").Trim();

            // Reuse the UA captured at login time so cookies stay valid; fall back to a modern Chrome desktop UA.
            var sessionService = new SessionService();
            var loginUa = sessionService.GetLoginUserAgent()
                ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

            // WebView must be created on a thread with a Looper. Some OEM builds
            // (HyperOS) crash or refuse navigation when it is constructed off the UI thread.
            _mainHandler!.Post(() =>
            {
                try
                {
                    _webView = new WebView(this);
                    _webView.ResumeTimers();
                    _webView.Settings.JavaScriptEnabled = true;
                    _webView.Settings.DomStorageEnabled = true;
                    _webView.Settings.DatabaseEnabled = true;
                    _webView.Settings.CacheMode = CacheModes.Normal;
                    _webView.Settings.UserAgentString = loginUa;

                    _webView.Settings.SetSupportZoom(false);
                    _webView.Settings.BuiltInZoomControls = false;
                    _webView.Settings.UseWideViewPort = false;
                    _webView.Settings.LoadWithOverviewMode = false;
                    _webView.SetInitialScale(100);

                    // Layout() takes physical pixels. Scale the 1920×1080 CSS viewport by
                    // density so TikTok's virtualized inbox still has a full desktop size.
                    var dm = Resources?.DisplayMetrics;
                    float density = dm?.Density ?? 2.0f;
                    int widthPx = (int)(1920 * density);
                    int heightPx = (int)(1080 * density);
                    _webView.Layout(0, 0, widthPx, heightPx);

                    var cookieManager = CookieManager.Instance;
                    cookieManager?.SetAcceptCookie(true);
                    cookieManager?.SetAcceptThirdPartyCookies(_webView, true);
                    cookieManager?.Flush();

                    _webView.SetWebViewClient(new StreakWebViewClient(this));
                    _webView.AddJavascriptInterface(new StreakJsInterface(this), "StreakApp");
                    LoadMessagesAttempt(attemptNumber: 1, useCacheBust: false, clearHttpCache: false, url: MessagesUrlClean);
                }
                catch (Exception ex)
                {
                    CompleteService(false, $"Error initializing WebView on MainThread: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            CompleteService(false, $"Error starting WebView: {ex.Message}");
        }
    }

    private void CleanupWebView()
    {
        _mainHandler?.Post(() =>
        {
            _webView?.StopLoading();
            _webView?.Destroy();
            _webView = null;
        });
    }

    private void LoadMessagesAttempt(int attemptNumber, bool useCacheBust, bool clearHttpCache, string url)
    {
        if (_isCancelRequested || _isCompleted || _webView == null) return;

        _pageLoadAttempts = attemptNumber;
        _automationStarted = false;
        _lastMainFrameHttpStatus = 0;
        _lastMainFrameError = null;
        int navGen = ++_navGeneration;

        try
        {
            if (clearHttpCache)
            {
                // Clear HTTP cache only (includeDiskFiles: false keeps session cookies/localStorage intact).
                _webView.ClearCache(false);
                AppLog("RECOVERY", "-", "Cleared WebView HTTP cache (session cookies preserved)");
            }

            _webView.Settings.CacheMode = useCacheBust ? CacheModes.NoCache : CacheModes.Normal;
            AppLog("NAVIGATION", "-", $"Loading {url} (attempt {attemptNumber}/{MaxPageLoadAttempts}, cache={(useCacheBust ? "no-cache" : "normal")})");
            _webView.LoadUrl(url);

            _mainHandler?.PostDelayed(() =>
            {
                if (_isCancelRequested || _isCompleted || navGen != _navGeneration || _automationStarted)
                    return;

                var currentUrl = _webView?.Url ?? "";
                if (!currentUrl.Contains("tiktok.com/messages"))
                {
                    if (OfflineRecoveryPolicy.ShouldMarkNoNetworkForNavigationFailure(
                            NetworkConnectivity.HasWifiOrCellularInternet(this),
                            NetworkConnectivity.HasWifiOrCellularValidatedInternet(this)))
                    {
                        AppLog("NETWORK", "-", "Navigation failed without validated internet — arming offline recovery");
                        CompleteSkippedNoNetwork();
                        return;
                    }

                    TryReloadMessagesPageOrFail("Could not navigate to tiktok.com/messages");
                }
            }, 15000);
        }
        catch (Exception ex)
        {
            TryReloadMessagesPageOrFail($"WebView load error: {ex.Message}");
        }
    }

    private void TryReloadMessagesPageOrFail(string reason)
    {
        if (_isCancelRequested || _isCompleted) return;

        if (_pageLoadAttempts >= MaxPageLoadAttempts)
        {
            if (OfflineRecoveryPolicy.ShouldMarkNoNetworkForNavigationFailure(
                    NetworkConnectivity.HasWifiOrCellularInternet(this),
                    NetworkConnectivity.HasWifiOrCellularValidatedInternet(this)))
            {
                AppLog("NETWORK", "-", $"Aborting after {_pageLoadAttempts}/{MaxPageLoadAttempts} attempts without validated internet — arming offline recovery");
                CompleteSkippedNoNetwork();
                return;
            }

            AppLog("FAIL", "-", $"Aborting run after {_pageLoadAttempts}/{MaxPageLoadAttempts} page attempts: {reason} (no friends modified)");
            CompleteService(false, $"{reason}. Please try again shortly or switch networks.");
            return;
        }

        int nextAttempt = _pageLoadAttempts + 1;
        int delayMs = nextAttempt == 2 ? 4000 : 8000;
        string nextUrl = nextAttempt == 2 ? MessagesUrlLangEn : MessagesUrlClean;
        bool clearHttpCache = nextAttempt >= 3;
        int scheduledGen = ++_navGeneration;
        _automationStarted = false;

        AppLog("RECOVERY", "-", $"{reason} — reloading in {delayMs / 1000}s (attempt {nextAttempt}/{MaxPageLoadAttempts}, url={nextUrl})");
        UpdateNotification($"TikTok error — retrying load ({nextAttempt}/{MaxPageLoadAttempts})...");

        _mainHandler?.PostDelayed(() =>
        {
            if (_isCancelRequested || _isCompleted || scheduledGen != _navGeneration)
                return;

            LoadMessagesAttempt(nextAttempt, useCacheBust: true, clearHttpCache: clearHttpCache, url: nextUrl);
        }, delayMs);
    }

    internal void OnMainFrameStarted(string url)
    {
        if (url.Contains("tiktok.com/messages", StringComparison.OrdinalIgnoreCase))
        {
            _lastMainFrameHttpStatus = 0;
            _lastMainFrameError = null;
        }
    }

    internal void OnMainFrameHttpError(int statusCode, string url)
    {
        _lastMainFrameHttpStatus = statusCode;
        _lastMainFrameError = $"HTTP {statusCode}";
        AppLog("HTTP", "-", $"Main frame HTTP {statusCode} on {url}");
    }

    internal void OnMainFrameError(string errorCode, string description, string url)
    {
        _lastMainFrameError = $"{errorCode}: {description}";
        AppLog("HTTP", "-", $"Main frame error ({errorCode}) on {url}: {description}");
    }

    internal void OnPageLoaded(string url)
    {
        if (_isCancelRequested || _isCompleted) return;

        var statusText = _lastMainFrameHttpStatus > 0 ? $"HTTP {_lastMainFrameHttpStatus}" : "ok";
        AppLog("NAVIGATION", "-", $"Loaded URL={url} ({statusText})");

        if (_lastMainFrameHttpStatus >= 400 || !string.IsNullOrEmpty(_lastMainFrameError))
        {
            if (_automationStarted) return;
            var reason = _lastMainFrameHttpStatus >= 400
                ? $"TikTok returned HTTP {_lastMainFrameHttpStatus}"
                : $"WebView load error ({_lastMainFrameError})";
            TryReloadMessagesPageOrFail(reason);
            return;
        }

        // Check if we're on the messages page
        if (url.Contains("tiktok.com/messages"))
        {
            // Guard: only start the automation chain once (first page load).
            // Subsequent friends reuse the same SPA session — inject script only (no full reload).
            if (_automationStarted) return;
            _automationStarted = true;

            UpdateNotification("Connecting to TikTok...");
            AppLog("NAVIGATION", "-", "Messages page ready");

            if (_sessionService != null && string.IsNullOrEmpty(_sessionService.GetTikTokUsername()))
            {
                _ = Task.Run(() => TikTokProfileSyncHelper.FetchAndSaveProfileViaHttpAsync(_sessionService));
                _webView?.EvaluateJavascript(TikTokProfileSyncHelper.ExtractScript, new AndroidProfileCallback(_sessionService));
            }

            // Wait a bit for the page to fully render, then start automation
            _mainHandler?.PostDelayed(ProcessNextFriend, 3000);
        }
        else if (url.Contains("login"))
        {
            AppLog("NAVIGATION", "-", "TikTok login required");
            // User needs to login
            CompleteService(false, "TikTok login required. Please login via the app first.");
        }
    }

    private void ProcessNextFriend()
    {
        if (_isCancelRequested) return;

        // When "Skip Unreachable Users" is OFF, abort the entire run on any per-user failure
        bool skipUnreachable = _settingsService?.GetSkipUnreachableUsers() ?? false;
        if (!skipUnreachable && _runResult is not null && _runResult.Failed)
        {
            CompleteService(false, $"Run stopped: {_runResult.ErrorMessage ?? _runResult.FriendsErrorMessage}");
            return;
        }

        if (_friendsToProcess == null || _currentFriendIndex >= _friendsToProcess.Count)
        {
            // All friends processed — mark success only if every friend succeeded
            var allSucceeded = _runResult?.FriendResults.All(r => r.Success) ?? false;
            var completionMessage = allSucceeded
                ? "All messages sent successfully"
                : $"{_runResult?.FriendResults.Count(r => r.Success) ?? 0} of {_runResult?.FriendResults.Count ?? 0} sent";
            CompleteService(allSucceeded, completionMessage);
            return;
        }

        var friend = _friendsToProcess[_currentFriendIndex];

        var logTarget = friend.IsGroup ? $"Group: {friend.DisplayName}" : $"@{friend.Username}";
        AppLog("PROCESS", logTarget, "Starting regular messaging");

        SendCurrentFriendMessage();
    }

    private void SendCurrentFriendMessage()
    {
        if (_isCancelRequested) return;

        var friend = _friendsToProcess![_currentFriendIndex];
        string message;

        if (_shuffledNormalMessages != null && _shuffledNormalMessages.Count > 0)
        {
            message = _shuffledNormalMessages[_normalMessageIndex % _shuffledNormalMessages.Count];
            _normalMessageIndex++;
            // Reshuffle when pool is exhausted so the same per-run sequence is not repeated.
            if (_normalMessageIndex >= _shuffledNormalMessages.Count)
            {
                ShuffleList(_shuffledNormalMessages);
                _normalMessageIndex = 0;
            }
        }
        else
        {
            var customOverride = _settingsService?.GetCustomMessageForRecipient(friend.Id);
            if (!string.IsNullOrWhiteSpace(customOverride))
            {
                message = customOverride;
                AppLog("MESSAGE", friend.IsGroup ? $"Group: {friend.DisplayName}" : $"@{friend.Username}",
                    "Using personalized custom message");
            }
            else
            {
                message = _settingsService?.GetMessageText() ?? SettingsService.DefaultMessage;
            }
        }

        var displayLabel = friend.IsGroup ? friend.DisplayName : $"@{friend.Username}";
        UpdateNotification($"{_currentFriendIndex + 1}/{_friendsToProcess.Count} \u2014 Processing: {displayLabel}",
            _currentFriendIndex, _friendsToProcess.Count);

        // For groups TikTok has no @handle, so we match the chat header by display name instead.
        var target = friend.IsGroup ? friend.DisplayName : friend.Username;
        if (string.IsNullOrWhiteSpace(target))
        {
            var error = friend.IsGroup ? "Group name is empty" : "Username is empty";
            friend.FailureCount++;
            friend.ConsecutiveFailures++;
            _settingsService?.UpdateFriend(friend);
            _runResult?.FriendResults.Add(new FriendMessageResult
            {
                FriendId = friend.Id,
                Username = target,
                Success = false,
                ErrorMessage = error
            });
            AppLog("FAIL", "-", error);
            _currentFriendIndex++;
            _mainHandler?.PostDelayed(ProcessNextFriend, 1000);
            return;
        }

        _allowSendRetries = true;
        var js = GetFriendMessageScript(target, message, friend.IsGroup);
        _webView?.EvaluateJavascript(js, null);
    }

    private void ShuffleList<T>(List<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private void ApplyChatPriority(List<FriendConfig> friends)
    {
        var priority = _settingsService?.GetChatPriority() ?? SettingsService.ChatPriorityMixed;
        if (priority == SettingsService.ChatPriorityMixed)
            return;

        bool groupsFirst = priority == SettingsService.ChatPriorityGroupsFirst;
        var ordered = friends
            .Select((friend, index) => new { friend, index })
            .OrderBy(item => item.friend.IsGroup == groupsFirst ? 0 : 1)
            .ThenBy(item => item.index)
            .Select(item => item.friend)
            .ToList();
        friends.Clear();
        friends.AddRange(ordered);
        AppLog("SYSTEM", "-", $"Chat priority applied: {priority}");
    }

    private string GetFriendMessageScript(string target, string message, bool isGroup)
    {
        return AutoDisablePolicy.InjectAutomationScript(
            this._baseScript,
            target ?? string.Empty,
            message ?? string.Empty,
            isGroup);
    }

    internal void OnMessageResult(string username, bool success, string error, int streakCount = 0)
    {
        if (_isCancelRequested) return;
        if (_friendsToProcess == null || _settingsService == null) return;

        // The JS callback reports the target it was given: a username for DMs, or the
        // display name for groups (groups have no @handle on TikTok).
        var friend = _friendsToProcess.FirstOrDefault(f =>
            (f.IsGroup && f.DisplayName.Equals(username, StringComparison.OrdinalIgnoreCase)) ||
            (!f.IsGroup && f.Username.Equals(username, StringComparison.OrdinalIgnoreCase)));

        if (friend == null)
        {
            // Target reported by JS doesn't match any friend/group in the list. This can happen
            // when TikTok returns a different casing/format. Retry the current friend
            // a few times rather than silently advancing past it.
            AppLog("WARN", $"@{username}",
                "Target from JS callback did not match any entry in the list. Retrying current friend...");
            _failureAttemptsForCurrentFriend++;
            if (_failureAttemptsForCurrentFriend < MaxSendAttemptsPerFriend)
            {
                _mainHandler?.PostDelayed(SendCurrentFriendMessage, 3000);
            }
            else
            {
                var currentFriend = _friendsToProcess[_currentFriendIndex];
                const string mismatchError = "Max retries exceeded for unmatched callback target";
                currentFriend.FailureCount++;
                currentFriend.ConsecutiveFailures++;
                _settingsService.UpdateFriend(currentFriend);
                _runResult?.FriendResults.Add(new FriendMessageResult
                {
                    FriendId = currentFriend.Id,
                    Username = currentFriend.IsGroup ? currentFriend.DisplayName : currentFriend.Username,
                    Success = false,
                    ErrorMessage = mismatchError
                });
                AppLog("FAIL", $"@{username}", mismatchError);
                _failureAttemptsForCurrentFriend = 0;
                _currentFriendIndex++;
                _mainHandler?.PostDelayed(ProcessNextFriend, 3000);
            }
            return;
        }

        var label = friend.IsGroup ? $"Group: {friend.DisplayName}" : $"@{username}";
        if (!success)
        {
            if (AutoDisablePolicy.IsPageLoadError(error))
            {
                // Page/CDN/verification error: reload at service level and do NOT penalize or disable this friend.
                _failureAttemptsForCurrentFriend = 0;
                TryReloadMessagesPageOrFail(error);
                return;
            }

            bool isHeaderUnreadable = AutoDisablePolicy.IsHeaderUnreadableError(error);
            if (isHeaderUnreadable)
            {
                _headerDetectionBroken = true;
                AppLog("WARN", label, "TikTok chat header could not be detected — auto-disable paused for this run");
            }

            int maxAttempts = AutoDisablePolicy.GetMaxAttemptsForError(error, MaxSendAttemptsPerFriend);
            _failureAttemptsForCurrentFriend++;
            if (_allowSendRetries && _failureAttemptsForCurrentFriend < maxAttempts)
            {
                AppLog("RETRY", label,
                    $"Attempt {_failureAttemptsForCurrentFriend}/{maxAttempts}: {error}");
                _mainHandler?.PostDelayed(SendCurrentFriendMessage, 3000);
                return;
            }

            friend.FailureCount++;
            friend.ConsecutiveFailures++;
            AppLog("FAIL", label, error);

            bool isUserNotFound = AutoDisablePolicy.IsUserNotFoundError(error);
            if (isUserNotFound && !_isRetryOrRecoveryRun && !_headerDetectionBroken)
            {
                friend.ConsecutiveNotFoundDays = AutoDisablePolicy.ComputeNextMissingDays(
                    friend.LastNotFoundDate,
                    friend.ConsecutiveNotFoundDays,
                    AppTime.Today);
                friend.LastNotFoundDate = AppTime.Today;
            }

            bool skipUnreachable = _settingsService.GetSkipUnreachableUsers();
            if (AutoDisablePolicy.ShouldAutoDisable(
                    skipUnreachable,
                    error,
                    _isRetryOrRecoveryRun,
                    _headerDetectionBroken,
                    friend.ConsecutiveNotFoundDays))
            {
                friend.IsEnabled = false;
                _disabledUsernames.Add(label);
                AppLog("DISABLED", label,
                    $"Auto-disabled — not found in chat list for {friend.ConsecutiveNotFoundDays} consecutive days");
            }
            _settingsService.UpdateFriend(friend);

            _runResult?.FriendResults.Add(new FriendMessageResult
            {
                FriendId = friend.Id,
                Username = username,
                Success = false,
                ErrorMessage = error
            });

            _failureAttemptsForCurrentFriend = 0;
            _currentFriendIndex++;
            UpdateNotification($"{_currentFriendIndex}/{_friendsToProcess.Count} : Failed: {label}", _currentFriendIndex, _friendsToProcess.Count);
            _mainHandler?.PostDelayed(ProcessNextFriend, 3000);
            return;
        }

        bool alreadySentTodayBeforeSend = friend.LastMessageSent.HasValue
                                          && friend.LastMessageSent.Value.Date == AppTime.Today;
        friend.SuccessCount++;
        friend.ConsecutiveFailures = 0;
        friend.ConsecutiveNotFoundDays = 0;
        friend.LastNotFoundDate = null;
        friend.LastMessageSent = AppTime.Now;

        if (streakCount > 0)
        {
            friend.StreakCount = streakCount;
            AppLog("STREAK", label, $"Live streak synchronized: {streakCount} days");
        }
        else if (!alreadySentTodayBeforeSend)
        {
            friend.StreakCount = friend.StreakCount > 0 ? friend.StreakCount + 1 : Math.Max(1, friend.SuccessCount);
            AppLog("STREAK", label, $"Streak incremented: {friend.StreakCount} days");
        }
        else
        {
            AppLog("STREAK", label, $"Override resend completed (streak preserved at {friend.StreakCount} days)");
        }

        AppLog("SUCCESS", label, "Message sent");

        _settingsService.UpdateFriend(friend);

        _runResult?.FriendResults.Add(new FriendMessageResult
        {
            FriendId = friend.Id,
            Username = username,
            Success = true,
            ErrorMessage = null,
            StreakCount = streakCount > 0 ? streakCount : null
        });

        AdvanceToNextFriend(username);
    }

    private void AdvanceToNextFriend(string username)
    {
        var prevFriend = _friendsToProcess != null && _currentFriendIndex < _friendsToProcess.Count
            ? _friendsToProcess[_currentFriendIndex] : null;
        var sentLabel = prevFriend?.IsGroup == true ? prevFriend.DisplayName : $"@{username}";

        _currentFriendIndex++;
        _failureAttemptsForCurrentFriend = 0;
        var completedCount = _currentFriendIndex;
        var totalCount = _friendsToProcess?.Count ?? 0;
        var resultText = $"{completedCount}/{totalCount} : Sent to {sentLabel}";
        UpdateNotification(resultText, completedCount, totalCount);

        if (_currentFriendIndex < totalCount)
        {
            AppLog("NAVIGATION", "-", "Next friend — injecting without reloading /messages");
            _mainHandler?.PostDelayed(ProcessNextFriend, 3000);
        }
        else
            _mainHandler?.PostDelayed(ProcessNextFriend, 1000);
    }

    private PendingIntent CreateMainActivityPendingIntent()
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(this, 1, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    private void CompleteSkippedNoNetwork()
    {
        try
        {
            _isCompleted = true;
            if (_runResult != null && _settingsService != null)
            {
                _runResult.Success = false;
                _runResult.ErrorMessage = "Skipped: no Wi‑Fi or mobile data";
                _settingsService.AddRunResult(_runResult);
                _settingsService.SetLastRunTime(AppTime.Now);
            }

            var attempt = StreakScheduler.TryScheduleRetryOrGiveUp(this, SettingsService.FailureReasonNoNetwork);
            var max = SettingsService.MaxRetriesPerDay;

            string title;
            string body;
            if (attempt > 0)
            {
                title = "TikTok AutoStreak — offline";
                body = $"No Wi‑Fi or mobile data. Streak run skipped; retrying in 1 hour or when internet returns (attempt {attempt}/{max}).";
                UpdateNotification($"No Wi‑Fi or mobile data — retry in 1 hour ({attempt}/{max})");
            }
            else
            {
                bool stoppedAtMidnight = (_settingsService?.GetTodayRetryCount() ?? 0) <= max;
                title = "TikTok AutoStreak — waiting for internet";
                body = stoppedAtMidnight
                    ? "No Wi‑Fi or mobile data. Hourly retry skipped past 12:00 AM; will retry today if internet returns before midnight, or on the next scheduled run."
                    : $"No Wi‑Fi or mobile data after {max} hourly retries. Will automatically retry today once internet returns, or on the next scheduled run.";
                UpdateNotification("Waiting for internet — will retry automatically today");
            }

            var finalNotification = StreakSoundNotificationHelper.CreateAlertBuilder(this, title, body)
                .SetContentIntent(CreateMainActivityPendingIntent())
                .Build()!;

            var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
            notificationManager?.Notify(NotificationId + 1, finalNotification);
        }
        finally
        {
            lock (_runLock)
            {
                _isRunning = false;
            }

            CleanupWebView();
            UpdateCheckJobService.Schedule(this);
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
    }

    private async void CompleteService(bool success, string message)
    {
        int runGen;
        lock (_runLock)
        {
            runGen = _runGeneration;
        }

        try
        {
            _isCompleted = true;
            // Update run result
            if (_runResult != null && _settingsService != null)
            {
                _runResult.Success = success;
                _runResult.ErrorMessage = success ? null : message;
                _settingsService.AddRunResult(_runResult);
                _settingsService.SetLastRunTime(AppTime.Now);
            }

            // Show completion notification
            var results = _runResult?.FriendResults ?? new List<FriendMessageResult>();
            var successCount = results.Count(r => r.Success);
            var failedResults = results.Where(r => !r.Success).ToList();
            var totalAttempted = results.Count;

            var summaryParts = new List<string>();
            if (totalAttempted > 0)
                summaryParts.Add($"{successCount}/{totalAttempted} sent");

            if (failedResults.Count > 0)
            {
                var failedNames = failedResults
                    .Select(GetResultDisplayLabel)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var visibleNames = string.Join(", ", failedNames.Take(5));
                var remaining = Math.Max(0, failedNames.Count - 5);
                var namesText = string.IsNullOrEmpty(visibleNames)
                    ? string.Empty
                    : $" ({visibleNames}{(remaining > 0 ? $", +{remaining} more" : string.Empty)})";
                summaryParts.Add($"{failedResults.Count} failed{namesText}");
            }

            if (_disabledUsernames.Count > 0)
                summaryParts.Add($"{_disabledUsernames.Count} disabled");
            if (_headerDetectionBroken)
                summaryParts.Add("chat headers unreadable — no friends auto-disabled");
            if (_cooldownSkippedCount > 0)
                summaryParts.Add($"{_cooldownSkippedCount} already sent today");

            string finalText = summaryParts.Count > 0
                ? $"Done: {string.Join(", ", summaryParts)}"
                : $"Stopped: {message}";

            var finalNotification = StreakSoundNotificationHelper.CreateAlertBuilder(this, "TikTok AutoStreak", finalText)
                .SetContentIntent(CreateMainActivityPendingIntent())
                .Build()!;

            var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
            notificationManager?.Notify(NotificationId + 1, finalNotification);

            // Re-arm the scheduler if scheduling is enabled. Either:
            //   - everything succeeded → normal next-run slot, retry counter reset
            //   - anything failed → 1-hour retry (up to MaxRetriesPerDay), then normal slot
            if (_settingsService?.IsScheduled() == true)
            {
                bool allSucceeded = success
                    && (_runResult?.FriendResults.Count == 0
                        || _runResult.FriendResults.All(r => r.Success));

                if (allSucceeded)
                {
                    _settingsService.ResetTodayRetryCount();
                    _settingsService.SetLastRunFailed(false, null);
                    if (_targetFriendIds == null || !_settingsService.HasPendingOfflineRecoveryToday())
                    {
                        _settingsService.ClearOfflineRecoveryPending();
                        OfflineRecoveryJobService.Cancel(this);
                    }
                    StreakScheduler.ScheduleNextRun(this);
                }
                else
                {
                    var failureReason = NetworkConnectivity.HasWifiOrCellularValidatedInternet(this)
                        ? SettingsService.FailureReasonSendError
                        : SettingsService.FailureReasonNoNetwork;
                    var attempt = StreakScheduler.TryScheduleRetryOrGiveUp(this, failureReason);
                    if (attempt > 0)
                        AppLog("SYSTEM", "-", $"Run had errors — scheduled hourly retry {attempt}/{SettingsService.MaxRetriesPerDay} ({failureReason})");
                    else
                        AppLog("SYSTEM", "-", $"Run had errors — normal next-run slot scheduled ({failureReason})");
                }
            }

            AppLog("SYSTEM", "-", $"Run complete: {(success ? "Success" : message)}");
        }
        finally
        {
            // ── Clear the run-level mutex and WebView immediately so user/manual runs never wait ──
            lock (_runLock)
            {
                _isRunning = false;
            }

            CleanupWebView();
            UpdateCheckJobService.Schedule(this);

            // Await update check with a bounded 8s timeout before StopSelf() destroys the service.
            if (!_isCancelRequested && NetworkConnectivity.HasWifiOrCellularValidatedInternet(this))
            {
                try
                {
                    using var updateCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await UpdateNotificationHelper.CheckAndNotifyUpdateAsync(this, updateCts.Token);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StreakService] Post-run update check error: {ex.Message}");
                }
            }

            bool shouldStopSelf;
            lock (_runLock)
            {
                // Avoid killing a brand-new run started during the bounded post-run update check.
                shouldStopSelf = !_isRunning && _runGeneration == runGen;
            }

            if (shouldStopSelf)
            {
                StopForeground(StopForegroundFlags.Remove);
                StopSelf();
            }
        }
    }

    private string GetResultDisplayLabel(FriendMessageResult result)
    {
        var friend = _friendsToProcess?.FirstOrDefault(f => f.Id == result.FriendId);
        if (friend?.IsGroup == true)
            return string.IsNullOrWhiteSpace(friend.DisplayName) ? result.Username : friend.DisplayName;

        var username = friend?.Username;
        if (string.IsNullOrWhiteSpace(username))
            username = result.Username;
        return string.IsNullOrWhiteSpace(username) ? string.Empty : $"@{username}";
    }

    /// <summary>
    /// WebView client for handling page events
    /// </summary>
    [Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
    private class StreakWebViewClient : WebViewClient
    {
        private readonly StreakService _service;

        public StreakWebViewClient(StreakService service)
        {
            _service = service;
        }

        public override void OnPageStarted(WebView? view, string? url, global::Android.Graphics.Bitmap? favicon)
        {
            base.OnPageStarted(view, url, favicon);
            if (!string.IsNullOrEmpty(url))
            {
                _service.OnMainFrameStarted(url);
            }
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            if (!string.IsNullOrEmpty(url))
            {
                _service.OnPageLoaded(url);
            }
        }

        public override void OnReceivedHttpError(WebView? view, IWebResourceRequest? request, WebResourceResponse? errorResponse)
        {
            base.OnReceivedHttpError(view, request, errorResponse);
            if (request?.IsForMainFrame == true && errorResponse != null)
            {
                var url = request.Url?.ToString() ?? string.Empty;
                _service.OnMainFrameHttpError(errorResponse.StatusCode, url);
            }
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            base.OnReceivedError(view, request, error);
            if (request?.IsForMainFrame == true && error != null)
            {
                var url = request.Url?.ToString() ?? string.Empty;
                _service.OnMainFrameError(error.ErrorCode.ToString(), error.Description ?? string.Empty, url);
            }
        }

        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            if (request?.Url is not null)
            {
                if ((request.Url.EncodedSchemeSpecificPart ?? "").StartsWith("//aweme"))
                {
                    return true;
                }
            }
            // Allow navigation within TikTok
            return false;
        }
    }

    /// <summary>
    /// JavaScript interface for communication from WebView
    /// </summary>
    [Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
    private class StreakJsInterface : Java.Lang.Object
    {
        private readonly StreakService _service;

        public StreakJsInterface(StreakService service)
        {
            _service = service;
        }

        [JavascriptInterface]
        [Export("onMessageSentWithStreak")]
        public void OnMessageSentWithStreak(string username, bool success, string error, int streakCount)
        {
            _service._mainHandler?.Post(() => _service.OnMessageResult(username, success, error, streakCount));
        }

        [JavascriptInterface]
        [Export("onMessageSent")]
        public void OnMessageSent(string username, bool success, string error)
        {
            OnMessageSentWithStreak(username, success, error, 0);
        }

        [JavascriptInterface]
        [Export("log")]
        public void Log(string message)
        {
            var entry = $"[{AppTime.Now:HH:mm:ss}] {message}";
            lock (LogLock)
                StreakService._logs.Add(entry);
            global::Android.Util.Log.Debug("StreakJS", message);
        }
    }

    [Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
    private class AndroidProfileCallback : Java.Lang.Object, IValueCallback
    {
        private readonly SessionService _sessionService;

        public AndroidProfileCallback(SessionService sessionService)
        {
            _sessionService = sessionService;
        }

        public void OnReceiveValue(Java.Lang.Object? value)
        {
            try
            {
                var rawJson = value?.ToString();
                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    Task.Run(async () =>
                    {
                        await TikTokProfileSyncHelper.ParseAndSaveJsonAsync(rawJson, _sessionService);
                    });
                }
            }
            catch { }
        }
    }
}

