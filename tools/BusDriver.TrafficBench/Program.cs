using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BusDriver.Core.traffic.simulation;

namespace BusDriver.TrafficBench;

/// <summary>
/// Headless P3 benchmark: runs the engine-free traffic core over synthetic lane graphs, warms up the
/// JIT/allocator, then samples per-tick wall clock and per-stage timings for the
/// N x workers matrix. Reports p50/p95/p99/max, GC allocation per tick, overlap audit, state hash and
/// worker-count equivalence, and writes CSV + JSON.
///
/// Usage:
///   dotnet run --project tools/BusDriver.TrafficBench -c Release -- [options]
///     --scenario ring,queue,junction,chain,churn   workloads (default: all five)
///     --vehicles 100,500,2000,10000                population sizes (default: this matrix)
///     --workers 1,2,4                              executor worker counts (default this matrix)
///     --ticks 600                                  sampled ticks per configuration
///     --warmup 120                                 warmup ticks (not sampled)
///     --seed 1592939060                            world seed (default TrafficSimSettings.Seed)
///     --out path                                   output base path (writes .csv and .json)
///     --no-stage-timing                            disable per-stage sampling (wall clock only)
/// </summary>
internal static class Program {
    private const float Dt = 1f / 30f;

    private static int Main(string[] args) {
        // P4 director population policy: moving-window population bench (own option set; see DirectorPolicyOptions).
        if (args.Length > 0 && (args[0] == "--directorpolicy" || args[0] == "--director-policy")) {
            return DirectorPolicyBench.Run(args[1..]);
        }
        // P4 gate: real baked map soak/benchmark (own option set; see RealMapBenchOptions).
        if (args.Length > 0 && (args[0] == "--realmabench" || args[0] == "--real-map-bench")) {
            return RealMapBench.Run(args[1..]);
        }

        BenchOptions options;
        try {
            options = BenchOptions.Parse(args);
        } catch (ArgumentException ex) {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        if (options.Help) {
            Console.WriteLine(BenchOptions.Usage);
            return 0;
        }

        Console.WriteLine("BusDriver.TrafficBench — engine-free AI traffic core (P3)");
        Console.WriteLine($"machine: {Environment.ProcessorCount} logical cores, {Environment.OSVersion}, sim={IntPtr.Size * 8}-bit, release build");
        Console.WriteLine($"workers default: auto = min(4, max(1, ProcessorCount-2)) = {BusDriver.Core.traffic.jobs.TrafficJobExecutors.AutoWorkerCount()}");
        Console.WriteLine($"scenarios=[{string.Join(",", options.Scenarios)}] vehicles=[{string.Join(",", options.Vehicles)}] workers=[{string.Join(",", options.Workers)}]");
        Console.WriteLine($"ticks={options.Ticks} warmup={options.WarmupTicks} seed=0x{options.Seed:X8} dt={Dt:F5}s stageTiming={options.StageTiming}");
        Console.WriteLine();

        var rows = new List<BenchRow>();
        bool failed = false;
        foreach (string scenario in options.Scenarios) {
            foreach (int vehicles in options.Vehicles) {
                BenchScenario workload = BenchScenario.Create(scenario, vehicles);
                Console.WriteLine($"[{scenario}] {workload.Note} (N={vehicles})");
                ulong referenceHash = 0;
                int referenceWorkers = options.Workers.Length > 0 ? options.Workers[0] : 1;
                foreach (int workers in options.Workers) {
                    BenchRow row = RunOnce(workload, options, vehicles, workers);
                    row.EquivalentToReference = workers == referenceWorkers || row.Hash == referenceHash;
                    if (workers == referenceWorkers) {
                        referenceHash = row.Hash;
                    } else if (!row.EquivalentToReference) {
                        failed = true;
                    }
                    if (row.AuditViolations != 0) {
                        failed = true;
                    }
                    rows.Add(row);
                    Console.WriteLine(FormatRow(row));
                }
                Console.WriteLine();
            }
        }

        PrintMatrix(rows);
        PrintGateConclusion(rows);

        if (!string.IsNullOrEmpty(options.Out)) {
            string basePath = options.Out!;
            WriteCsv(basePath, rows);
            WriteJson(basePath, rows, options);
            Console.WriteLine($"wrote {basePath}.csv and {basePath}.json");
        }

        if (failed) {
            Console.Error.WriteLine("TrafficBench: FAIL (worker-count divergence or body overlap)");
            return 1;
        }
        Console.WriteLine("TrafficBench PASS");
        return 0;
    }

    // ------------------------------------------------------------------ one configuration

    private static BenchRow RunOnce(BenchScenario workload, BenchOptions options, int vehicles, int workers) {
        var settings = new TrafficSimSettings {
            Seed = options.Seed,
            MaxVehicles = workload.Capacity,
            Workers = workers,
            MinVehiclesForParallel = 256,
            EnableStageTiming = options.StageTiming,
        };
        var world = new TrafficWorld(workload.Graph, settings);
        workload.Populate(world, vehicles);

        var input = TrafficTickInput.Create();
        int tick = 0;

        // Warmup: JIT + allocator steady state; maintenance churn stays in lockstep with sampling so
        // the worker counts see exactly the same input sequence.
        for (int i = 0; i < options.WarmupTicks; i++) {
            Step(world, workload, ref input, vehicles, ref tick);
        }

        int sampleCount = Math.Max(1, options.Ticks);
        var wall = new double[sampleCount];
        var totalStage = new double[sampleCount];
        var structure = new double[sampleCount];
        var occupancy = new double[sampleCount];
        var intents = new double[sampleCount];
        var arbitration = new double[sampleCount];
        var decisions = new double[sampleCount];
        var commit = new double[sampleCount];
        var recycle = new double[sampleCount];
        var publish = new double[sampleCount];

        GC.Collect();
        GC.WaitForPendingFinalizers();
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < sampleCount; i++) {
            workload.Maintain?.Invoke(world, vehicles, tick);
            long start = Stopwatch.GetTimestamp();
            Step(world, workload, ref input, vehicles, ref tick);
            long end = Stopwatch.GetTimestamp();
            wall[i] = ToMs(end - start);
            TrafficStageTimes times = world.LastStageTimes;
            totalStage[i] = times.Total;
            structure[i] = times.Structure;
            occupancy[i] = times.Occupancy;
            intents[i] = times.Intents;
            arbitration[i] = times.Arbitration;
            decisions[i] = times.Decisions;
            commit[i] = times.Commit;
            recycle[i] = times.Recycle;
            publish[i] = times.Publish;
        }

        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        long threadAllocAfter = GC.GetAllocatedBytesForCurrentThread();

        int violations = world.AuditOverlaps(out float minGap);
        var row = new BenchRow {
            Scenario = workload.Name,
            Note = workload.Note,
            Vehicles = vehicles,
            Workers = world.WorkerCount,
            Parallel = world.ParallelExecution,
            Ticks = sampleCount,
            Warmup = options.WarmupTicks,
            Seed = options.Seed,
            ActiveVehicles = world.ActiveVehicleCount,
            Entities = world.VehicleCount,
            Hash = world.ComputeStateHash(),
            AuditViolations = violations,
            MinGap = float.IsFinite(minGap) ? minGap : 0f,
            AllocBytesPerTick = (allocAfter - allocBefore) / (double)sampleCount,
            ThreadAllocBytesPerTick = (threadAllocAfter - threadAllocBefore) / (double)sampleCount,
            Wall = Summarize(wall),
            TotalStage = Summarize(totalStage),
            Structure = Summarize(structure),
            Occupancy = Summarize(occupancy),
            Intents = Summarize(intents),
            Arbitration = Summarize(arbitration),
            Decisions = Summarize(decisions),
            Commit = Summarize(commit),
            Recycle = Summarize(recycle),
            Publish = Summarize(publish),
        };
        return row;
    }

    private static void Step(TrafficWorld world, BenchScenario workload, ref TrafficTickInput input, int vehicles, ref int tick) {
        tick++;
        input.TickId = tick;
        input.GraphVersion = world.GraphVersion;
        input.WorldEpoch = 0;
        world.Tick(input, Dt);
    }

    // ------------------------------------------------------------------ statistics

    private static double ToMs(long timestampDelta) => timestampDelta * (1000.0 / Stopwatch.Frequency);

    private static TimingSummary Summarize(double[] values) => TimingSummary.From(values);

    private sealed class TimingSummary {
        public double P50;
        public double P95;
        public double P99;
        public double Max;
        public double Mean;

        public static TimingSummary From(double[] values) {
            if (values.Length == 0) {
                return new TimingSummary();
            }
            var sorted = (double[])values.Clone();
            Array.Sort(sorted);
            return new TimingSummary {
                P50 = Percentile(sorted, 0.50),
                P95 = Percentile(sorted, 0.95),
                P99 = Percentile(sorted, 0.99),
                Max = sorted[^1],
                Mean = MeanOf(values),
            };
        }

        private static double Percentile(double[] sorted, double p) {
            double rank = p * (sorted.Length - 1);
            int lower = (int)Math.Floor(rank);
            int upper = Math.Min(sorted.Length - 1, lower + 1);
            double frac = rank - lower;
            return sorted[lower] + (sorted[upper] - sorted[lower]) * frac;
        }

        private static double MeanOf(double[] values) {
            double sum = 0;
            for (int i = 0; i < values.Length; i++) {
                sum += values[i];
            }
            return sum / values.Length;
        }
    }

    // ------------------------------------------------------------------ reporting

    private static string FormatRow(BenchRow r) => string.Create(CultureInfo.InvariantCulture,
        $"  N={r.Vehicles,5} workers={r.Workers} {(r.Parallel ? "par" : "seq")}  " +
        $"p50={r.Wall.P50,7:F3}ms p95={r.Wall.P95,7:F3}ms p99={r.Wall.P99,7:F3}ms max={r.Wall.Max,7:F3}ms  " +
        $"dec(p95)={r.Decisions.P95,6:F3} commit(p95)={r.Commit.P95,6:F3} occ(p95)={r.Occupancy.P95,6:F3}  " +
        $"alloc={r.AllocBytesPerTick,7:F1}B/tick  hash={r.Hash:X16} {(r.EquivalentToReference ? "eq" : "DIVERGED")}  audit={r.AuditViolations}");

    /// <summary>Speedup table for the wall-clock p95 (and p50) of the first scenario block.</summary>
    private static void PrintMatrix(List<BenchRow> rows) {
        Console.WriteLine("== wall-clock summary (ms/tick) ==");
        Console.WriteLine("  scenario  N      workers p50      p95      p99      max      speedup(p95) alloc B/tick");
        foreach (BenchRow row in rows) {
            double sequentialP95 = FindSequential(rows, row)?.Wall.P95 ?? double.NaN;
            string speedup = double.IsNaN(sequentialP95) || row.Wall.P95 <= 0 ? "   -  " : $"{sequentialP95 / row.Wall.P95,6:F2}x";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {row.Scenario,-8} {row.Vehicles,5} {row.Workers,7} {row.Wall.P50,8:F3} {row.Wall.P95,8:F3} {row.Wall.P99,8:F3} {row.Wall.Max,8:F3} {speedup,12} {row.AllocBytesPerTick,10:F1}"));
        }
        Console.WriteLine();
    }

    private static BenchRow? FindSequential(List<BenchRow> rows, BenchRow row) {
        foreach (BenchRow candidate in rows) {
            if (candidate != row && candidate.Scenario == row.Scenario && candidate.Vehicles == row.Vehicles && !candidate.Parallel) {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>impl-plan §3 P3 gate: 2,000 vehicles, core tick p95 &lt;= 2 ms on this machine.</summary>
    private static void PrintGateConclusion(List<BenchRow> rows) {
        Console.WriteLine("== P3 gate: 2,000 vehicles, core tick p95 <= 2.0 ms ==");
        bool any = false;
        foreach (BenchRow row in rows) {
            if (row.Vehicles != 2000 || row.Parallel) {
                continue;
            }
            any = true;
            string verdict = row.Wall.P95 <= 2.0 ? "PASS" : "MISS";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  seq  {row.Scenario,-8} p95={row.Wall.P95,7:F3}ms p99={row.Wall.P99,7:F3}ms -> {verdict}"));
        }
        foreach (BenchRow row in rows) {
            if (row.Vehicles != 2000 || !row.Parallel || row.Workers != 4) {
                continue;
            }
            string verdict = row.Wall.P95 <= 2.0 ? "PASS" : "MISS";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  par4 {row.Scenario,-8} p95={row.Wall.P95,7:F3}ms p99={row.Wall.P99,7:F3}ms -> {verdict}"));
        }
        if (!any) {
            Console.WriteLine("  (no N=2000 sequential row sampled)");
        }
        Console.WriteLine();
    }

    // ------------------------------------------------------------------ persistence

    private static void WriteCsv(string basePath, List<BenchRow> rows) {
        EnsureOutputDirectory(basePath);
        var sb = new StringBuilder(rows.Count * 320);
        sb.AppendLine("scenario,vehicles,workers,parallel,ticks,warmup,seed,active,entities," +
                      "wall_p50_ms,wall_p95_ms,wall_p99_ms,wall_max_ms," +
                      "stage_structure_p95,stage_occupancy_p95,stage_intents_p95,stage_arbitration_p95," +
                      "stage_decisions_p95,stage_commit_p95,stage_recycle_p95,stage_publish_p95,stage_total_p95," +
                      "alloc_bytes_per_tick,thread_alloc_bytes_per_tick,audit_violations,min_gap_m,hash,equivalent");
        foreach (BenchRow r in rows) {
            sb.Append(r.Scenario).Append(',')
              .Append(r.Vehicles).Append(',')
              .Append(r.Workers).Append(',')
              .Append(r.Parallel ? 1 : 0).Append(',')
              .Append(r.Ticks).Append(',')
              .Append(r.Warmup).Append(',')
              .Append(r.Seed).Append(',')
              .Append(r.ActiveVehicles).Append(',')
              .Append(r.Entities).Append(',')
              .Append(F(r.Wall.P50)).Append(',')
              .Append(F(r.Wall.P95)).Append(',')
              .Append(F(r.Wall.P99)).Append(',')
              .Append(F(r.Wall.Max)).Append(',')
              .Append(F(r.Structure.P95)).Append(',')
              .Append(F(r.Occupancy.P95)).Append(',')
              .Append(F(r.Intents.P95)).Append(',')
              .Append(F(r.Arbitration.P95)).Append(',')
              .Append(F(r.Decisions.P95)).Append(',')
              .Append(F(r.Commit.P95)).Append(',')
              .Append(F(r.Recycle.P95)).Append(',')
              .Append(F(r.Publish.P95)).Append(',')
              .Append(F(r.TotalStage.P95)).Append(',')
              .Append(F(r.AllocBytesPerTick)).Append(',')
              .Append(F(r.ThreadAllocBytesPerTick)).Append(',')
              .Append(r.AuditViolations).Append(',')
              .Append(F(r.MinGap)).Append(',')
              .Append('"').Append(r.Hash.ToString("X16")).Append("\",")
              .Append(r.EquivalentToReference ? 1 : 0)
              .AppendLine();
        }
        File.WriteAllText(basePath + ".csv", sb.ToString());    }

    private static string F(double value) => value.ToString("F4", CultureInfo.InvariantCulture);

    private static void EnsureOutputDirectory(string basePath) {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(basePath));
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }
    }

    private static void WriteJson(string basePath, List<BenchRow> rows, BenchOptions options) {
        EnsureOutputDirectory(basePath);
        var document = new {
            generatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            machine = new {
                logicalCores = Environment.ProcessorCount,
                os = Environment.OSVersion.ToString(),
                framework = Environment.Version.ToString(),
            },
            config = new {
                ticks = options.Ticks,
                warmup = options.WarmupTicks,
                seed = options.Seed,
                dt = Dt,
                stageTiming = options.StageTiming,
                vehicles = options.Vehicles,
                workers = options.Workers,
                scenarios = options.Scenarios,
            },
            rows = rows.Select(r => new {
                scenario = r.Scenario,
                note = r.Note,
                vehicles = r.Vehicles,
                workers = r.Workers,
                parallel = r.Parallel,
                ticks = r.Ticks,
                seed = r.Seed,
                active = r.ActiveVehicles,
                entities = r.Entities,
                hash = r.Hash.ToString("X16"),
                equivalent = r.EquivalentToReference,
                auditViolations = r.AuditViolations,
                minGap = r.MinGap,
                allocBytesPerTick = r.AllocBytesPerTick,
                threadAllocBytesPerTick = r.ThreadAllocBytesPerTick,
                wall = Summary(r.Wall),
                stages = new {
                    structure = Summary(r.Structure),
                    occupancy = Summary(r.Occupancy),
                    intents = Summary(r.Intents),
                    arbitration = Summary(r.Arbitration),
                    decisions = Summary(r.Decisions),
                    commit = Summary(r.Commit),
                    recycle = Summary(r.Recycle),
                    publish = Summary(r.Publish),
                    total = Summary(r.TotalStage),
                },
            }).ToArray(),
        };
        string json = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(basePath + ".json", json);
    }

    private static object Summary(TimingSummary s) => new {
        p50 = s.P50,
        p95 = s.P95,
        p99 = s.P99,
        max = s.Max,
        mean = s.Mean,
    };

    // ------------------------------------------------------------------ row model

    private sealed class BenchRow {
        public string Scenario = "";
        public string Note = "";
        public int Vehicles;
        public int Workers;
        public bool Parallel;
        public int Ticks;
        public int Warmup;
        public int Seed;
        public int ActiveVehicles;
        public int Entities;
        public ulong Hash;
        public bool EquivalentToReference;
        public int AuditViolations;
        public float MinGap;
        public double AllocBytesPerTick;
        public double ThreadAllocBytesPerTick;
        public TimingSummary Wall = new();
        public TimingSummary TotalStage = new();
        public TimingSummary Structure = new();
        public TimingSummary Occupancy = new();
        public TimingSummary Intents = new();
        public TimingSummary Arbitration = new();
        public TimingSummary Decisions = new();
        public TimingSummary Commit = new();
        public TimingSummary Recycle = new();
        public TimingSummary Publish = new();
    }
}

/// <summary>Command-line options; the defaults are the P3 matrix from task-5.</summary>
internal sealed class BenchOptions {
    public const string Usage = """
        BusDriver.TrafficBench — engine-free AI traffic core benchmark (P3)

        dotnet run --project tools/BusDriver.TrafficBench -c Release -- [options]

          --scenario ring,queue,junction,chain,churn  workloads (default: all five)
          --vehicles 100,500,2000,10000               population sizes (default: this matrix)
          --workers 1,2,4                             executor worker counts (default: 1,2,4)
          --ticks 600                                 sampled ticks per configuration
          --warmup 120                                warmup ticks per configuration
          --seed 1592939060                           world seed (default TrafficSimSettings.Seed)
          --out path                                  output base path (.csv/.json); default bench-output/traffic-bench
          --no-stage-timing                           disable per-stage sampling (wall clock only)
          --help                                      show this text
        """;

    public string[] Scenarios = { "ring", "queue", "junction", "chain", "churn" };

    public int[] Vehicles = { 100, 500, 2000, 10000 };

    public int[] Workers = { 1, 2, 4 };

    public int Ticks = 600;

    public int WarmupTicks = 120;

    public int Seed = 0x5EED_1234;

    public bool StageTiming = true;

    public string? Out = "bench-output/traffic-bench";

    public bool Help;

    public static BenchOptions Parse(string[] args) {
        var options = new BenchOptions();
        for (int i = 0; i < args.Length; i++) {
            string arg = args[i];
            switch (arg) {
                case "--help":
                case "-h":
                    options.Help = true;
                    break;
                case "--scenario":
                    options.Scenarios = SplitList(Next(args, ref i, arg));
                    break;
                case "--vehicles":
                    options.Vehicles = ParseInts(Next(args, ref i, arg), arg);
                    break;
                case "--workers":
                    options.Workers = ParseInts(Next(args, ref i, arg), arg);
                    break;
                case "--ticks":
                    options.Ticks = ParseInt(Next(args, ref i, arg), arg, min: 1);
                    break;
                case "--warmup":
                    options.WarmupTicks = ParseInt(Next(args, ref i, arg), arg, min: 0);
                    break;
                case "--seed":
                    options.Seed = ParseInt(Next(args, ref i, arg), arg, min: int.MinValue);
                    break;
                case "--out":
                    options.Out = Next(args, ref i, arg);
                    break;
                case "--no-stage-timing":
                    options.StageTiming = false;
                    break;
                default:
                    throw new ArgumentException($"unknown argument '{arg}' (try --help)");
            }
        }
        if (options.Vehicles.Length == 0 || options.Workers.Length == 0 || options.Scenarios.Length == 0) {
            throw new ArgumentException("--vehicles/--workers/--scenario must not be empty");
        }
        foreach (int workers in options.Workers) {
            if (workers < 1) {
                throw new ArgumentException("--workers values must be >= 1");
            }
        }
        return options;
    }

    private static string Next(string[] args, ref int index, string name) {
        if (index + 1 >= args.Length) {
            throw new ArgumentException($"missing value for {name}");
        }
        return args[++index];
    }

    private static string[] SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int[] ParseInts(string value, string name) {
        string[] parts = SplitList(value);
        var result = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++) {
            result[i] = ParseInt(parts[i], name, int.MinValue);
        }
        return result;
    }

    private static int ParseInt(string value, string name, int min) {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
            throw new ArgumentException($"invalid integer '{value}' for {name}");
        }
        if (parsed < min) {
            throw new ArgumentException($"{name} must be >= {min}");
        }
        return parsed;
    }
}
