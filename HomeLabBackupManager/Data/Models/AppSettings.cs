using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

public class AppSettings
{
    public int Id { get; set; } = 1;

    [Required, MaxLength(200)]
    public string RcloneConfigPassEntry { get; set; } = "rclone/config-pass";

    [Required, MaxLength(500)]
    public string LogsRootDirectory { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;

    // Global Proton Drive rclone & watchdog defaults
    public int RcloneTransfers { get; set; } = 4;
    public int RcloneCheckers { get; set; } = 8;
    public int RcloneTpsLimit { get; set; } = 12;
    public int WatchdogStallMinutes { get; set; } = 5;
    public int WatchdogStatsSeconds { get; set; } = 30;
    public int WatchdogMaxAttempts { get; set; } = 8;
    public int WatchdogBudgetHours { get; set; } = 20;
    public bool RunProtonCleanup { get; set; } = true;
}