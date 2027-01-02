using System.Collections.Concurrent;
using HomeLabBackupManager.Data.Models;

namespace HomeLabBackupManager.Services.Scheduling;

/// <summary>
///     Immutable point-in-time view of an active backup run for UI rendering.
/// </summary>
public sealed class ActiveRunSnapshot
{
    public required int JobId { get; init; }
    public required int RunId { get; init; }
    public required string JobName { get; init; }
    public required BackupPhase Phase { get; init; }
    public required DateTime StartedAtUtc { get; init; }
    public string? LiveTelemetry { get; init; }
    public required IReadOnlyList<string> RecentLogs { get; init; }
}

/// <summary>
///     Thread-safe in-memory hub tracking active backup runs, bounded recent logs, cancellation tokens,
///     and change notifications for Blazor subscribers.
/// </summary>
public class RunStateBroadcaster
{
    private const int MaxBufferedLines = 400;

    private sealed class ActiveRunState(int jobId, int runId, string jobName, CancellationTokenSource cts)
    {
        public int JobId { get; } = jobId;
        public int RunId { get; } = runId;
        public string JobName { get; } = jobName;
        public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
        public BackupPhase Phase { get; set; } = BackupPhase.Initializing;
        public string? LiveTelemetry { get; set; }
        public CancellationTokenSource Cts { get; } = cts;
        public Queue<string> LogBuffer { get; } = new();
        public Lock SyncRoot { get; } = new();
    }

    private readonly ConcurrentDictionary<int, ActiveRunState> _activeByJobId = new();

    /// <summary>
    ///     Raised whenever a job registers, changes phase, updates telemetry, appends logs, or finishes.
    /// </summary>
    /// <remarks>The argument is the affected <c>BackupJob.Id</c>; subscriber exceptions are swallowed.</remarks>
    public event Action<int>? OnStateChanged;

    /// <summary>
    ///     Returns whether the specified job currently has an active, registered run.
    /// </summary>
    public bool IsJobRunning(int jobId) => _activeByJobId.ContainsKey(jobId);

    /// <summary>
    ///     Returns point-in-time snapshots for all currently active runs.
    /// </summary>
    public IReadOnlyList<ActiveRunSnapshot> GetAllActiveRuns() =>
        _activeByJobId.Values.Select(ToSnapshot).ToList();

    /// <summary>
    ///     Returns a point-in-time snapshot for a single active job, or <see langword="null"/> if idle.
    /// </summary>
    public ActiveRunSnapshot? GetActiveRun(int jobId) =>
        _activeByJobId.TryGetValue(jobId, out var state) ? ToSnapshot(state) : null;

    /// <summary>
    ///     Registers an active run and notifies subscribers.
    /// </summary>
    public void RegisterRun(int jobId, int runId, string jobName, CancellationTokenSource cts)
    {
        _activeByJobId[jobId] = new ActiveRunState(jobId, runId, jobName, cts);
        Notify(jobId);
    }

    /// <summary>
    ///     Updates the run's current phase and replaces (or clears) its live telemetry string.
    /// </summary>
    public void UpdatePhase(int jobId, BackupPhase phase, string? clearOrSetTelemetry = null)
    {
        if (!_activeByJobId.TryGetValue(jobId, out var state)) return;
        lock (state.SyncRoot)
        {
            state.Phase = phase;
            state.LiveTelemetry = clearOrSetTelemetry;
        }
        Notify(jobId);
    }

    /// <summary>
    ///     Updates the run's live telemetry text without altering its phase.
    /// </summary>
    public void UpdateTelemetry(int jobId, string telemetry)
    {
        if (!_activeByJobId.TryGetValue(jobId, out var state)) return;
        lock (state.SyncRoot)
        {
            state.LiveTelemetry = telemetry;
        }
        Notify(jobId);
    }

    /// <summary>
    ///     Appends a formatted log line to the bounded ring buffer and notifies subscribers.
    /// </summary>
    public void AppendLog(int jobId, string line)
    {
        if (!_activeByJobId.TryGetValue(jobId, out var state)) return;
        lock (state.SyncRoot)
        {
            state.LogBuffer.Enqueue(line);
            while (state.LogBuffer.Count > MaxBufferedLines)
                state.LogBuffer.Dequeue();
        }
        Notify(jobId);
    }

    /// <summary>
    ///     Requests cancellation for an active run's <see cref="CancellationTokenSource"/>.
    /// </summary>
    /// <returns><see langword="false"/> if the job is not active or its token source was already disposed. <see langword="true"/> otherwise.</returns>
    public bool TryCancelRun(int jobId)
    {
        if (!_activeByJobId.TryGetValue(jobId, out var state)) return false;
        try
        {
            state.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // Run completed and disposed its CTS concurrently with the cancel request.
            return false;
        }
    }

    /// <summary>
    ///     Removes a completed or aborted run from the active map and notifies subscribers.
    /// </summary>
    public void UnregisterRun(int jobId)
    {
        if (_activeByJobId.TryRemove(jobId, out _))
            Notify(jobId);
    }

    // Invoked outside SyncRoot so slow/faulty UI subscribers cannot block state writes or crash jobs.
    private void Notify(int jobId)
    {
        try
        {
            OnStateChanged?.Invoke(jobId);
        }
        catch
        {
            // Never let a UI subscriber exception disrupt a background backup
        }
    }

    private static ActiveRunSnapshot ToSnapshot(ActiveRunState state)
    {
        lock (state.SyncRoot)
        {
            return new ActiveRunSnapshot
            {
                JobId = state.JobId,
                RunId = state.RunId,
                JobName = state.JobName,
                Phase = state.Phase,
                StartedAtUtc = state.StartedAtUtc,
                LiveTelemetry = state.LiveTelemetry,
                RecentLogs = [.. state.LogBuffer]
            };
        }
    }
}