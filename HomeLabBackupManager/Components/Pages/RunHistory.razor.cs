using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Components.Pages;

/// <summary>
///     Displays recent backup runs with optional job filtering and an inspector for main run logs
///     and per-attempt <c>rclone</c> watchdog logs.
/// </summary>
public partial class RunHistory
{
    private const string MainLogLabel = "Main Run Log";
    private const long MaxLogTailBytes = 150 * 1024;

    /// <summary>
    ///     Optional job ID filter bound from the <c>?jobId=</c> query string.
    /// </summary>
    [SupplyParameterFromQuery(Name = "jobId")]
    public int? QueryJobId { get; set; }

    private string _timeZoneId = TimeZoneInfo.Local.Id;
    private string SelectedJobFilter { get; set; } = string.Empty;
    private List<BackupJob> _jobs = [];
    private List<BackupRun> _runs = [];
    private BackupRun? _selectedRun;
    private List<string> _watchdogFiles = [];
    private string? _activeLogPath;
    private string _activeLogTitle = MainLogLabel;
    private string _activeLogContent = string.Empty;
    private bool _logTruncated;
    private bool _initialized;
    private int? _lastQueryJobId;

    protected override async Task OnInitializedAsync()
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        var settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1);
        _timeZoneId = settings.TimeZoneId;
        _jobs = await db.BackupJobs.AsNoTracking().OrderBy(j => j.Name).ToListAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_initialized && QueryJobId == _lastQueryJobId)
            return;

        _initialized = true;
        _lastQueryJobId = QueryJobId;
        SelectedJobFilter = QueryJobId?.ToString() ?? string.Empty;
        _selectedRun = null;

        await LoadRunsAsync();
    }

    private async Task LoadRunsAsync()
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        IQueryable<BackupRun> query = db.BackupRuns.AsNoTracking().Include(r => r.BackupJob);

        if (int.TryParse(SelectedJobFilter, out var jobId))
            query = query.Where(r => r.BackupJobId == jobId);

        _runs = await query
            .OrderByDescending(r => r.StartedAtUtc)
            .Take(100)
            .ToListAsync();
    }

    private void SelectRun(BackupRun run)
    {
        _selectedRun = run;
        _watchdogFiles = [];

        if (!string.IsNullOrWhiteSpace(run.WatchdogLogsDirectory) && Directory.Exists(run.WatchdogLogsDirectory))
        {
            _watchdogFiles = Directory.GetFiles(run.WatchdogLogsDirectory, "rclone-try*.log")
                .OrderBy(File.GetLastWriteTimeUtc)
                .ToList();
        }

        LoadFile(run.LogFilePath, MainLogLabel);
    }

    private void LoadFile(string? path, string title)
    {
        _activeLogPath = path;
        _activeLogTitle = title;
        _logTruncated = false;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _activeLogContent = "(Log file not found on disk.)";
            return;
        }

        // FileShare.ReadWrite allows inspecting logs while an active run is still appending.
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > MaxLogTailBytes)
        {
            fs.Seek(-MaxLogTailBytes, SeekOrigin.End);
            _logTruncated = true;
        }

        using var reader = new StreamReader(fs);
        _activeLogContent = reader.ReadToEnd();
    }

    private string FormatLocal(DateTime utc)
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(_timeZoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz)
                .ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch
        {
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
    }

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m" :
        d.TotalMinutes >= 1 ? $"{d.Minutes}m {d.Seconds}s" :
        $"{d.TotalSeconds:F1}s";

    private static string StatusBadge(BackupRunStatus status) => status switch
    {
        BackupRunStatus.Succeeded => "bg-success",
        BackupRunStatus.Failed => "bg-danger",
        BackupRunStatus.Canceled => "bg-warning text-dark",
        BackupRunStatus.Running => "bg-primary",
        _ => "bg-secondary"
    };
}