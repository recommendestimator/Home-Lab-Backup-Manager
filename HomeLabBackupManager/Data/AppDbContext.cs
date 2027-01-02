using HomeLabBackupManager.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Data;

/// <summary>
///     The DB context for the program; This class basically handles the communication to-and-from the SQLite tables for this program.
/// </summary>
/// <param name="options">Configuration params for the context, if any are passed through.</param>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Gets the <see cref="DbSet{TEntity}"/> used to query and modify <see cref="BackupJob"/> records.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>
    ///     <description><c>BackupJob</c> is the entity type (representing a single row).</description>
    ///   </item>
    ///   <item>
    ///     <description><c>BackupJobs</c> exposes the table/set of rows.</description>
    ///   </item>
    ///   <item>
    ///     <description><c>Set&lt;BackupJob&gt;()</c> retrieves the <see cref="DbSet{TEntity}"/> bound to this context.</description>
    ///   </item>
    /// </list>
    /// </remarks>
    public DbSet<BackupJob> BackupJobs => Set<BackupJob>();
    /// <summary>
    ///     Same logic as the BackupJobs param, just for the <see cref="BackupRun"/> table.
    /// </summary>
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    /// <summary>
    ///     Same logic as the BackupJobs param, just for the <see cref="Models.AppSettings"/> table.
    /// </summary>
    public DbSet<AppSettings> AppSettings => Set<AppSettings>();

    /// <summary>
    ///     Configures <see cref="BackupJob"/> and <see cref="BackupRun"/> before any data is added into them.
    ///     Is necessary to prevent issues in the DB.
    ///     <br/>
    ///     The following is configured for BackupJob:
    ///     <list type="number">
    ///         <item>
    ///             <description><c>Slug</c> is indexed, and set to always be a unique val in the table.</description>
    ///         </item>
    ///         <item>
    ///             <description>The relationship from <c>BackupJob</c> to <c>BackupRun</c> is one-to-many, with <c>BackupJobId</c> being
    ///             the FK for this.</description>
    ///         </item>
    ///         <item>
    ///             <description>Deletion is cascading; Deleting a job will delete its run history too.</description>
    ///         </item>
    ///     </list>
    ///     <br/>
    ///     The following is configured for BackupRun:
    ///     <list type="number">
    ///         <item>
    ///             <description>Make a secondary index of <c>(BackupJobId, StartedAtUtc)</c> to speed up run history queries ordered via time.</description>
    ///         </item>
    ///     </list>
    /// </summary>
    /// <param name="modelBuilder">The ModelBuilder API, used to actually configure the relationships amongst the tables modified in this func.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BackupJob>(entity =>
        {
            entity.HasIndex(j => j.Slug).IsUnique();
            entity.HasMany(j => j.Runs)
                  .WithOne(r => r.BackupJob)
                  .HasForeignKey(r => r.BackupJobId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BackupRun>(entity =>
        {
            entity.HasIndex(r => new { r.BackupJobId, r.StartedAtUtc });
        });
    }

    /// <summary>
    ///     Gets the cross-platform app data dir for the project.
    /// </summary>
    /// <returns>
    ///     The resolved directory path, such as <c>%LocalAppData%/home-lab-backup-manager</c> on Windows
    ///     or <c>~/.local/share/home-lab-backup-manager</c> on Linux (falling back to
    ///     <c>&lt;UserProfile&gt;/.local/share/home-lab-backup-manager</c> if needed).
    /// </returns>
    public static string GetAppDataDirectory()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share");
        }

        return Path.Combine(baseDir, "home-lab-backup-manager");
    }

    /// <summary>
    ///     Initializes the app data directories, ensures the SQLite schema exists, enables WAL mode,
    ///     and seeds default <see cref="Models.AppSettings"/> if none exist.
    /// </summary>
    /// <param name="dbFactory">Factory used to create a short-lived <see cref="AppDbContext"/> instance.</param>
    /// <returns>A task that represents the async init operation.</returns>
    public static async Task InitializeAsync(IDbContextFactory<AppDbContext> dbFactory)
    {
        string dataDir = GetAppDataDirectory();
        string logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(logsDir);

        await using AppDbContext db = await dbFactory.CreateDbContextAsync();

        // NOTE: EnsureCreatedAsync() will make tables from the current model, but will NOT run migrations.
        // If the schema ever changes, logic for migrating/recreating the DB will be needed.
        await db.Database.EnsureCreatedAsync();

        // Allow background backup jobs write status while Blazor UI reads smoothly.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

        if (!await db.AppSettings.AnyAsync(s => s.Id == 1))
        {
            db.AppSettings.Add(new AppSettings
            {
                Id = 1,
                RcloneConfigPassEntry = "rclone/config-pass",
                LogsRootDirectory = logsDir,
                TimeZoneId = TimeZoneInfo.Local.Id
            });
            await db.SaveChangesAsync();
        }
    }
}