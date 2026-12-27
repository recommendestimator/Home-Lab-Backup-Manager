using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

public class BackupJob
{
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty; 

    /// <summary>
    /// URL and filesystem-safe identifier (i.e., "immich", "reactive-resume").
    /// </summary>
    [Required, MaxLength(80)]
    public string Slug { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    // --- Source & Exclusions ---
    [Required, MaxLength(500)]
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// "restic --exclude" patterns. Each path is seperated w/ a newline (\n) (e.g. "thumbs\nencoded-video").
    /// </summary>
    public string ExcludePatterns { get; set; } = string.Empty;

    // --- Safety Guards (Optional) ---
    /// <summary>
    /// Each path that should be mount-checked, with "mountpoint -q", before backing up. Each path is seperated w/ a newline (\n).
    /// </summary>
    public string RequiredMountpoints { get; set; } = string.Empty;

    /// <summary>
    /// File paths that must exist before backing up. Each path is seperated w/ a newline (\n).
    /// </summary>
    public string RequiredFiles { get; set; } = string.Empty;

    // --- Pre-Backup Hook (Optional) ---
    public string PreBackupHookCommand { get; set; } = string.Empty;
    public bool AbortOnHookFailure { get; set; } = true;

    // --- Local Restic Repo ---
    [Required, MaxLength(500)]
    public string LocalRepoPath { get; set; } = string.Empty;

    /// <summary>
    /// Entry path inside `pass` (e.g., "restic/repo-pass" or "restic/immich-pass").
    /// </summary>
    [Required, MaxLength(200)]
    public string ResticPassEntry { get; set; } = string.Empty;

    public int KeepDaily { get; set; } = 30;
    public int KeepWeekly { get; set; } = 12;
    public int KeepMonthly { get; set; } = 12;

    /// <summary>
    /// Day of week to run `restic prune` (null disables scheduled pruning).
    /// </summary>
    public DayOfWeek? PruneDayOfWeek { get; set; } = DayOfWeek.Sunday;
    public int PruneMaxUnusedPercent { get; set; } = 20;

    // --- Proton Drive Remote Mirror (Optional) ---
    public bool RemoteSyncEnabled { get; set; }

    /// <summary>
    /// Rclone destination path (e.g., "proton:Personal/Immich-Backups/restic-repo").
    /// </summary>
    [MaxLength(500)]
    public string? ProtonRemotePath { get; set; }

    // --- Schedule ---
    /// <summary>
    /// Standard 5-field cron expression, in the configured local timezone (e.g., "0 3 * * *").
    /// </summary>
    [Required, MaxLength(100)]
    public string CronExpression { get; set; } = "0 3 * * *";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<BackupRun> Runs { get; set; } = [];

    public IEnumerable<string> GetLines(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}