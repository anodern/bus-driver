namespace BusDriver.Core.traffic.jobs;

/// <summary>
/// A range-parallel loop body. Implementations are preallocated (sealed classes owned by the
/// simulation), so dispatching a stage never allocates; each invocation must only write the slots in
/// [start, end) and may only read immutable pre-tick data or read-only shared tables.
/// </summary>
public interface ITrafficRangeBody {
    void Execute(int start, int end);
}

/// <summary>
/// Deterministic parallel-for abstraction used by the simulation stages. The sequential executor is
/// the reference implementation: a parallel executor must produce bit-identical stage results for
/// the same input, because every body only writes slots it owns and every cross-slot read is of
/// immutable pre-tick data (impl-plan §4.6, design doc §6). The split is always by contiguous slot
/// ranges derived from the vehicle count alone — never from wall clock, thread id or work stealing —
/// so worker count can only affect timing, not results.
/// </summary>
public interface ITrafficJobExecutor {
    /// <summary>Effective worker count (1 for the sequential executor).</summary>
    int WorkerCount { get; }

    bool IsParallel { get; }

    void Range(int count, ITrafficRangeBody body);
}

/// <summary>Single-threaded reference executor; no threads, no locks, no allocation.</summary>
public sealed class SequentialTrafficJobExecutor : ITrafficJobExecutor {
    public static readonly SequentialTrafficJobExecutor Instance = new();

    public int WorkerCount => 1;

    public bool IsParallel => false;

    public void Range(int count, ITrafficRangeBody body) {
        if (count > 0) {
            body.Execute(0, count);
        }
    }
}

/// <summary>Factory that resolves the settings' <c>Workers</c> (0 = auto) into an executor.</summary>
public static class TrafficJobExecutors {
    /// <summary>Auto worker count: min(4, max(1, ProcessorCount - 2)); 16 logical cores -> 4.</summary>
    public static int AutoWorkerCount() =>
        Math.Min(4, Math.Max(1, Environment.ProcessorCount - 2));

    /// <summary>
    /// Resolves <paramref name="workers"/> (0 or negative = auto). Returns the shared sequential
    /// instance when only one worker is available so the caller keeps a zero-allocation path.
    /// </summary>
    public static ITrafficJobExecutor Create(int workers, int minVehiclesForParallel) {
        int effective = workers > 0 ? workers : AutoWorkerCount();
        if (effective <= 1) {
            return SequentialTrafficJobExecutor.Instance;
        }
        return new ParallelTrafficJobExecutor(effective, minVehiclesForParallel);
    }
}
