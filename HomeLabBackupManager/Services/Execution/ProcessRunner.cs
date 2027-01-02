using System.Diagnostics;
using HomeLabBackupManager.Services.Secrets;

namespace HomeLabBackupManager.Services.Execution;

/// <summary>
///     Captures the outcome, captured streams, and elapsed duration of an executed external process.
/// </summary>
public record ProcessExecutionResult(int ExitCode, string Stdout, string Stderr, TimeSpan Duration);

/// <summary>
///     Executes external CLI processes asynchronously without shell invocation, streaming output lines
///     and terminating the process tree on cancellation.
/// </summary>
public class ProcessRunner
{
    /// <summary>
    /// Runs a process with the specified arguments and environment overrides, returning its combined output once exited.
    /// </summary>
    /// <param name="fileName">Executable name or path to launch (resolved using the runner's runtime <c>PATH</c>).</param>
    /// <param name="arguments">Individual CLI arguments passed without shell escaping.</param>
    /// <param name="workingDirectory">Optional working directory; defaults to the host process directory if omitted.</param>
    /// <param name="environmentVariables">Optional environment overrides applied after the default <c>PATH</c>.</param>
    /// <param name="onOutputLine">Optional callback invoked per line; the boolean argument is <see langword="true"/> for <c>stderr</c>.</param>
    /// <param name="ct">Cancellation token that aborts waiting and kills the spawned process tree.</param>
    /// <returns>The exit code, captured <c>stdout</c>/<c>stderr</c>, and elapsed duration; non-zero exit codes do not throw.</returns>
    /// <example>
    ///     <code>
    ///         var res = await runner.RunAsync("restic", ["snapshots"], ct: ct);
    ///     </code>
    /// </example>
    public async Task<ProcessExecutionResult> RunAsync
    (
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        Action<string, bool>? onOutputLine = null,
        CancellationToken ct = default
    )
    {
        Stopwatch sw = Stopwatch.StartNew();

        // ArgumentList avoids shell quoting/injection bugs; caller ENV overrides apply after PATH so service hosts find CLI tools.
        ProcessStartInfo psi = new()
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
            foreach ((string key, string value) in environmentVariables)
                psi.Environment[key] = value;
        }

        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using Process process = new() { StartInfo = psi };
        process.Start();

        List<string> stdoutLines = [];
        List<string> stderrLines = [];
        Lock callbackLock = new();

        async Task PumpAsync(StreamReader reader, List<string> buffer, bool isError)
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                // Serializing prevents interleaved callbacks, but a slow listener back-pressures both pipes.
                lock (callbackLock)
                {
                    buffer.Add(line);
                    onOutputLine?.Invoke(line, isError);
                }
            }
        }

        try
        {
            // Drain stdout and stderr concurrently to avoid pipe-buffer deadlocks; no built-in timeout here (caller/CTS owns deadlines).
            Task stdoutTask = PumpAsync(process.StandardOutput, stdoutLines, isError: false);
            Task stderrTask = PumpAsync(process.StandardError, stderrLines, isError: true);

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

    /// <summary>
    ///     Best-effort termination of a running process and any spawned descendants.
    /// </summary>
    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may have already exited.
        }
    }
}