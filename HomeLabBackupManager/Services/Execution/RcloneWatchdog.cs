using System.Diagnostics;
using System.Text.RegularExpressions;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Secrets;

namespace HomeLabBackupManager.Services.Execution;

public record WatchdogSyncResult(
    bool Succeeded,
    int AttemptsUsed,
    string? LastAttemptLogPath,
    string? Summary,
    string? ErrorMessage);

public partial class RcloneWatchdog(PassSecretService secretService, ProcessRunner processRunner)
{
    // Matches bytes line: "Transferred:   12.345 GiB / 126.327 GiB, 10%..."
    [GeneratedRegex(@"Transferred:\s+([0-9.]+\s*[A-Za-z]*B)\s*/", RegexOptions.IgnoreCase)]
    private static partial Regex BytesTransferredRegex();

    // Matches file-count line: "Transferred:   12 / 50, 24%" (no byte unit before '/')
    [GeneratedRegex(@"Transferred:\s+(\d+)\s*/\s*\d+", RegexOptions.IgnoreCase)]
    private static partial Regex FilesTransferredRegex();

    [GeneratedRegex(@"Checks:\s+(\d+)\s*/", RegexOptions.IgnoreCase)]
    private static partial Regex ChecksRegex();

    [GeneratedRegex(@"Listed:?\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListedRegex();

    [GeneratedRegex(@"Deleted:\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DeletedRegex();

    private readonly record struct ProgressTuple(
        string Bytes,
        string Files,
        string Checks,
        string Listed,
        string Deleted);

    public async Task<WatchdogSyncResult> SyncAsync(
        BackupJob job,
        AppSettings settings,
        string watchdogLogsDir,
        Action<string>? onLog = null,
        Action<string>? onTelemetry = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(job.ProtonRemotePath))
            return new(false, 0, null, null, "Proton remote path is empty.");

        var configSecret = await secretService.GetSecretAsync(settings.RcloneConfigPassEntry, ct);
        if (configSecret.Status != SecretReadStatus.Success || string.IsNullOrEmpty(configSecret.Value))
        {
            var err = $"Failed to read rclone config password from pass '{settings.RcloneConfigPassEntry}' ({configSecret.Status}): {configSecret.ErrorMessage}";
            onLog?.Invoke($"[watchdog] ERROR {err}");
            return new(false, 0, null, null, err);
        }

        Directory.CreateDirectory(watchdogLogsDir);

        var maxAttempts = Math.Max(1, settings.WatchdogMaxAttempts);
        var stallTimeout = TimeSpan.FromMinutes(Math.Max(1, settings.WatchdogStallMinutes));
        var statsSeconds = Math.Max(5, settings.WatchdogStatsSeconds);
        var budgetDeadline = DateTimeOffset.UtcNow.AddHours(Math.Max(1, settings.WatchdogBudgetHours));

        string? lastLogPath = null;
        string? lastError = null;
        var attemptsUsed = 0;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (DateTimeOffset.UtcNow >= budgetDeadline)
            {
                lastError = $"Time budget ({settings.WatchdogBudgetHours}h) exhausted before attempt {attempt}/{maxAttempts}.";
                onLog?.Invoke($"[watchdog] ERROR {lastError}");
                break;
            }

            attemptsUsed = attempt;
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            lastLogPath = Path.Combine(watchdogLogsDir, $"rclone-try{attempt}-{timestamp}.log");

            onLog?.Invoke($"[watchdog] === attempt {attempt}/{maxAttempts} ===");
            onTelemetry?.Invoke($"Starting attempt {attempt}/{maxAttempts}...");

            var (succeeded, stalled, exitCode, summaryLine) = await RunSingleAttemptAsync(
                job,
                settings,
                configSecret.Value,
                statsSeconds,
                stallTimeout,
                budgetDeadline,
                attempt,
                maxAttempts,
                lastLogPath,
                onLog,
                onTelemetry,
                ct);

            if (succeeded)
            {
                onLog?.Invoke($"[watchdog] SYNC COMPLETE ({lastLogPath})");
                return new WatchdogSyncResult(
                    Succeeded: true,
                    AttemptsUsed: attemptsUsed,
                    LastAttemptLogPath: lastLogPath,
                    Summary: $"Synced to {job.ProtonRemotePath} on try {attempt}/{maxAttempts}" +
                             (summaryLine is not null ? $" ({summaryLine})" : string.Empty),
                    ErrorMessage: null);
            }

            lastError = stalled
                ? $"Attempt {attempt}/{maxAttempts} stalled (no progress for {settings.WatchdogStallMinutes}m)."
                : $"Attempt {attempt}/{maxAttempts} exited with code {exitCode}.";

            onLog?.Invoke($"[watchdog] {lastError} See {lastLogPath}");

            if (attempt < maxAttempts && DateTimeOffset.UtcNow < budgetDeadline)
            {
                var backoffSeconds = Math.Min(30, 5 * attempt);
                onLog?.Invoke($"[watchdog] Waiting {backoffSeconds}s before retry...");
                onTelemetry?.Invoke($"Retrying in {backoffSeconds}s (try {attempt + 1}/{maxAttempts})...");
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct);
            }
        }

        return new WatchdogSyncResult(
            Succeeded: false,
            AttemptsUsed: attemptsUsed,
            LastAttemptLogPath: lastLogPath,
            Summary: null,
            ErrorMessage: lastError ?? "Proton Drive sync failed after exhausting attempts.");
    }

    public async Task<(bool Succeeded, string Message)> RunCleanupAsync(
        string protonRemotePath,
        AppSettings settings,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        var remoteRoot = ExtractRemoteRoot(protonRemotePath);
        if (remoteRoot is null)
            return (false, $"Could not determine rclone remote prefix from '{protonRemotePath}'.");

        var configSecret = await secretService.GetSecretAsync(settings.RcloneConfigPassEntry, ct);
        if (configSecret.Status != SecretReadStatus.Success || string.IsNullOrEmpty(configSecret.Value))
            return (false, $"Failed to read rclone config password: {configSecret.ErrorMessage}");

        onLog?.Invoke($"[cleanup] Running rclone cleanup {remoteRoot}...");
        var res = await processRunner.RunAsync(
            "rclone",
            ["cleanup", remoteRoot],
            environmentVariables: new Dictionary<string, string>
            {
                ["RCLONE_CONFIG_PASS"] = configSecret.Value
            },
            onOutputLine: (line, _) => onLog?.Invoke($"[cleanup] {line}"),
            ct: ct);

        if (res.ExitCode == 0)
        {
            onLog?.Invoke($"[cleanup] Proton trash cleanup completed ({res.Duration.TotalSeconds:F1}s).");
            return (true, "Cleanup completed.");
        }

        var msg = $"rclone cleanup exited with code {res.ExitCode}.";
        onLog?.Invoke($"[cleanup] WARNING {msg}");
        return (false, msg);
    }

    private async Task<(bool Succeeded, bool Stalled, int ExitCode, string? LastSummary)> RunSingleAttemptAsync(
        BackupJob job,
        AppSettings settings,
        string rcloneConfigPass,
        int statsSeconds,
        TimeSpan stallTimeout,
        DateTimeOffset budgetDeadline,
        int attempt,
        int maxAttempts,
        string attemptLogPath,
        Action<string>? onLog,
        Action<string>? onTelemetry,
        CancellationToken externalCt)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "rclone",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["PATH"] = PassSecretService.BuildRuntimePath();
        psi.Environment["RCLONE_CONFIG_PASS"] = rcloneConfigPass;

        var args = new[]
        {
            "sync",
            job.LocalRepoPath,
            job.ProtonRemotePath!,
            "--size-only",
            "--fast-list",
            "--delete-after",
            "--timeout", "2m",
            "--contimeout", "2m",
            "--retries", "5",
            "--low-level-retries", "3",
            "--protondrive-replace-existing-draft=true",
            "--transfers", Math.Max(1, settings.RcloneTransfers).ToString(),
            "--checkers", Math.Max(1, settings.RcloneCheckers).ToString(),
            "--tpslimit", Math.Max(1, settings.RcloneTpsLimit).ToString(),
            "--stats", $"{statsSeconds}s",
            "--stats-log-level", "NOTICE",
            "--log-level", "INFO"
        };
        
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        await using var logWriter = new StreamWriter(attemptLogPath, append: false) { AutoFlush = true };

        var stateLock = new Lock();
        var curBytes = "0 B";
        var curFiles = "0";
        var curChecks = "0";
        var curListed = "0";
        var curDeleted = "0";

        ProgressTuple? lastProgress = null;
        var lastProgressUtc = DateTimeOffset.UtcNow;
        var stalled = false;
        string? lastSummary = null;

        void HandleLine(string line)
        {
            lock (stateLock)
            {
                logWriter.WriteLine(line);

                var bytesMatch = BytesTransferredRegex().Match(line);
                if (bytesMatch.Success)
                {
                    curBytes = bytesMatch.Groups[1].Value.Trim();
                }
                else
                {
                    var filesMatch = FilesTransferredRegex().Match(line);
                    if (filesMatch.Success)
                        curFiles = filesMatch.Groups[1].Value;
                }

                var checksMatch = ChecksRegex().Match(line);
                if (checksMatch.Success)
                    curChecks = checksMatch.Groups[1].Value;

                var listedMatch = ListedRegex().Match(line);
                if (listedMatch.Success)
                    curListed = listedMatch.Groups[1].Value;

                var deletedMatch = DeletedRegex().Match(line);
                if (deletedMatch.Success)
                    curDeleted = deletedMatch.Groups[1].Value;

                if (line.Contains("Elapsed time:", StringComparison.OrdinalIgnoreCase))
                {
                    var now = DateTimeOffset.UtcNow;
                    var current = new ProgressTuple(curBytes, curFiles, curChecks, curListed, curDeleted);

                    if (lastProgress is null || current != lastProgress.Value)
                    {
                        lastProgress = current;
                        lastProgressUtc = now;
                    }

                    var stallSecs = (int)(now - lastProgressUtc).TotalSeconds;
                    lastSummary = $"{curBytes} | files {curFiles} | checks {curChecks} | listed {curListed} | del {curDeleted} | stall {stallSecs}s | try {attempt}/{maxAttempts}";

                    onLog?.Invoke($"[watchdog] {lastSummary}");
                    onTelemetry?.Invoke(lastSummary);

                    if (now - lastProgressUtc >= stallTimeout)
                    {
                        stalled = true;
                        attemptCts.Cancel();
                    }
                }
            }
        }

        process.Start();

        async Task PumpAsync(StreamReader reader)
        {
            try
            {
                while (await reader.ReadLineAsync(attemptCts.Token) is { } line)
                    HandleLine(line);
            }
            catch (OperationCanceledException)
            {
                // Expected on stall kill or user cancel
            }
        }

        // Background silence/budget monitor in case rclone stops printing stats blocks altogether
        var monitorTask = Task.Run(async () =>
        {
            try
            {
                while (!attemptCts.Token.IsCancellationRequested && !process.HasExited)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), attemptCts.Token);

                    DateTimeOffset progressTime;
                    lock (stateLock) progressTime = lastProgressUtc;

                    var now = DateTimeOffset.UtcNow;
                    if (now - progressTime >= stallTimeout || now >= budgetDeadline)
                    {
                        lock (stateLock) stalled = true;
                        attemptCts.Cancel();
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal exit
            }
        }, CancellationToken.None);

        var stdoutTask = PumpAsync(process.StandardOutput);
        var stderrTask = PumpAsync(process.StandardError);

        try
        {
            await process.WaitForExitAsync(attemptCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (externalCt.IsCancellationRequested)
                throw;
        }
        finally
        {
            if (!attemptCts.IsCancellationRequested)
                attemptCts.Cancel();

            await Task.WhenAll(stdoutTask, stderrTask, monitorTask);
        }

        var exitCode = process.HasExited ? process.ExitCode : -1;
        return (!stalled && exitCode == 0, stalled, exitCode, lastSummary);
    }

    private static string? ExtractRemoteRoot(string remotePath)
    {
        var colonIndex = remotePath.IndexOf(':');
        return colonIndex > 0 ? remotePath[..(colonIndex + 1)] : null;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore if already exited
        }
    }
}