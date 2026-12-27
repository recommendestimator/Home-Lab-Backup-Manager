using System.Text.RegularExpressions;
using HomeLabBackupManager.Data.Models;
using HomeLabBackupManager.Services.Secrets;

namespace HomeLabBackupManager.Services.Execution;

public record ResticPhaseResult(
    bool Succeeded,
    string? SnapshotId,
    string? Summary,
    string? ErrorMessage);

public partial class ResticRunner(ProcessRunner processRunner, PassSecretService secretService)
{
    [GeneratedRegex(@"snapshot\s+([0-9a-f]{6,64})\s+saved", RegexOptions.IgnoreCase)]
    private static partial Regex SnapshotSavedRegex();

    public bool IsRepoInitialized(string localRepoPath) =>
        !string.IsNullOrWhiteSpace(localRepoPath)
        && File.Exists(Path.Combine(localRepoPath, "config"));

    public async Task<(bool Success, string Message)> InitializeRepoFromPassAsync(
        string localRepoPath,
        string resticPassEntry,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        var secret = await secretService.GetSecretAsync(resticPassEntry, ct);
        if (secret.Status != SecretReadStatus.Success || string.IsNullOrEmpty(secret.Value))
            return (false, secret.ErrorMessage ?? $"Could not read pass entry '{resticPassEntry}'.");

        return await InitializeRepoAsync(localRepoPath, secret.Value, onLog, ct);
    }

    public async Task<(bool Success, string Message)> InitializeRepoAsync(
        string localRepoPath,
        string resticPassword,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localRepoPath))
            return (false, "Local repo path is required.");

        if (IsRepoInitialized(localRepoPath))
            return (true, $"Restic repository already initialized at '{localRepoPath}'.");

        Directory.CreateDirectory(localRepoPath);
        onLog?.Invoke($"[restic] Initializing repository at {localRepoPath}...");

        var res = await processRunner.RunAsync(
            "restic",
            ["init"],
            environmentVariables: BuildResticEnv(localRepoPath, resticPassword),
            onOutputLine: (line, _) => onLog?.Invoke($"[restic] {line}"),
            ct: ct);

        return res.ExitCode == 0
            ? (true, $"Initialized Restic repository at '{localRepoPath}'.")
            : (false, string.IsNullOrWhiteSpace(res.Stderr) ? res.Stdout.Trim() : res.Stderr.Trim());
    }

    public async Task<ResticPhaseResult> RunLocalBackupAsync(
        BackupJob job,
        DateTimeOffset localNow,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        var secret = await secretService.GetSecretAsync(job.ResticPassEntry, ct);
        if (secret.Status != SecretReadStatus.Success || string.IsNullOrEmpty(secret.Value))
        {
            var err = $"Failed to retrieve Restic password from pass '{job.ResticPassEntry}' ({secret.Status}): {secret.ErrorMessage}";
            onLog?.Invoke($"[restic] ERROR {err}");
            return new ResticPhaseResult(false, null, null, err);
        }

        return await RunLocalBackupWithPasswordAsync(job, secret.Value, localNow, onLog, ct);
    }

    /// <summary>
    /// Runs unlock -> backup -> forget -> optional weekly prune using a supplied password.
    /// Useful for both production runs (after reading pass) and isolated smoke tests.
    /// </summary>
    public async Task<ResticPhaseResult> RunLocalBackupWithPasswordAsync(
        BackupJob job,
        string resticPassword,
        DateTimeOffset localNow,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        if (!IsRepoInitialized(job.LocalRepoPath))
        {
            var err = $"Restic repository at '{job.LocalRepoPath}' is not initialized (missing 'config'). Initialize it first.";
            onLog?.Invoke($"[restic] ERROR {err}");
            return new ResticPhaseResult(false, null, null, err);
        }

        var env = BuildResticEnv(job.LocalRepoPath, resticPassword);

        // 1. Clear stale locks from any previously killed run (non-fatal)
        onLog?.Invoke("[restic] Unlocking stale locks...");
        await processRunner.RunAsync(
            "restic",
            ["unlock"],
            environmentVariables: env,
            onOutputLine: (line, _) => onLog?.Invoke($"[restic] {line}"),
            ct: ct);

        // 2. Snapshot source directory with configured exclusions
        var backupArgs = new List<string> { "backup", job.SourcePath };
        foreach (var pattern in job.GetLines(job.ExcludePatterns))
        {
            backupArgs.Add("--exclude");
            backupArgs.Add(pattern);
        }

        onLog?.Invoke($"[restic] Starting backup of {job.SourcePath}...");
        string? snapshotId = null;
        string? addedSummary = null;

        var backupRes = await processRunner.RunAsync(
            "restic",
            backupArgs,
            environmentVariables: env,
            onOutputLine: (line, _) =>
            {
                onLog?.Invoke($"[restic] {line}");

                var snapMatch = SnapshotSavedRegex().Match(line);
                if (snapMatch.Success)
                    snapshotId = snapMatch.Groups[1].Value;

                if (line.StartsWith("Added to the repository:", StringComparison.OrdinalIgnoreCase))
                    addedSummary = line.Trim();
            },
            ct: ct);

        if (backupRes.ExitCode != 0)
        {
            var err = $"restic backup exited with code {backupRes.ExitCode}.";
            onLog?.Invoke($"[restic] ERROR {err}");
            return new ResticPhaseResult(false, snapshotId, addedSummary, err);
        }

        // 3. Apply retention policy (`restic forget`)
        var forgetArgs = new List<string> { "forget" };
        if (job.KeepDaily > 0) { forgetArgs.Add("--keep-daily"); forgetArgs.Add(job.KeepDaily.ToString()); }
        if (job.KeepWeekly > 0) { forgetArgs.Add("--keep-weekly"); forgetArgs.Add(job.KeepWeekly.ToString()); }
        if (job.KeepMonthly > 0) { forgetArgs.Add("--keep-monthly"); forgetArgs.Add(job.KeepMonthly.ToString()); }

        if (forgetArgs.Count > 1)
        {
            onLog?.Invoke($"[restic] Applying retention policy ({job.KeepDaily}d / {job.KeepWeekly}w / {job.KeepMonthly}m)...");
            var forgetRes = await processRunner.RunAsync(
                "restic",
                forgetArgs,
                environmentVariables: env,
                onOutputLine: (line, _) => onLog?.Invoke($"[restic] {line}"),
                ct: ct);

            if (forgetRes.ExitCode != 0)
            {
                var err = $"restic forget exited with code {forgetRes.ExitCode}.";
                onLog?.Invoke($"[restic] ERROR {err}");
                return new ResticPhaseResult(false, snapshotId, addedSummary, err);
            }
        }

        // 4. Weekly prune (if today matches job.PruneDayOfWeek)
        var pruned = false;
        if (job.PruneDayOfWeek.HasValue && localNow.DayOfWeek == job.PruneDayOfWeek.Value)
        {
            var maxUnused = Math.Clamp(job.PruneMaxUnusedPercent, 0, 100);
            onLog?.Invoke($"[restic] Running scheduled {job.PruneDayOfWeek.Value} prune (--max-unused {maxUnused}%)...");

            var pruneRes = await processRunner.RunAsync(
                "restic",
                ["prune", "--max-unused", $"{maxUnused}%"],
                environmentVariables: env,
                onOutputLine: (line, _) => onLog?.Invoke($"[restic] {line}"),
                ct: ct);

            if (pruneRes.ExitCode != 0)
            {
                var err = $"restic prune exited with code {pruneRes.ExitCode}.";
                onLog?.Invoke($"[restic] ERROR {err}");
                return new ResticPhaseResult(false, snapshotId, addedSummary, err);
            }

            pruned = true;
        }

        var summary = $"Snapshot {snapshotId ?? "saved"}"
            + (addedSummary is not null ? $" | {addedSummary}" : string.Empty)
            + (pruned ? " | Pruned" : string.Empty);

        onLog?.Invoke($"[restic] Local phase complete: {summary}");
        return new ResticPhaseResult(true, snapshotId, summary, null);
    }

    private static Dictionary<string, string> BuildResticEnv(string repoPath, string password) => new()
    {
        ["RESTIC_REPOSITORY"] = repoPath,
        ["RESTIC_PASSWORD"] = password,
        ["RESTIC_PASSWORD_COMMAND"] = string.Empty
    };
}