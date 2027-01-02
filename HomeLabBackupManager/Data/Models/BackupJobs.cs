using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

/// <summary>
///     The "Backup Job" table of the DB. Each row of this table contains the nitty-gritty configurations of a particular service's backup job.
///     Is configured via the client.
/// </summary>
public class BackupJob
{
    /// <summary>
    ///     The ID of the Backup Job.
    /// </summary>
    [Key]
    public int Id { get; set; }

    /// <summary>
    ///     Desired name of the job.
    /// </summary>
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty; 
    /// <summary>
    ///     URL and filesystem-safe ID (i.e., "immich", "reactive-resume").
    /// </summary>
    [Required, MaxLength(80)]
    public string Slug { get; set; } = string.Empty;

    /// <summary>
    ///     Basically "is this job ON or OFF" (like in terms of its scheduling).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     The filepath of the folder the job should be backing up (ie. "/mnt/[SERVICE]/main_data").
    /// </summary>
    [Required, MaxLength(500)]
    public string SourcePath { get; set; } = string.Empty;
    /// <summary>
    ///     <c>restic --exclude</c> patterns. Each path is seperated w/ a newline (\n) (e.g. "thumbs\nencoded-video").
    /// </summary>
    public string ExcludePatterns { get; set; } = string.Empty;

    /// <summary>
    ///     Each path that should be mount-checked, with <c>mountpoint -q</c>, before backing up. Each path is seperated w/ a newline (\n).
    /// </summary>
    public string RequiredMountpoints { get; set; } = string.Empty;
    /// <summary>
    ///     File paths that must exist before backing up. Each path is seperated w/ a newline (\n).
    /// </summary>
    public string RequiredFiles { get; set; } = string.Empty;

    /// <summary>
    ///     If desired, the client can input a bash script here. Before each run occurs, whatever code is in here
    ///     will run, effectively serving as a pre-backup hook. 
    /// </summary>
    public string PreBackupHookCommand { get; set; } = string.Empty;
    /// <summary>
    ///     "Should the run abort if the pre-backup hook fails?"
    /// </summary>
    public bool AbortOnHookFailure { get; set; } = true;

    /// <summary>
    ///     The filepath for where the local restic backup will be stored at.
    /// </summary>
    [Required, MaxLength(500)]
    public string LocalRepoPath { get; set; } = string.Empty;

    /// <summary>
    ///     Entry path inside <c>pass</c>, where this particular backup configuration's restic password will be
    ///     held in (e.g., "restic/repo-pass" or "restic/immich-pass").
    /// </summary>
    [Required, MaxLength(200)]
    public string ResticPassEntry { get; set; } = string.Empty;

    /// <summary>
    ///     Restic rentention policy for days ("Restic will hold the last <c>X</c> days worth of snapshots).
    /// </summary>
    public int KeepDaily { get; set; } = 30;
    /// <summary>
    ///     Restic rentention policy for weeks ("Restic will hold latest <c>X</c> weekly snapshots).
    /// </summary>
    public int KeepWeekly { get; set; } = 12;
    /// <summary>
    ///     Restic rentention policy for months ("Restic will hold latest <c>X</c> monthly snapshots).
    /// </summary>
    public int KeepMonthly { get; set; } = 12;

    /// <summary>
    ///     Which day of the week to run <c>restic prune</c> (<c>null</c> disables scheduled pruning).
    /// </summary>
    public DayOfWeek? PruneDayOfWeek { get; set; } = DayOfWeek.Sunday;
    /// <summary>
    ///     Basically the maximum allowed usused data in the restic repo AFTER pruning (<c>restic prune --max-unused X%</c>).
    ///     <br/>
    ///     A lower value sacrifies upload time for space.
    ///     A high value sacrifices space for upload time.
    ///     <br/>
    ///     Can set it to <c>100</c>, but is highly NOT recommended. The repo will bloat massively over time. 
    /// </summary>
    public int PruneMaxUnusedPercent { get; set; } = 20;

    /// <summary>
    ///     "Do you want this service's local backup to be remote mirrored to Proton Drive?"
    /// </summary>
    public bool RemoteSyncEnabled { get; set; }

    /// <summary>
    ///     Where the remote mirror will go to in Proton.
    ///     You need to follow Proton API filepath naming convention here (e.g., "proton:Personal/[SERVICE]/restic-repo").
    /// </summary>
    [MaxLength(500)]
    public string? ProtonRemotePath { get; set; }

    /// <summary>
    ///     A standard 5-field cron expression, in the configured local timezone (e.g., <c>0 3 * * *</c>).
    /// </summary>
    [Required, MaxLength(100)]
    public string CronExpression { get; set; } = "0 3 * * *";

    /// <summary>
    ///     What time this service backup config was made in.
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>
    ///     Latest time of the most up-to-date update of this configuration.
    /// </summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    ///     A list of every run, stored in <see cref="BackupRun"/>, associated with this service's configuration.
    /// </summary>
    public List<BackupRun> Runs { get; set; } = [];

    /// <summary>
    ///     Converts a multi-lined string into a collection of trimmed, non-empty lines.
    ///     Is typically used for the client inputs for stuff like <see cref="ExcludePatterns"/> or <see cref="RequiredFiles"/>.
    /// </summary>
    /// <param name="value">The string you wanna split up.</param>
    /// <returns>A collection of trimmed, non-empty lines.</returns>
    /// <example>
    ///     <code>
    ///         var lines = GetLines("alpha\n  beta  \n\n  gamma");
    ///         // lines = ["alpha", "beta", "gamma"]
    ///     </code>
    /// </example>
    public IEnumerable<string> GetLines(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}