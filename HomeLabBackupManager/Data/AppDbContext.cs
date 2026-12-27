using HomeLabBackupManager.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<BackupJob> BackupJobs => Set<BackupJob>();
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    public DbSet<AppSettings> AppSettings => Set<AppSettings>();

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

    public static string GetAppDataDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share");
        }

        return Path.Combine(baseDir, "home-lab-backup-manager");
    }

    public static async Task InitializeAsync(IDbContextFactory<AppDbContext> dbFactory)
    {
        var dataDir = GetAppDataDirectory();
        var logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(logsDir);

        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();

        // WAL mode lets background backup jobs write status while Blazor reads smoothly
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