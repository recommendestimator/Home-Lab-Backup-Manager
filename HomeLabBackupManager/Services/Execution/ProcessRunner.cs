using System.Diagnostics;
using HomeLabBackupManager.Services.Secrets;

namespace HomeLabBackupManager.Services.Execution;

public record ProcessExecutionResult(int ExitCode, string Stdout, string Stderr, TimeSpan Duration);

public class ProcessRunner
{
    public async Task<ProcessExecutionResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        Action<string, bool>? onOutputLine = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        psi.Environment["PATH"] = PassSecretService.BuildRuntimePath();

        if (environmentVariables is not null)
        {
            foreach (var (key, value) in environmentVariables)
                psi.Environment[key] = value;
        }

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();
        var callbackLock = new Lock();

        async Task PumpAsync(StreamReader reader, List<string> buffer, bool isError)
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                lock (callbackLock)
                {
                    buffer.Add(line);
                    onOutputLine?.Invoke(line, isError);
                }
            }
        }

        try
        {
            var stdoutTask = PumpAsync(process.StandardOutput, stdoutLines, isError: false);
            var stderrTask = PumpAsync(process.StandardError, stderrLines, isError: true);

            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct));
            sw.Stop();

            return new ProcessExecutionResult(
                process.ExitCode,
                string.Join('\n', stdoutLines),
                string.Join('\n', stderrLines),
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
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
            // Process may have already exited
        }
    }
}