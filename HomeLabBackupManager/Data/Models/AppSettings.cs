using System.ComponentModel.DataAnnotations;

namespace HomeLabBackupManager.Data.Models;

/// <summary>
///     The "App Settings" table for the project's DB. Contains high-level config options for the Backup Manager, which the client should be able to 
///     customize within the "Settings.razor" page.
/// </summary>
public class AppSettings
{
    /// <summary>
    /// The ID for the AppSettings table.
    /// </summary>
    [Key]
    public int Id { get; set; } = 1;

    /// <summary>
    ///     The filepath, relative to what'd you get if you ran <c>pass show</c> on CLI, for where the rclone password is stored (ie. "rclone/config-pass").
    /// </summary>
    [Required, MaxLength(200)]
    public string RcloneConfigPassEntry { get; set; } = "rclone/config-pass";

    /// <summary>
    ///     The filepath, using absolute pathing ( NOT <c>~/.../logs</c>, but smth like <c>/var/.../logs</c>) where all log files will be stored in.
    /// </summary>
    [Required, MaxLength(500)]
    public string LogsRootDirectory { get; set; } = string.Empty;

    /// <summary>
    ///     Timezone of the server/scheduler. Should be retrieved automatically, although if that doesn't work, you can configure the timezone to an ID here:
    ///     <see href="https://en.wikipedia.org/wiki/List_of_tz_database_time_zones"/>
    /// </summary>
    [Required, MaxLength(100)]
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;

    /// <summary>
    ///     The # of files you wanna transfer in parallel. Don't recommend going over <c>8</c>, as the API gets hella flaky past that point.
    /// </summary>
    public int RcloneTransfers { get; set; } = 4;
    /// <summary>
    ///     # of parallel dir listers/file comparators during sync. Don't recommend going above <c>16</c>, as it will start bottlenecking the API.
    /// </summary>
    public int RcloneCheckers { get; set; } = 8;
    /// <summary>
    ///     Caps the # of HTTP API calls per-second. If you set this to <c>0</c>, it is uncapped (not recommended). Going above <c>36</c> is where I've found the 
    ///     Proton API to begin spamming back 429/403 errors.
    /// </summary>
    public int RcloneTpsLimit { get; set; } = 12;
    /// <summary>
    ///     How long, in minutes, the Watchdog script should wait on a stall before actually restarting the script. Recommend
    ///     somewhere around 2-5 minutes.
    /// </summary>
    public int WatchdogStallMinutes { get; set; } = 5;
    /// <summary>
    ///     How often, in seconds, the Watchdog script should generate stats on the current rclone transfer. This should be set relative
    ///     to what you've set <see cref="WatchdogStallMinutes"/>. 
    ///     If it's high, can set it to like <c>60</c>. If the stall detector is low, set it to <c>15-30</c>.
    /// </summary>
    public int WatchdogStatsSeconds { get; set; } = 30;
    /// <summary>
    ///     How many retries the Watchdog script should do, before it gives up.
    ///     If you only got small things to upload, leave it as it.
    ///     If you know you got services that may take A WHILE to backup, I'd recommend bumping this up to smth like <c>+16</c>.
    /// </summary>
    public int WatchdogMaxAttempts { get; set; } = 8;
    /// <summary>
    ///     How long, in hours, the rclone transfer should run before it gives up.
    ///     If you only got small things to upload, leave it as is.
    ///     If you know you could be transfering lots of data, you can push it past <c>+24</c> hours.
    /// 
    ///     The script accounts for if a prior backup is running to, so cron scheduling won't get screwed over if you set this above <c>24</c>.
    /// </summary>
    public int WatchdogBudgetHours { get; set; } = 24;
    /// <summary>
    ///     Determines if <c>rclone cleanup proton:</c> is run after the remote mirror.
    ///     <br/>
    ///     Note that this empties the ENTIRE trash bin, not just any stuff that rclone sent to the trash bin.
    /// </summary>
    public bool RunProtonCleanup { get; set; } = true;
}