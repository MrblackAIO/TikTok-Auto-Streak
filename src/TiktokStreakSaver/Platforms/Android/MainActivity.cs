using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace TiktokStreakSaver
{
    [Activity(Theme = "@style/App.StartingTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    [Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
    public class MainActivity : MauiAppCompatActivity
    {
        private const int NotificationPermissionRequestCode = 1001;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            if (Window != null)
            {
                AndroidX.Core.View.WindowCompat.SetDecorFitsSystemWindows(Window, false);
                Services.ThemeService.Current.ApplyPlatformSystemBars();
            }
            
            // Create notification channel on app start
            CreateNotificationChannel();
            CreateUpdateNotificationChannel();
            TiktokStreakSaver.Platforms.Android.Services.StreakSoundNotificationHelper.CreateStreakNotificationChannel(this);

            // Handle direct update intent from notification tap
            HandleUpdateIntent(Intent);
            
            // Request notification permission for Android 13+
            RequestNotificationPermission();

            // Ensure scheduled alarm is armed if active
            TiktokStreakSaver.Platforms.Android.StreakScheduler.EnsureScheduled(this);
            TiktokStreakSaver.Platforms.Android.Services.UpdateCheckJobService.Schedule(this);
        }

        protected override void OnResume()
        {
            base.OnResume();
            Services.ThemeService.Current.ApplyPlatformSystemBars();

            if (Platforms.Android.Services.NetworkConnectivity.HasWifiOrCellularValidatedInternet(this) &&
                new Services.SettingsService().HasPendingOfflineRecoveryToday())
            {
                Platforms.Android.Services.NetworkChangeMonitor.TryTriggerOfflineRecovery(this, "MainActivity.OnResume");
            }
        }

        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            HandleUpdateIntent(intent);
        }

        private void HandleUpdateIntent(Intent? intent)
        {
            if (intent?.GetBooleanExtra("trigger_update", false) == true)
            {
                var version = intent.GetStringExtra("update_version") ?? "";
                var url = intent.GetStringExtra("update_url");
                var changelog = intent.GetStringExtra("update_changelog");
                if (string.IsNullOrWhiteSpace(changelog))
                {
                    changelog = Preferences.Default.Get(
                        Platforms.Android.Services.UpdateNotificationHelper.PendingUpdateChangelogKey,
                        string.Empty);
                }

                // Clear flag on intent so rotation/recreation doesn't re-trigger.
                intent.RemoveExtra("trigger_update");

                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    var currentRoot = Microsoft.Maui.Controls.Application.Current?.Windows.Count > 0
                        ? Microsoft.Maui.Controls.Application.Current.Windows[0].Page
                        : null;

                    if (currentRoot is AppShell shellPage)
                    {
                        if (shellPage.Navigation.ModalStack.Any(p => p is AboutPopupPage))
                            return;

                        var modal = new AboutPopupPage(
                            "Update Available!",
                            version,
                            changelog ?? string.Empty,
                            isUpdate: true,
                            apkDownloadUrl: url);
                        await shellPage.Navigation.PushModalAsync(modal);
                    }
                    else
                    {
                        // Cold start still on SplashPage: hand off to DashboardPage once AppShell mounts.
                        Preferences.Default.Set("PendingNotificationUpdateVersion", version);
                        Preferences.Default.Set("PendingNotificationUpdateUrl", url ?? string.Empty);
                        Preferences.Default.Set("PendingNotificationUpdateChangelog", changelog ?? string.Empty);
                    }
                });
            }
        }

        private void CreateUpdateNotificationChannel()
        {
            TiktokStreakSaver.Platforms.Android.Services.UpdateNotificationHelper.CreateUpdateNotificationChannel(this);
        }

        private void CreateNotificationChannel()
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var channelId = "streak_service_channel";
                var channelName = "Streak Service";
                var channelDescription = "Notifications for TikTok streak automation";
                var importance = NotificationImportance.Low;
                
                var channel = new NotificationChannel(channelId, channelName, importance)
                {
                    Description = channelDescription
                };
                
                var notificationManager = (NotificationManager?)GetSystemService(NotificationService);
                notificationManager?.CreateNotificationChannel(channel);
            }
        }

        private void RequestNotificationPermission()
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            {
                if (ContextCompat.CheckSelfPermission(this, Android.Manifest.Permission.PostNotifications) 
                    != Permission.Granted)
                {
                    ActivityCompat.RequestPermissions(this, 
                        new[] { Android.Manifest.Permission.PostNotifications }, 
                        NotificationPermissionRequestCode);
                }
            }
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            Platform.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        }
    }
}
