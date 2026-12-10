using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Net;
using Android.OS;
using TiktokStreakSaver.Platforms.Android.Receivers;

namespace TiktokStreakSaver.Platforms.Android.Services;

/// <summary>
/// Background update-check coordinator combining:
/// 1) a 4-hour <see cref="AlarmManager"/> allow-while-idle chain (<see cref="UpdateCheckReceiver"/>)
///    that bypasses App Standby bucket throttling when the app hasn't been opened,
/// 2) a persisted 6-hour <see cref="JobService"/> backup (<see cref="JobId"/>), and
/// 3) an offline catch-up job (<see cref="CatchupJobId"/>) that fires once validated internet returns.
/// </summary>
[Service(
    Name = AppConstants.PackageName + ".Services.UpdateCheckJobService",
    Permission = "android.permission.BIND_JOB_SERVICE",
    Exported = false)]
[Microsoft.Maui.Controls.Internals.Preserve(AllMembers = true)]
public class UpdateCheckJobService : JobService
{
    public const int JobId = 2003;
    public const int CatchupJobId = 2005;
    private const int AlarmRequestCode = 2004;
    private const long PeriodicIntervalMillis = 6L * 60L * 60L * 1000L; // 6 hours
    private const long AlarmIntervalHours = 4L;
    private const long CatchupBackoffMillis = 5L * 60L * 1000L;
    private const int CurrentJobSchemaVersion = 2;
    private const string JobSchemaKey = "update_check_job_schema_version";

    private readonly object _jobLock = new();
    private CancellationTokenSource? _jobCts;

    /// <summary>
    /// Ensures both the 4-hour Doze-resilient alarm chain and the 6-hour JobScheduler backup
    /// are scheduled. Independent of the user's daily streak toggle.
    /// </summary>
    public static void Schedule(Context context, bool forceRescheduleAlarm = false)
    {
        ScheduleAlarm(context, forceRescheduleAlarm);
        SchedulePeriodicJob(context);
    }

    private static void ScheduleAlarm(Context context, bool forceReschedule)
    {
        try
        {
            var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
            if (alarmManager == null) return;

            var intent = new Intent(context, typeof(UpdateCheckReceiver));
            intent.SetAction(UpdateCheckReceiver.ActionUpdateCheck);

            if (!forceReschedule)
            {
                var existing = PendingIntent.GetBroadcast(
                    context,
                    AlarmRequestCode,
                    intent,
                    PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);

                if (existing != null)
                    return;
            }

            var pendingIntent = PendingIntent.GetBroadcast(
                context,
                AlarmRequestCode,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            if (pendingIntent == null) return;

            long triggerAtMillis = DateTimeOffset.UtcNow.AddHours(AlarmIntervalHours).ToUnixTimeMilliseconds();

            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.S && alarmManager.CanScheduleExactAlarms())
                {
                    alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                }
                else if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                {
                    alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                }
                else
                {
                    alarmManager.Set(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.ScheduleAlarm exact fallback: {ex.Message}");
                if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                    alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
                else
                    alarmManager.Set(AlarmType.RtcWakeup, triggerAtMillis, pendingIntent);
            }

            System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService: Next background update alarm in {AlarmIntervalHours}h");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.ScheduleAlarm failed: {ex.Message}");
        }
    }

    private static void SchedulePeriodicJob(Context context)
    {
        try
        {
            var scheduler = (JobScheduler?)context.GetSystemService(Context.JobSchedulerService);
            if (scheduler == null)
            {
                System.Diagnostics.Debug.WriteLine("UpdateCheckJobService: JobScheduler unavailable");
                return;
            }

            bool schemaUpgrade = Preferences.Default.Get(JobSchemaKey, 0) < CurrentJobSchemaVersion;
            if (!schemaUpgrade && Build.VERSION.SdkInt >= BuildVersionCodes.N && scheduler.GetPendingJob(JobId) != null)
                return;

            var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(UpdateCheckJobService)));
            var builder = new JobInfo.Builder(JobId, component);
            builder.SetPeriodic(PeriodicIntervalMillis);
            builder.SetPersisted(true);

            ApplyValidatedNetworkConstraint(builder);

            var job = builder.Build();
            if (job == null)
            {
                System.Diagnostics.Debug.WriteLine("UpdateCheckJobService: JobInfo.Builder.Build() returned null");
                return;
            }

            var result = scheduler.Schedule(job);
            if (result == JobScheduler.ResultSuccess)
                Preferences.Default.Set(JobSchemaKey, CurrentJobSchemaVersion);

            System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService: Periodic Schedule result = {result}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.SchedulePeriodicJob failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Schedules a one-shot job when an alarm tick occurs offline so update detection runs
    /// automatically once validated internet connectivity returns.
    /// </summary>
    internal static void ScheduleCatchupOnNetwork(Context context)
    {
        try
        {
            var scheduler = (JobScheduler?)context.GetSystemService(Context.JobSchedulerService);
            if (scheduler == null) return;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.N && scheduler.GetPendingJob(CatchupJobId) != null)
                return;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                try
                {
                    var expedited = BuildCatchupJobInfo(context, expedited: true);
                    if (expedited != null && scheduler.Schedule(expedited) == JobScheduler.ResultSuccess)
                        return;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService: catchup expedited fallback — {ex.Message}");
                }
            }

            var fallback = BuildCatchupJobInfo(context, expedited: false);
            if (fallback != null)
                scheduler.Schedule(fallback);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.ScheduleCatchupOnNetwork failed: {ex.Message}");
        }
    }

    private static JobInfo? BuildCatchupJobInfo(Context context, bool expedited)
    {
        var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(UpdateCheckJobService)));
        var builder = new JobInfo.Builder(CatchupJobId, component);
        builder.SetBackoffCriteria(CatchupBackoffMillis, BackoffPolicy.Linear);

        ApplyValidatedNetworkConstraint(builder);

        if (expedited && Build.VERSION.SdkInt >= BuildVersionCodes.S)
            builder.SetExpedited(true);
        else
            builder.SetPersisted(true);

        return builder.Build();
    }

    private static void ApplyValidatedNetworkConstraint(JobInfo.Builder builder)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.P)
        {
            var networkRequest = new NetworkRequest.Builder()
                .AddCapability(NetCapability.Internet)
                .AddCapability(NetCapability.Validated)
                .Build();

            if (networkRequest != null)
            {
                builder.SetRequiredNetwork(networkRequest);
                return;
            }
        }

        builder.SetRequiredNetworkType(NetworkType.Any);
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
                bool validated = await NetworkConnectivity.WaitForValidatedInternetAsync(
                    this, maxWaitMs: 6000, pollIntervalMs: 500, cancellationToken: ct);

                if (validated && !ct.IsCancellationRequested)
                {
                    bool checkedOk = await UpdateNotificationHelper.TryCheckAndNotifyUpdateAsync(this, ct);
                    wantsReschedule = !checkedOk;
                }
                else if (!validated && !ct.IsCancellationRequested)
                {
                    wantsReschedule = true;
                }
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.OnStartJob error: {ex.Message}");
                wantsReschedule = true;
            }

            if (!ct.IsCancellationRequested)
            {
                try
                {
                    JobFinished(@params, wantsReschedule);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"UpdateCheckJobService.JobFinished failed: {ex.Message}");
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
        return true;
    }
}
