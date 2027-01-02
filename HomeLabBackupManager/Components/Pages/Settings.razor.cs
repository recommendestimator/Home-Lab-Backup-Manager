using HomeLabBackupManager.Data;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Secrets;
using Microsoft.EntityFrameworkCore;

namespace HomeLabBackupManager.Components.Pages;

/// <summary>
///     Settings and diagnostics page for inspecting host CLI/GPG readiness, bootstrapping or unlocking
///     the <c>pass</c> store, and editing singleton <see cref="AppSettings"/> defaults.
/// </summary>
public partial class Settings
{
    private AppSettings? _settings;
    private SystemHealthReport? _health;
    private string? _selectedGpgFingerprint;
    private string? _selectedKeygrip;
    private string _gpgPassphrase = string.Empty;
    private string? _message;
    private string? _error;
    private bool _busy;

    protected override async Task OnInitializedAsync()
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        _settings = await db.AppSettings.AsNoTracking().FirstAsync(s => s.Id == 1);
        await RefreshHealthAsync();
    }

    private async Task RefreshHealthAsync()
    {
        _health = await SecretService.GetSystemHealthAsync(_settings?.RcloneConfigPassEntry);
        _selectedGpgFingerprint = _health.SecretGpgKeys.FirstOrDefault()?.Fingerprint;
        _selectedKeygrip = _health.SecretGpgKeys.FirstOrDefault(k => k.EncryptionKeygrip is not null)?.EncryptionKeygrip;
    }

    private async Task SaveSettingsAsync()
    {
        if (_settings is null) return;
        _busy = true;
        _error = null;
        _message = null;
        try
        {
            await using var db = await DbFactory.CreateDbContextAsync();
            db.AppSettings.Update(_settings);
            await db.SaveChangesAsync();
            _message = "Settings saved.";
            await RefreshHealthAsync();
        }
        catch (Exception ex)
        {
            _error = $"Failed to save settings: {ex.Message}";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task InitPassWithSelectedKeyAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedGpgFingerprint)) return;
        _busy = true;
        _error = null;
        _message = null;
        try
        {
            var res = await SecretService.InitializePassAsync(_selectedGpgFingerprint);
            if (!res.Success) _error = res.Message;
            else _message = res.Message;
            await RefreshHealthAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task GenerateKeyAndInitPassAsync()
    {
        _busy = true;
        _error = null;
        _message = null;

        try
        {
            var beforeFingerprints = (await SecretService.ListSecretGpgKeysAsync())
                .Select(k => k.Fingerprint)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var (Success, Message) = await SecretService.GenerateAutomationGpgKeyAsync();
            if (!Success)
            {
                _error = Message;
                return;
            }

            var keys = await SecretService.ListSecretGpgKeysAsync();
            var newest = keys.FirstOrDefault(k => !beforeFingerprints.Contains(k.Fingerprint));
            if (newest is null)
            {
                _error = "GPG key generated, but could not locate its fingerprint.";
                return;
            }

            var initRes = await SecretService.InitializePassAsync(newest.Fingerprint);
            if (!initRes.Success) _error = initRes.Message;
            else _message = $"Generated automation GPG key and initialized pass ({newest.Fingerprint[^12..]}).";
            await RefreshHealthAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UnlockGpgAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedKeygrip) || string.IsNullOrWhiteSpace(_gpgPassphrase))
            return;

        _busy = true;
        _error = null;
        _message = null;
        try
        {
            var (Success, Message) = await SecretService.PresetGpgPassphraseAsync(_selectedKeygrip, _gpgPassphrase);
            // Clear the passphrase promptly even on failure so it stays out of component state.
            _gpgPassphrase = string.Empty;
            if (!Success) _error = Message;
            else _message = Message;
            await RefreshHealthAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private static string ProbeAlertClass(SecretReadStatus status) => status switch
    {
        SecretReadStatus.Success => "alert-success",
        SecretReadStatus.GpgLocked => "alert-warning",
        SecretReadStatus.PassNotInitialized => "alert-warning",
        _ => "alert-secondary"
    };
}