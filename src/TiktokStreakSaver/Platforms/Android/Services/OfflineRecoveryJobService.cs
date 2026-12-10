using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Net;
using Android.OS;
using TiktokStreakSaver.Services;

namespace TiktokStreakSaver.Platforms.Android.Services;

/// <summary>
/// Persistent <see cref="JobService"/> that wakes the app when validated internet connectivity
/// is restored after same-day <c>no_network</c> failures, even if the OS killed the app process
/// during a multi-hour outage or exhausted the 3 hourly <see cref="AlarmManager"/> retries.
/// </summary>
[Service(
    Name = AppConstants.PackageName + ".Services.OfflineRecoveryJobService",
    Permission = "android.permission.BIND_JOB_SERVICE",
    Exported = false)]
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public class OfflineRecoveryJobService : JobService
{
    public const int JobId = 2002;
    private const long BackoffMillis = 5L * 60L * 1000L;
    private readonly object _jobLock = new();
    private CancellationTokenSource? _jobCts;

    /// <summary>
    /// Arm the connectivity recovery job if one is not already pending.
    /// Avoiding re-scheduling an existing pending job preserves backoff
    /// during captive portals or flapping networks.
    /// </summary>
    public static void Schedule(Context context)
    {
        try
        {
            var scheduler = (JobScheduler?)context.GetSystemService(Context.JobSchedulerService);
            if (scheduler == null)
            {
                System.Diagnostics.Debug.WriteLine("OfflineRecoveryJobService: JobScheduler unavailable");
                return;
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.N && scheduler.GetPendingJob(JobId) != null)
            {
                System.Diagnostics.Debug.WriteLine("OfflineRecoveryJobService: pending job already scheduled");
                return;
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                try
                {
                    var expeditedJob = BuildRecoveryJobInfo(context, expedited: true);
                    if (expeditedJob != null && scheduler.Schedule(expeditedJob) == JobScheduler.ResultSuccess)
                    {
                        System.Diagnostics.Debug.WriteLine("OfflineRecoveryJobService: scheduled expedited validated recovery job");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService: expedited schedule fallback — {ex.Message}");
                }
            }

            var job = BuildRecoveryJobInfo(context, expedited: false);
            if (job == null)
            {
                System.Diagnostics.Debug.WriteLine("OfflineRecoveryJobService: JobInfo.Builder.Build() returned null");
                return;
            }

            var result = scheduler.Schedule(job);
            System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService: Schedule result = {result}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService.Schedule failed: {ex.Message}");
        }
    }

    private static JobInfo? BuildRecoveryJobInfo(Context context, bool expedited)
    {
        var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(OfflineRecoveryJobService)));
        var builder = new JobInfo.Builder(JobId, component)
            .SetBackoffCriteria(BackoffMillis, BackoffPolicy.Linear);

        if (Build.VERSION.SdkInt >= BuildVersionCodes.P)
        {
            var networkRequest = new NetworkRequest.Builder()
                .AddCapability(NetCapability.Internet)
                .AddCapability(NetCapability.Validated)
                .Build();

            if (networkRequest != null)
                builder.SetRequiredNetwork(networkRequest);
            else
                builder.SetRequiredNetworkType(NetworkType.Any);
        }
        else
        {
            builder.SetRequiredNetworkType(NetworkType.Any);
        }

        if (expedited && Build.VERSION.SdkInt >= BuildVersionCodes.S)
        {
            // Android forbids SetPersisted(true) on expedited jobs; BootReceiver re-arms on reboot.
            builder.SetExpedited(true);
        }
        else
        {
            builder.SetPersisted(true);
        }

        return builder.Build();
    }

    /// <summary>Cancel any pending same-day offline recovery job.</summary>
    public static void Cancel(Context context)
    {
        try
        {
            var scheduler = (JobScheduler?)context.GetSystemService(Context.JobSchedulerService);
            scheduler?.Cancel(JobId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService.Cancel failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the persistent job state matches current scheduled and same-day recovery flags,
    /// cleaning up stale jobs from previous calendar days or outside the schedule window.
    /// </summary>
    internal static void SyncWithPendingState(Context context, SettingsService settings)
    {
        bool recoveryValid = settings.IsScheduled()
                             && settings.HasPendingOfflineRecoveryToday()
                             && settings.IsOfflineRecoveryAllowedForCurrentSchedule();

        if (recoveryValid)
        {
            Schedule(context);
        }
        else
        {
            if (!settings.HasPendingOfflineRecoveryToday() || !settings.IsOfflineRecoveryAllowedForCurrentSchedule())
                settings.ClearOfflineRecoveryPending();
            Cancel(context);
        }
    }

    public override bool OnStartJob(JobParameters? @params)
    {
        CancellationTokenSource cts;
        lock (_jobLock)
        {
            _jobCts?.Cancel();
            _jobCts?.Dispose();
            _jobCts = new CancellationTokenSource();
            cts = _jobCts;
        }

        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            bool wantsReschedule = false;
            try
            {
                var preSettings = new SettingsService();
                if (!preSettings.IsScheduled()
                    || !preSettings.HasPendingOfflineRecoveryToday()
                    || !preSettings.IsOfflineRecoveryAllowedForCurrentSchedule())
                {
                    preSettings.ClearOfflineRecoveryPending();
                    Cancel(this);
                    if (!ct.IsCancellationRequested)
                        JobFinished(@params, wantsReschedule: false);
                    return;
                }

                // Poll briefly in case Android's validation probe is still completing during wakeup.
                await NetworkConnectivity.WaitForValidatedInternetAsync(
                    this, maxWaitMs: 6000, pollIntervalMs: 500, cancellationToken: ct);

                if (ct.IsCancellationRequested)
                    return;

                var outcome = NetworkChangeMonitor.TryTriggerOfflineRecovery(this, "JobScheduler");
                if (outcome == NetworkChangeMonitor.RecoveryTriggerOutcome.Triggered)
                {
                    // Hold JobScheduler's wakelock briefly so StreakService / AlarmReceiver acquires
                    // its own foreground notification and WakeLock cleanly.
                    await Task.Delay(3000, ct);
                }
                else if (outcome == NetworkChangeMonitor.RecoveryTriggerOutcome.ThrottledOrOffline)
                {
                    var settings = new SettingsService();
                    if (settings.IsScheduled()
                        && settings.HasPendingOfflineRecoveryToday()
                        && settings.IsOfflineRecoveryAllowedForCurrentSchedule())
                    {
                        wantsReschedule = true;
                    }
                    else
                    {
                        settings.ClearOfflineRecoveryPending();
                        Cancel(this);
                    }
                }
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService.OnStartJob error: {ex.Message}");
            }

            if (!ct.IsCancellationRequested)
            {
                try
                {
                    JobFinished(@params, wantsReschedule);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"OfflineRecoveryJobService.JobFinished failed: {ex.Message}");
                }
            }
        });

        return true;
    }

    public override bool OnStopJob(JobParameters? @params)
    {
        lock (_jobLock)
        {
            _jobCts?.Cancel();
        }

        var settings = new SettingsService();
        return settings.IsScheduled()
               && settings.HasPendingOfflineRecoveryToday()
               && settings.IsOfflineRecoveryAllowedForCurrentSchedule();
    }
}
