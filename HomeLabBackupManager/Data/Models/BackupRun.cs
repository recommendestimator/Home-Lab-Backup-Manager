using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

public enum BackupTrigger
{
    Scheduled,
    Manual
}

public enum BackupRunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Canceled,
    Skipped
}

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

public class BackupRun
{
    public int Id { get; set; }

    public int BackupJobId { get; set; }
    public BackupJob BackupJob { get; set; } = null!;

    public BackupTrigger Trigger { get; set; }
    public BackupRunStatus Status { get; set; } = BackupRunStatus.Queued;
    public BackupPhase CurrentPhase { get; set; } = BackupPhase.Initializing;

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAtUtc { get; set; }

    public int AttemptsUsed { get; set; }

    [MaxLength(1000)]
    public string? Summary { get; set; }

    [MaxLength(2000)]
    public string? ErrorMessage { get; set; }

    [MaxLength(500)]
    public string? LogFilePath { get; set; }

    [MaxLength(500)]
    public string? WatchdogLogsDirectory { get; set; }
}