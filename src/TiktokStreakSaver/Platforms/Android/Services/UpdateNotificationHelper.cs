using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using AndroidX.Core.App;
using TiktokStreakSaver.Services;

namespace TiktokStreakSaver.Platforms.Android.Services;

[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public static class UpdateNotificationHelper
{
    public const string ChannelId = "app_updates_sound_v1";
    public const string ChannelName = "App Updates";
    private const int NotificationId = 9001;
    private const string LastNotifiedUpdateVersionKey = "last_notified_update_version";
    internal const string PendingUpdateChangelogKey = "pending_update_changelog";

    /// <summary>
    /// Registers the dedicated custom sound NotificationChannel for updates (API 26+).
    /// Bound to raw audio resource new_notification.mp3 with high importance.
    /// </summary>
    public static void CreateUpdateNotificationChannel(Context context)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;

        var notificationManager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        if (notificationManager == null) return;

        var existingChannel = notificationManager.GetNotificationChannel(ChannelId);
        if (existingChannel != null) return;

        var channel = new NotificationChannel(
            ChannelId,
            ChannelName,
            NotificationImportance.High)
        {
            Description = "Instant alerts with custom sound when a new app update is available."
        };

        var soundUri = global::Android.Net.Uri.Parse(
            $"{ContentResolver.SchemeAndroidResource}://{context.PackageName}/raw/new_notification");

        var audioAttributes = new AudioAttributes.Builder()!
            .SetUsage(AudioUsageKind.Notification)!
            .SetContentType(AudioContentType.Sonification)!
            .SetFlags(AudioFlags.AudibilityEnforced)!
            .Build()!;

        channel.SetSound(soundUri, audioAttributes);
        channel.EnableVibration(true);
        channel.SetVibrationPattern(new long[] { 0, 180, 80, 180 });

        notificationManager.CreateNotificationChannel(channel);
    }

    /// <summary>
    /// Verifies app-level notification permission and channel importance before posting,
    /// so muted/disabled states do not permanently mark an update version as notified.
    /// </summary>
    internal static bool CanPostNotifications(Context context)
    {
        try
        {
            CreateUpdateNotificationChannel(context);

            var manager = NotificationManagerCompat.From(context);
            if (!manager.AreNotificationsEnabled())
                return false;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var nm = (NotificationManager?)context.GetSystemService(Context.NotificationService);
                var channel = nm?.GetNotificationChannel(ChannelId);
                if (channel != null && channel.Importance == NotificationImportance.None)
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasNotifiedVersion(string? version)
    {
        var clean = UpdateReleaseParser.NormalizeVersion(version);
        if (string.IsNullOrEmpty(clean))
            return false;

        var lastNotified = UpdateReleaseParser.NormalizeVersion(
            Preferences.Default.Get(LastNotifiedUpdateVersionKey, string.Empty));
        return string.Equals(clean, lastNotified, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Posts a high-priority update notification with custom sound (new_notification.mp3),
    /// target version, and direct "Install Now" tap action.
    /// </summary>
    public static void PostUpdateNotification(
        Context context,
        string version,
        string? downloadUrl,
        string? changelog = null)
    {
        try
        {
            if (!CanPostNotifications(context))
            {
                System.Diagnostics.Debug.WriteLine("[UpdateNotification] Notifications disabled or channel blocked; skipping mark-as-notified");
                return;
            }

            string cleanVersion = UpdateReleaseParser.NormalizeVersion(version);
            string safeChangelog = changelog ?? string.Empty;
            Preferences.Default.Set(PendingUpdateChangelogKey, safeChangelog);

            string title = $"New Update Available: v{cleanVersion}";
            string message = $"TikTok AutoStreak v{cleanVersion} is now available! Tap to review what's new and update.";

            var intent = new Intent(context, typeof(MainActivity));
            intent.PutExtra("trigger_update", true);
            intent.PutExtra("update_version", cleanVersion);
            intent.PutExtra("update_url", downloadUrl);
            intent.PutExtra("update_changelog", safeChangelog);
            intent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

            var pendingIntent = PendingIntent.GetActivity(
                context,
                NotificationId,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            var builder = new NotificationCompat.Builder(context, ChannelId)
                .SetSmallIcon(Resource.Drawable.ic_notification)
                .SetContentTitle(title)
                .SetContentText(message)
                .SetStyle(new NotificationCompat.BigTextStyle().BigText(message))
                .SetPriority(NotificationCompat.PriorityHigh)
                .SetCategory(NotificationCompat.CategoryStatus)
                .SetContentIntent(pendingIntent)
                .SetAutoCancel(true)
                .AddAction(0, "Install Now", pendingIntent);

            if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            {
                var soundUri = global::Android.Net.Uri.Parse(
                    $"{ContentResolver.SchemeAndroidResource}://{context.PackageName}/raw/new_notification");
                builder.SetSound(soundUri);
                builder.SetDefaults((int)NotificationDefaults.Vibrate);
            }

            var manager = NotificationManagerCompat.From(context);
            manager.Notify(NotificationId, builder.Build());

            Preferences.Default.Set(LastNotifiedUpdateVersionKey, cleanVersion);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UpdateNotification] Failed to post update notification: {ex.Message}");
        }
    }

    /// <summary>
    /// Background check helper to query GitHub and post an update notification if a newer version
    /// is available and has not already been notified or dismissed. Uses a separate key from
    /// <c>LastRemoteVersionSeen</c> so posting a background notification does not suppress the
    /// in-app update dialog when the user opens the app.
    /// </summary>
    public static Task CheckAndNotifyUpdateAsync(Context context, CancellationToken cancellationToken = default)
        => TryCheckAndNotifyUpdateAsync(context, cancellationToken);

    /// <summary>
    /// Returns false only when the remote version lookup failed transiently (so background jobs
    /// know to reschedule); returns true when up-to-date, notified, or skipped cleanly.
    /// </summary>
    internal static async Task<bool> TryCheckAndNotifyUpdateAsync(Context context, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!CanPostNotifications(context))
            {
                System.Diagnostics.Debug.WriteLine("[UpdateCheck] Notifications disabled; deferring background check");
                return true;
            }

            var updateService = new UpdateService();
            var updateInfo = await updateService.CheckForUpdatesAsync(cancellationToken);
            if (updateInfo == null)
                return false;

            if (!updateInfo.HasUpdate || string.IsNullOrEmpty(updateInfo.ApkDownloadUrl))
                return true;

            string remoteVersion = UpdateReleaseParser.NormalizeVersion(updateInfo.LatestVersion);
            string currentVersion = UpdateReleaseParser.NormalizeVersion(AppInfo.Current.VersionString);
            string lastRemoteSeen = UpdateReleaseParser.NormalizeVersion(Preferences.Default.Get("LastRemoteVersionSeen", string.Empty));

            if (string.IsNullOrEmpty(remoteVersion)
                || remoteVersion == currentVersion
                || remoteVersion == lastRemoteSeen
                || HasNotifiedVersion(remoteVersion))
            {
                return true;
            }

            PostUpdateNotification(context, remoteVersion, updateInfo.ApkDownloadUrl, updateInfo.Changelog);
            return true;
        }
        catch (System.OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UpdateCheck] Background check error: {ex.Message}");
            return false;
        }
    }
}
