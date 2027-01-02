using System.Collections.Concurrent;
using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Services.Execution;

/// <summary>
///     Coordinates backup run lifecycles, concurrency locks, phase transitions, log files,
///     live UI broadcasts, and database persistence across guards, <c>restic</c>, and <c>rclone</c>.
/// </summary>
public class BackupOrchestrator
(
    IDbContextFactory<AppDbContext> dbFactory,
    BackupGuardService guardService,
    ResticRunner resticRunner,
    RcloneWatchdog rcloneWatchdog,
    RunStateBroadcaster broadcaster,
    IHostApplicationLifetime appLifetime,
    ILogger<BackupOrchestrator> logger
)
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _jobLocks = new();

    // Serializes remote syncs across all jobs to avoid throttling/lock contention on the remote.
    private readonly SemaphoreSlim _protonQueueLock = new(1, 1);

    /// <summary>
    ///     Marks any <c>Running</c> or <c>Queued</c> runs left behind by a restart as <c>Failed</c>.
    /// </summary>
    public async Task MarkInterruptedRunsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var stale = await db.BackupRuns
            .Where(r => r.Status == BackupRunStatus.Running || r.Status == BackupRunStatus.Queued)
            .ToListAsync();

        if (stale.Count == 0) return;

        foreach (var run in stale)
        {
            run.Status = BackupRunStatus.Failed;
            run.FinishedAtUtc = DateTime.UtcNow;
            run.ErrorMessage = "Interrupted by application restart.";
        }

        await db.SaveChangesAsync();
        logger.LogWarning("Marked {Count} interrupted backup run(s) as Failed on startup.", stale.Count);
    }

    /// <summary>
    ///     Starts a backup job in the background for UI triggers or the scheduler.
    /// </summary>
    /// <returns>
    ///     <see langword="false"/> if the job already has an active run registered in <see cref="RunStateBroadcaster"/>.
    ///     <see langword="true"/> otherwise.
    /// </returns>
    public bool TryStartJobInBackground(int jobId, BackupTrigger trigger)
    {
        if (broadcaster.IsJobRunning(jobId))
            return false;

        // Bound to ApplicationStopping so host shutdown cancels active child processes cleanly.
        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteJobAsync(jobId, trigger, appLifetime.ApplicationStopping);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled exception while running backup job {JobId}.", jobId);
            }
        });

        return true;
    }

    /// <summary>
    ///     Requests cancellation for an active run of the specified job.
    /// </summary>
    public bool CancelJob(int jobId) => broadcaster.TryCancelRun(jobId);

    /// <summary>
    ///     Executes the full backup pipeline for a job (guards, hook, local <c>restic</c>, optional queued remote sync/cleanup).
    /// </summary>
    /// <param name="jobId">Identifier of the <see cref="BackupJob"/> to execute.</param>
    /// <param name="trigger">Indicates whether the run was manual or scheduled.</param>
    /// <param name="externalCt">External cancellation token (e.g., host shutdown) linked to the run's CTS.</param>
    /// <returns>The persisted <see cref="BackupRun"/> record, or <see langword="null"/> if overlapping or missing.</returns>
    public async Task<BackupRun?> ExecuteJobAsync
    (
        int jobId,
        BackupTrigger trigger,
        CancellationToken externalCt = default
    )
    {
        var jobLock = _jobLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        if (!await jobLock.WaitAsync(0, externalCt))
        {
            logger.LogInformation("Backup job {JobId} is already running; skipping overlapping trigger.", jobId);
            return null;
        }

        try
        {
            await using var initDb = await dbFactory.CreateDbContextAsync(externalCt);
            var job = await initDb.BackupJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, externalCt);
            if (job is null)
                return null;

            var settings = await initDb.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1, externalCt);

            var tz = ResolveTimeZone(settings.TimeZoneId);
            var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
            var runStamp = $"{localNow:yyyyMMdd-HHmmss}";
            var jobLogDir = Path.Combine(settings.LogsRootDirectory, job.Slug);
            var watchdogDir = Path.Combine(jobLogDir, "watchdog-logs", $"run-{runStamp}");
            Directory.CreateDirectory(jobLogDir);
            Directory.CreateDirectory(watchdogDir);

            var runLogPath = Path.Combine(jobLogDir, $"run-{runStamp}.log");

            var run = new BackupRun
            {
                BackupJobId = job.Id,
                Trigger = trigger,
                Status = BackupRunStatus.Running,
                CurrentPhase = BackupPhase.Initializing,
                StartedAtUtc = DateTime.UtcNow,
                LogFilePath = runLogPath,
                WatchdogLogsDirectory = watchdogDir
            };

            initDb.BackupRuns.Add(run);
            await initDb.SaveChangesAsync(externalCt);

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            broadcaster.RegisterRun(job.Id, run.Id, job.Name, runCts);

            var logLock = new Lock();
            await using var logWriter = new StreamWriter(runLogPath, append: false) { AutoFlush = true };

            void Log(string message)
            {
                var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
                var formatted = $"{nowLocal:yyyy-MM-dd HH:mm:ss} {message}";
                lock (logLock)
                {
                    logWriter.WriteLine(formatted);
                }
                broadcaster.AppendLog(job.Id, formatted);
            }
            
            async Task SetPhaseAsync(BackupPhase phase, string? telemetry = null)
            {
                run.CurrentPhase = phase;
                broadcaster.UpdatePhase(job.Id, phase, telemetry);
                await UpdateRunAsync(run);
            }

            try
            {
                var ct = runCts.Token;
                Log($"=== Backup started: {job.Name} (trigger: {trigger}) ===");

                // 1. Safety Guards
                await SetPhaseAsync(BackupPhase.Guards, "Checking mountpoints & marker files...");
                var guardResult = await guardService.RunGuardsAsync(job, Log, ct);
                if (!guardResult.AllPassed)
                {
                    var failed = string.Join("; ", guardResult.Items.Where(i => !i.Passed).Select(i => i.Message));
                    await FinishFailedAsync(run, $"Safety guard failed: {failed}", Log);
                    return run;
                }

                // 2. Optional Pre-Backup Hook
                await SetPhaseAsync(BackupPhase.PreBackupHook, "Running pre-backup hook...");
                var hookResult = await guardService.RunPreBackupHookAsync(job, Log, ct);
                if (hookResult.Executed && !hookResult.Succeeded)
                {
                    if (job.AbortOnHookFailure)
                    {
                        await FinishFailedAsync(run, $"Pre-backup hook failed (exit code {hookResult.ExitCode}).", Log);
                        return run;
                    }
                    Log($"[hook] WARNING hook failed (exit code {hookResult.ExitCode}), continuing because AbortOnHookFailure is disabled.");
                }

                // 3. Local Restic Backup (Mandatory)
                await SetPhaseAsync(BackupPhase.ResticLocal, "Running local Restic snapshot...");
                var resticResult = await resticRunner.RunLocalBackupAsync(job, localNow, Log, ct);
                if (!resticResult.Succeeded)
                {
                    await FinishFailedAsync(run, resticResult.ErrorMessage ?? "Local Restic backup failed.", Log);
                    return run;
                }

                var summaryParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(resticResult.Summary))
                    summaryParts.Add(resticResult.Summary);

                // 4. Optional Proton Drive Remote Sync (serialized via global queue)
                if (job.RemoteSyncEnabled && !string.IsNullOrWhiteSpace(job.ProtonRemotePath))
                {
                    await SetPhaseAsync(BackupPhase.WaitingForProtonQueue, "Waiting for Proton Drive sync queue...");
                    Log("[proton] Waiting for Proton Drive sync lock...");

                    await _protonQueueLock.WaitAsync(ct);
                    try
                    {
                        await SetPhaseAsync(BackupPhase.ProtonSync, "Starting Proton Drive sync...");
                        Log($"[proton] Acquired lock. Syncing {job.LocalRepoPath} -> {job.ProtonRemotePath}");

                        var syncResult = await rcloneWatchdog.SyncAsync(
                            job,
                            settings,
                            watchdogDir,
                            onLog: Log,
                            onTelemetry: t => broadcaster.UpdateTelemetry(job.Id, t),
                            ct: ct);

                        run.AttemptsUsed = syncResult.AttemptsUsed;

                        if (!syncResult.Succeeded)
                        {
                            await FinishFailedAsync(run, syncResult.ErrorMessage ?? "Proton Drive sync failed.", Log);
                            return run;
                        }

                        if (!string.IsNullOrWhiteSpace(syncResult.Summary))
                            summaryParts.Add(syncResult.Summary);

                        if (settings.RunProtonCleanup)
                        {
                            await SetPhaseAsync(BackupPhase.ProtonCleanup, "Emptying Proton Drive trash...");
                            await rcloneWatchdog.RunCleanupAsync(job.ProtonRemotePath, settings, Log, ct);
                        }
                    }
                    finally
                    {
                        _protonQueueLock.Release();
                    }
                }
                else
                {
                    Log("[proton] Remote sync disabled for this job; local-only backup complete.");
                }

                // 5. Complete
                run.Status = BackupRunStatus.Succeeded;
                run.CurrentPhase = BackupPhase.Completed;
                run.FinishedAtUtc = DateTime.UtcNow;
                run.Summary = string.Join(" | ", summaryParts);
                await UpdateRunAsync(run);

                Log($"=== DONE ({run.Summary}) ===");
                return run;
            }
            catch (OperationCanceledException)
            {
                run.Status = BackupRunStatus.Canceled;
                run.FinishedAtUtc = DateTime.UtcNow;
                run.ErrorMessage = "Backup run was canceled.";
                await UpdateRunAsync(run);
                Log("=== CANCELED ===");
                return run;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unexpected error during backup job {JobName}.", job.Name);
                await FinishFailedAsync(run, $"Unexpected error: {ex.Message}", Log);
                return run;
            }
            finally
            {
                broadcaster.UnregisterRun(job.Id);
            }
        }
        finally
        {
            jobLock.Release();
        }
    }

    private async Task FinishFailedAsync(BackupRun run, string errorMessage, Action<string> log)
    {
        run.Status = BackupRunStatus.Failed;
        run.FinishedAtUtc = DateTime.UtcNow;
        run.ErrorMessage = errorMessage;
        await UpdateRunAsync(run);
        log($"ERROR {errorMessage}");
        log("=== FAILED ===");
    }

    // Reattaches the detached run entity for full-row update; assumes single-writer ownership per run.
    private async Task UpdateRunAsync(BackupRun run)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.BackupRuns.Update(run);
        await db.SaveChangesAsync();
    }

    /// <summary>
    ///     Converts the current UTC time to the configured time zone, falling back to host local time if invalid.
    /// </summary>
    public static DateTimeOffset ConvertToLocalNow(string timeZoneId) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ResolveTimeZone(timeZoneId));
    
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
    }}