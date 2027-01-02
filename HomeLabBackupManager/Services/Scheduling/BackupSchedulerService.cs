using System.Collections.Concurrent;
using Cronos;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Services.Execution;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Services.Scheduling;

/// <summary>
///     Background hosted service that periodically evaluates enabled backup cron schedules
///     and triggers due jobs through <see cref="BackupOrchestrator"/>.
/// </summary>
public class BackupSchedulerService
(
    IDbContextFactory<AppDbContext> dbFactory,
    BackupOrchestrator orchestrator,
    ILogger<BackupSchedulerService> logger
) : BackgroundService
{
    private readonly ConcurrentDictionary<int, DateTime> _lastTriggeredMinuteUtc = new();

    /// <summary>
    ///     Runs the scheduler polling loop until host shutdown is requested.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("BackupSchedulerService started.");

        // 20s cadence keeps jitter small enough to hit minute-level cron expressions reliably.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));

        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckDueJobsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error evaluating scheduled backup jobs.");
            }
        }
    }

    // Loads fresh settings/jobs each tick so UI edits take effect without restarting the host.
    private async Task CheckDueJobsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1, ct);
        var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.Enabled).ToListAsync(ct);

        if (jobs.Count == 0) return;

        var tz = ResolveTimeZone(settings.TimeZoneId);
        var nowUtc = DateTime.UtcNow;
        var currentMinuteUtc = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, nowUtc.Minute, 0, DateTimeKind.Utc);
        // Step back 1s so GetNextOccurrence includes an occurrence landing exactly on currentMinuteUtc.
        var probeFromUtc = currentMinuteUtc.AddSeconds(-1);

        foreach (var job in jobs)
        {
            CronExpression cron;
            try
            {
                cron = CronExpression.Parse(job.CronExpression, CronFormat.Standard);
            }
            catch (CronFormatException)
            {
                logger.LogWarning("Job '{JobName}' has invalid cron expression '{Cron}'.", job.Name, job.CronExpression);
                continue;
            }

            var nextUtc = cron.GetNextOccurrence(probeFromUtc, tz);
            if (nextUtc != currentMinuteUtc)
                continue;

            // NOTE that this is in-memory only: avoids duplicate triggers across the 20s ticks, but not across process restarts.
            if (_lastTriggeredMinuteUtc.TryGetValue(job.Id, out var lastMinute) && lastMinute == currentMinuteUtc)
                continue;

            _lastTriggeredMinuteUtc[job.Id] = currentMinuteUtc;
            logger.LogInformation("Triggering scheduled backup for '{JobName}' (cron: {Cron}).", job.Name, job.CronExpression);
            orchestrator.TryStartJobInBackground(job.Id, Data.Models.BackupTrigger.Scheduled);
        }
    }

    /// <summary>
    ///     Computes the next scheduled run time in the specified time zone, or <see langword="null"/> if invalid.
    /// </summary>
    public static DateTimeOffset? GetNextOccurrenceLocal(string cronExpression, string timeZoneId)
    {
        try
        {
            var cron = CronExpression.Parse(cronExpression, CronFormat.Standard);
            var tz = ResolveTimeZone(timeZoneId);
            var nextUtc = cron.GetNextOccurrence(DateTime.UtcNow, tz);
            return nextUtc.HasValue
                ? TimeZoneInfo.ConvertTime(new DateTimeOffset(nextUtc.Value, TimeSpan.Zero), tz)
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     Validates whether a string is a parseable standard 5-field cron expression.
    /// </summary>
    public static bool IsValidCron(string cronExpression)
    {
        try
        {
            CronExpression.Parse(cronExpression, CronFormat.Standard);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch
        {
            return TimeZoneInfo.Local;
        }
    }
}