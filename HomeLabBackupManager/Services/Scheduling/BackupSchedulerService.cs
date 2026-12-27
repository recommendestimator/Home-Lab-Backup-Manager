using System.Collections.Concurrent;
using Cronos;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Services.Execution;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Services.Scheduling;

public class BackupSchedulerService(
    IDbContextFactory<AppDbContext> dbFactory,
    BackupOrchestrator orchestrator,
    ILogger<BackupSchedulerService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<int, DateTime> _lastTriggeredMinuteUtc = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("BackupSchedulerService started.");

        // Check every 20 seconds so we never miss a scheduled minute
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

    private async Task CheckDueJobsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1, ct);
        var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.Enabled).ToListAsync(ct);

        if (jobs.Count == 0) return;

        var tz = ResolveTimeZone(settings.TimeZoneId);
        var nowUtc = DateTime.UtcNow;
        var currentMinuteUtc = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, nowUtc.Minute, 0, DateTimeKind.Utc);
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

            // Ensure each job triggers at most once per scheduled minute
            if (_lastTriggeredMinuteUtc.TryGetValue(job.Id, out var lastMinute) && lastMinute == currentMinuteUtc)
                continue;

            _lastTriggeredMinuteUtc[job.Id] = currentMinuteUtc;
            logger.LogInformation("Triggering scheduled backup for '{JobName}' (cron: {Cron}).", job.Name, job.CronExpression);
            orchestrator.TryStartJobInBackground(job.Id, Data.Models.BackupTrigger.Scheduled);
        }
    }

    public static DateTimeOffset? GetNextOccurrenceLocal(string cronExpression, string timeZoneId)
    {
        try
        {
            var cron = CronExpression.Parse(cronExpression, CronFormat.Standard);
            var tz = ResolveTimeZone(timeZoneId);
            var nextUtc = cron.GetNextOccurrence(DateTime.UtcNow, tz);
            return nextUtc.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(nextUtc.Value, tz)
                : null;
        }
        catch
        {
            return null;
        }
    }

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