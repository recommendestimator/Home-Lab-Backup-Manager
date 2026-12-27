using System.Collections.Concurrent;
using HomeLabBackupManager.Data.Models;

namespace HomeLabBackupManager.Services.Scheduling;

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
    /// Raised whenever any job starts, changes phase, emits telemetry/logs, or finishes.
    /// Argument is the affected BackupJob.Id.
    /// </summary>
    public event Action<int>? OnStateChanged;

    public bool IsJobRunning(int jobId) => _activeByJobId.ContainsKey(jobId);

    public IReadOnlyList<ActiveRunSnapshot> GetAllActiveRuns() =>
        _activeByJobId.Values.Select(ToSnapshot).ToList();

    public ActiveRunSnapshot? GetActiveRun(int jobId) =>
        _activeByJobId.TryGetValue(jobId, out var state) ? ToSnapshot(state) : null;

    public void RegisterRun(int jobId, int runId, string jobName, CancellationTokenSource cts)
    {
        _activeByJobId[jobId] = new ActiveRunState(jobId, runId, jobName, cts);
        Notify(jobId);
    }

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

    public void UpdateTelemetry(int jobId, string telemetry)
    {
        if (!_activeByJobId.TryGetValue(jobId, out var state)) return;
        lock (state.SyncRoot)
        {
            state.LiveTelemetry = telemetry;
        }
        Notify(jobId);
    }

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
            return false;
        }
    }

    public void UnregisterRun(int jobId)
    {
        if (_activeByJobId.TryRemove(jobId, out _))
            Notify(jobId);
    }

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