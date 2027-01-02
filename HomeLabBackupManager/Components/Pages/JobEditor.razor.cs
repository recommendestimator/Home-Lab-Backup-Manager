using System.Text.RegularExpressions;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Execution;
using HomeLabBackupManager.Services.Scheduling;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Components.Pages;

/// <summary>
///     Editor page for creating, updating, testing, and deleting <see cref="BackupJob"/> configurations,
///     including guard/hook dry runs and <c>pass</c> + <c>restic</c> repository bootstrapping.
/// </summary>
public partial class JobEditor
{
    /// <summary>
    ///     Optional job primary key when editing an existing job; <see langword="null"/> for creation.
    /// </summary>
    [Parameter] public int? Id { get; set; }

    private bool _isEdit => Id.HasValue;
    private bool _loading = true;
    private bool _saving;
    private bool _testingGuards;
    private bool _testingHook;
    private bool _initializingRepo;
    private bool _confirmDelete;
    private bool _loaded;
    private int? _loadedId;
    private string _timeZoneId = TimeZoneInfo.Local.Id;
    private string? _error;
    private string? _statusMessage;
    private string? _generatedPassword;

    private BackupJob _job = new();
    private GuardEvaluationResult? _guardTestResult;
    private HookExecutionResult? _hookTestResult;

    private string PruneDayString
    {
        get => _job.PruneDayOfWeek?.ToString() ?? string.Empty;
        set => _job.PruneDayOfWeek = Enum.TryParse<DayOfWeek>(value, out var parsed) ? parsed : null;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded && _loadedId == Id)
            return;

        _loaded = true;
        _loadedId = Id;

        _loading = true;
        _error = null;
        _statusMessage = null;
        _generatedPassword = null;
        _guardTestResult = null;
        _hookTestResult = null;
        _confirmDelete = false;
        _job = new();

        await using var db = await DbFactory.CreateDbContextAsync();
        var settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1);
        _timeZoneId = settings.TimeZoneId;

        if (Id.HasValue)
        {
            var existing = await db.BackupJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == Id.Value);
            if (existing is null)
                _error = $"Backup job #{Id.Value} was not found.";
            else
                _job = existing;
        }

        _loading = false;
    }

    private void AutoFillSlug()
    {
        if (_isEdit || string.IsNullOrWhiteSpace(_job.Name)) return;

        var slug = Regex.Replace(_job.Name.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        _job.Slug = slug;

        if (string.IsNullOrWhiteSpace(_job.ResticPassEntry) && !string.IsNullOrWhiteSpace(slug))
            _job.ResticPassEntry = $"restic/{slug}-pass";
    }

    private async Task TestGuardsAsync()
    {
        _testingGuards = true;
        _error = null;
        try
        {
            _guardTestResult = await GuardService.RunGuardsAsync(_job);
        }
        finally
        {
            _testingGuards = false;
        }
    }

    private async Task TestHookAsync()
    {
        _testingHook = true;
        _error = null;
        try
        {
            _hookTestResult = await GuardService.RunPreBackupHookAsync(_job);
        }
        finally
        {
            _testingHook = false;
        }
    }

    // Refuses to overwrite an existing pass entry so an accidental click cannot orphan a repo key.
    private async Task GeneratePassAndInitRepoAsync()
    {
        _error = null;
        _statusMessage = null;

        if (string.IsNullOrWhiteSpace(_job.LocalRepoPath) || string.IsNullOrWhiteSpace(_job.ResticPassEntry))
        {
            _error = "Fill in both Local Repo Path and pass Secret Entry Path first.";
            return;
        }

        if (!SecretService.IsValidEntryPath(_job.ResticPassEntry))
        {
            _error = "Invalid pass entry path. Example: restic/reactive-resume-pass";
            return;
        }

        if (SecretService.EntryExists(_job.ResticPassEntry))
        {
            _error = $"pass entry '{_job.ResticPassEntry}' already exists. Refusing to overwrite.";
            return;
        }

        _initializingRepo = true;
        try
        {
            var password = SecretService.GenerateRandomPassword();
            var saveRes = await SecretService.SetSecretAsync(_job.ResticPassEntry, password);
            if (!saveRes.Success)
            {
                _error = $"Failed saving secret to pass: {saveRes.Message}";
                return;
            }

            var initRes = await ResticRunner.InitializeRepoAsync(_job.LocalRepoPath, password);
            if (!initRes.Success)
            {
                _error = $"Secret saved to pass, but restic init failed: {initRes.Message}";
                return;
            }

            _generatedPassword = password;
            _statusMessage = initRes.Message;
        }
        finally
        {
            _initializingRepo = false;
        }
    }

    private async Task InitRepoWithExistingPassAsync()
    {
        _error = null;
        _statusMessage = null;

        if (string.IsNullOrWhiteSpace(_job.LocalRepoPath) || string.IsNullOrWhiteSpace(_job.ResticPassEntry))
        {
            _error = "Fill in both Local Repo Path and pass Secret Entry Path first.";
            return;
        }

        _initializingRepo = true;
        try
        {
            var initRes = await ResticRunner.InitializeRepoFromPassAsync(_job.LocalRepoPath, _job.ResticPassEntry);
            if (!initRes.Success)
            {
                _error = initRes.Message;
                return;
            }
            _statusMessage = initRes.Message;
        }
        finally
        {
            _initializingRepo = false;
        }
    }

    private async Task SaveAsync()
    {
        _error = null;
        _statusMessage = null;

        _job.Slug = Regex.Replace(_job.Slug.Trim().ToLowerInvariant(), @"[^a-z0-9\-_]+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(_job.Slug))
        {
            _error = "Slug is required (letters, numbers, hyphens).";
            return;
        }

        if (!BackupSchedulerService.IsValidCron(_job.CronExpression))
        {
            _error = "Please enter a valid 5-field cron expression (e.g., 0 3 * * *).";
            return;
        }

        if (_job.RemoteSyncEnabled && string.IsNullOrWhiteSpace(_job.ProtonRemotePath))
        {
            _error = "Enter a Proton Drive destination path or disable remote sync.";
            return;
        }

        _saving = true;
        try
        {
            await using var db = await DbFactory.CreateDbContextAsync();

            var duplicateSlug = await db.BackupJobs.AnyAsync(j => j.Slug == _job.Slug && j.Id != _job.Id);
            if (duplicateSlug)
            {
                _error = $"Another job already uses slug '{_job.Slug}'.";
                return;
            }

            _job.UpdatedAtUtc = DateTime.UtcNow;

            if (_isEdit)
            {
                db.BackupJobs.Update(_job);
            }
            else
            {
                _job.CreatedAtUtc = DateTime.UtcNow;
                db.BackupJobs.Add(_job);
            }

            await db.SaveChangesAsync();
            Nav.NavigateTo("/");
        }
        finally
        {
            _saving = false;
        }
    }

    // Only removes DB rows (job + cascade history); local restic repos and logs on disk are untouched.
    private async Task DeleteAsync()
    {
        if (!Id.HasValue) return;
        await using var db = await DbFactory.CreateDbContextAsync();
        var existing = await db.BackupJobs.FirstOrDefaultAsync(j => j.Id == Id.Value);
        if (existing is not null)
        {
            db.BackupJobs.Remove(existing);
            await db.SaveChangesAsync();
        }
        Nav.NavigateTo("/");
    }
}