using System;
using System.Threading.Tasks;

namespace BusDriver.Core.traffic.jobs;

/// <summary>
/// Range-partitioned parallel executor built on <see cref="Parallel.For(int,int,ParallelOptions,Action{int})"/>.
///
/// Design constraints (impl-plan §4.6 / design doc §6):
/// - Partitioning is a pure function of (count, workers): fixed contiguous chunks, no work stealing,
///   no thread-id ordering, so any worker count produces the same per-slot results.
/// - The chunk delegate and the <see cref="ParallelOptions"/> instance are created once in the
///   constructor and reused; a dispatch only stores three fields and starts the loop.
/// - Below <c>minVehiclesForParallel</c> the body runs inline on the calling thread (the simulation
///   thread) so small scenarios never pay scheduling cost.
/// - The simulation is single-threaded between ticks, so the mutable dispatch fields are never
///   observed concurrently by two dispatches.
/// </summary>
public sealed class ParallelTrafficJobExecutor : ITrafficJobExecutor {
    private const int MinChunkSize = 64;
    private const int MaxChunkSize = 512;

    private readonly ParallelOptions _options;
    private readonly Action<int> _chunkAction;
    private readonly int _minVehiclesForParallel;
    private readonly int _workers;

    // Dispatch state, valid only for the duration of one Range call.
    private ITrafficRangeBody? _body;
    private int _count;
    private int _chunkSize;
    private int _chunkCount;

    public ParallelTrafficJobExecutor(int workers, int minVehiclesForParallel) {
        if (workers < 1) {
            throw new ArgumentOutOfRangeException(nameof(workers));
        }
        _workers = workers;
        _minVehiclesForParallel = Math.Max(0, minVehiclesForParallel);
        _options = new ParallelOptions { MaxDegreeOfParallelism = workers };
        _chunkAction = RunChunk;
    }

    public int WorkerCount => _workers;

    public bool IsParallel => true;

    /// <summary>Number of chunks the last dispatch used (diagnostics / bench reporting).</summary>
    public int LastChunkCount => _chunkCount;

    public void Range(int count, ITrafficRangeBody body) {
        if (body is null) {
            throw new ArgumentNullException(nameof(body));
        }
        if (count <= 0) {
            return;
        }
        if (count < _minVehiclesForParallel || _workers <= 1) {
            body.Execute(0, count);
            return;
        }

        // Target ~4 chunks per worker so a straggler chunk cannot dominate the join, clamped to the
        // 128-512 vehicle task size agreed in impl-plan §4.6.
        int target = count / (_workers * 4);
        int chunkSize = Math.Clamp(target, MinChunkSize, MaxChunkSize);
        _chunkSize = chunkSize;
        _count = count;
        _body = body;
        _chunkCount = (count + chunkSize - 1) / chunkSize;
        try {
            Parallel.For(0, _chunkCount, _options, _chunkAction);
        } finally {
            _body = null;
        }
    }

    private void RunChunk(int index) {
        int start = index * _chunkSize;
        int end = start + _chunkSize;
        if (end > _count) {
            end = _count;
        }
        _body!.Execute(start, end);
    }
}
