using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Scheduling;
using HomeLabBackupManager.Services.Secrets;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Components.Pages;

/// <summary>
///     Dashboard page displaying configured backup jobs, schedule previews, host health warnings,
///     and live telemetry/log streaming for active runs.
/// </summary>
public partial class Home : IDisposable
{
    private bool _loading = true;
    private string _timeZoneId = TimeZoneInfo.Local.Id;
    private string? _healthWarning;
    private List<BackupJob> _jobs = [];
    private readonly Lock _stateLock = new();
    private Dictionary<int, BackupRun> _latestRunByJob = [];
    private readonly HashSet<int> _expandedLiveLogs = [];
    private readonly HashSet<int> _trackedRunningIds = [];
    private DateTime _lastRenderUtc = DateTime.MinValue;
    private bool _disposed;

    protected override async Task OnInitializedAsync()
    {
        Broadcaster.OnStateChanged += HandleStateChanged;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        var settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1);
        _timeZoneId = settings.TimeZoneId;

        _jobs = await db.BackupJobs.AsNoTracking()
            .OrderBy(j => j.Name)
            .ToListAsync();

        // SQLite/EF translation note: verify query plan if run history grows large; GroupBy+First can materialize per-group.
        var latestRuns = await db.BackupRuns.AsNoTracking()
            .GroupBy(r => r.BackupJobId)
            .Select(g => g.OrderByDescending(r => r.StartedAtUtc).First())
            .ToListAsync();

        _latestRunByJob = latestRuns.ToDictionary(r => r.BackupJobId);

        var activeRuns = Broadcaster.GetAllActiveRuns();
        lock (_stateLock)
        {
            _trackedRunningIds.Clear();
            foreach (var run in activeRuns)
                _trackedRunningIds.Add(run.JobId);
        }

        // Spawns external CLI version/pass probes; cache or defer if dashboard refreshes become frequent.
        var health = await SecretService.GetSystemHealthAsync(settings.RcloneConfigPassEntry);
        _healthWarning = health.ProbeStatus switch
        {
            SecretReadStatus.PassNotInitialized => "Password store (~/.password-store) is not initialized yet.",
            SecretReadStatus.GpgLocked => "GPG key is locked in gpg-agent — scheduled and manual runs will fail until unlocked.",
            _ => health.Tools.Any(t => !t.IsAvailable)
                ? $"Missing required tools: {string.Join(", ", health.Tools.Where(t => !t.IsAvailable).Select(t => t.Name))}"
                : null
        };

        _loading = false;
    }

    private void RunNow(int jobId)
    {
        if (Orchestrator.TryStartJobInBackground(jobId, BackupTrigger.Manual))
        {
            _expandedLiveLogs.Add(jobId);
            lock (_stateLock)
            {
                _trackedRunningIds.Add(jobId);
            }
        }
    }
    private void CancelJob(int jobId) => Orchestrator.CancelJob(jobId);

    private void ToggleLiveLog(int jobId)
    {
        if (!_expandedLiveLogs.Add(jobId))
            _expandedLiveLogs.Remove(jobId);
    }

    // Broadcaster callbacks can arrive off the Blazor synchronization context; throttle to ~4 renders/sec.
    private void HandleStateChanged(int jobId)
    {
        if (_disposed) return;

        var isNowRunning = Broadcaster.IsJobRunning(jobId);
        bool justFinished;

        lock (_stateLock)
        {
            justFinished = !isNowRunning && _trackedRunningIds.Remove(jobId);
            if (isNowRunning)
                _trackedRunningIds.Add(jobId);

            var now = DateTime.UtcNow;
            if (!justFinished && (now - _lastRenderUtc).TotalMilliseconds < 250)
                return;

            _lastRenderUtc = now;
        }

        _ = InvokeAsync(async () =>
        {
            if (_disposed) return;
            // Reload DB state on completion so Last Run reflects final status/error/summary.
            if (justFinished)
                await LoadAsync();
            StateHasChanged();
        });
    }

    private string FormatLocal(DateTime utc)
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(_timeZoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz)
                .ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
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

    /// <summary>
    /// Unsubscribes from <see cref="RunStateBroadcaster"/> so background runs do not retain this circuit.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        Broadcaster.OnStateChanged -= HandleStateChanged;
        GC.SuppressFinalize(this);
    }
}