using HomeLabBackupManager.Data.Models;

namespace HomeLabBackupManager.Services.Execution;

public record GuardCheckItem(string Kind, string Target, bool Passed, string Message);

public record GuardEvaluationResult(bool AllPassed, List<GuardCheckItem> Items);

public record HookExecutionResult(bool Executed, bool Succeeded, int ExitCode, string Output, TimeSpan Duration);

public class BackupGuardService(ProcessRunner processRunner)
{
    public async Task<GuardEvaluationResult> RunGuardsAsync(
        BackupJob job,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        var items = new List<GuardCheckItem>();

        // 1. Source directory must exist
        if (Directory.Exists(job.SourcePath) || File.Exists(job.SourcePath))
        {
            var msg = $"Source path exists: {job.SourcePath}";
            items.Add(new("Source", job.SourcePath, true, msg));
            onLog?.Invoke($"[guard] OK   {msg}");
        }
        else
        {
            var msg = $"Source path missing: {job.SourcePath}";
            items.Add(new("Source", job.SourcePath, false, msg));
            onLog?.Invoke($"[guard] FAIL {msg}");
        }

        // 2. Mountpoint checks (`mountpoint -q`)
        foreach (var mount in job.GetLines(job.RequiredMountpoints))
        {
            var res = await processRunner.RunAsync("mountpoint", ["-q", mount], ct: ct);
            var passed = res.ExitCode == 0;
            var msg = passed ? $"Mountpoint active: {mount}" : $"Not mounted: {mount}";
            items.Add(new("Mountpoint", mount, passed, msg));
            onLog?.Invoke(passed ? $"[guard] OK   {msg}" : $"[guard] FAIL {msg}");
        }

        // 3. Required marker file checks
        foreach (var file in job.GetLines(job.RequiredFiles))
        {
            var passed = File.Exists(file);
            var msg = passed ? $"Marker file exists: {file}" : $"Marker file missing: {file}";
            items.Add(new("MarkerFile", file, passed, msg));
            onLog?.Invoke(passed ? $"[guard] OK   {msg}" : $"[guard] FAIL {msg}");
        }

        return new GuardEvaluationResult(items.All(i => i.Passed), items);
    }

    public async Task<HookExecutionResult> RunPreBackupHookAsync(
        BackupJob job,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(job.PreBackupHookCommand))
            return new HookExecutionResult(Executed: false, Succeeded: true, ExitCode: 0, Output: string.Empty, Duration: TimeSpan.Zero);

        onLog?.Invoke("[hook] Running pre-backup hook...");

        var lines = new List<string>();
        var result = await processRunner.RunAsync(
            "/usr/bin/env",
            ["bash", "-euo", "pipefail", "-c", job.PreBackupHookCommand],
            onOutputLine: (line, _) =>
            {
                lines.Add(line);
                onLog?.Invoke($"[hook] {line}");
            },
            ct: ct);

        var succeeded = result.ExitCode == 0;
        onLog?.Invoke(succeeded
            ? $"[hook] Pre-backup hook succeeded ({result.Duration.TotalSeconds:F1}s)."
            : $"[hook] Pre-backup hook failed with exit code {result.ExitCode} ({result.Duration.TotalSeconds:F1}s).");

        return new HookExecutionResult(
            Executed: true,
            Succeeded: succeeded,
            ExitCode: result.ExitCode,
            Output: string.Join('\n', lines),
            Duration: result.Duration);
    }
}