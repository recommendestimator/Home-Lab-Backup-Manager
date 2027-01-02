using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

/// <summary>
///     Allows the program to determine if the current backup job was a cron-schedule job, or a manually-trigger job.
/// </summary>
public enum BackupTrigger
{
    Scheduled,
    Manual
}

/// <summary>
///     Holds the possible statuses of a backup run.
/// </summary>
public enum BackupRunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Canceled,
    Skipped
}

/// <summary>
///     Holds each phase of a currently running backup run.
/// </summary>
public enum BackupPhase
{
    Initializing,
    Guards,
    PreBackupHook,
    ResticLocal,
    WaitingForProtonQueue,
    ProtonSync,
    ProtonCleanup,
    Completed
}

/// <summary>
///     The "Backup Runs" table for the DB. Each row contains information regarding every backup run that ran/is running on the program.
/// </summary>
public class BackupRun
{
    /// <summary>
    ///     ID for each row.
    /// </summary>
    [Key]
    public int Id { get; set; }

    /// <summary>
    ///     ID of each particular Backup configuration (see <see cref="Models.BackupJob"/> for more info on this).
    /// </summary>
    public int BackupJobId { get; set; }
    /// <summary>
    ///     The actual <see cref="Models.BackupJob"/> obj. Contains all of the config settings for a particular backup run.
    ///     Is set to <c>null</c> initially, but will get defined later on.
    /// </summary>
    public BackupJob BackupJob { get; set; } = null!;

    /// <summary>
    ///     "What was the trigger for this particular run?"
    /// </summary>
    public BackupTrigger Trigger { get; set; }
    /// <summary>
    ///     Current status of the job.
    /// </summary>
    public BackupRunStatus Status { get; set; } = BackupRunStatus.Queued;
    /// <summary>
    ///     The current phase the job is at on its run.
    /// </summary>
    public BackupPhase CurrentPhase { get; set; } = BackupPhase.Initializing;

    /// <summary>
    ///     The time this "row" was initalized.
    /// </summary>
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>
    ///     The time this job finished at.
    /// </summary>
    public DateTime? FinishedAtUtc { get; set; }

    /// <summary>
    ///     The # of times the Watchdog script retried the remote mirror (if it did at all/if remote mirror is configured to be ON).
    /// </summary>
    public int AttemptsUsed { get; set; }

    /// <summary>
    ///     Text summary of particular run. Note that this isn't the entire log of a particular run, but just the one-line status blurb, shown in the Dashboard/Run History.
    /// </summary>
    [MaxLength(1000)]
    public string? Summary { get; set; }
    /// <summary>
    ///     The error msg, if any, of this particular run.
    /// </summary>
    [MaxLength(2000)]
    public string? ErrorMessage { get; set; }
    /// <summary>
    ///     The filepath of where this particular run's main log lives at.
    /// </summary>
    [MaxLength(500)]
    public string? LogFilePath { get; set; }
    /// <summary>
    ///     The filepath of where all of this particular run's watchdog logs live at.
    /// </summary>
    [MaxLength(500)]
    public string? WatchdogLogsDirectory { get; set; }
}