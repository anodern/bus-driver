# AI 交通系统 P3：并行执行器与基准

> 范围：P3（task-5）——E 段（决策）多线程执行、阶段计时、可回退顺序执行、`tools/BusDriver.TrafficBench` 基准矩阵与 2 000 辆 p95≤2 ms 门禁结论。
> P2（顺序模拟）的 API 与实现见 [`ai-traffic-p2-sim.md`](ai-traffic-p2-sim.md)，本文不重复。
> 设计依据：`docs/ai-traffic-system-design.md` §6、`docs/ai-traffic-impl-plan.md` §2.3/§3/§4-6。

## 1. 结论摘要

| 项 | 结果 |
| --- | --- |
| 并行默认 | `workers = min(4, max(1, ProcessorCount-2))`；本机 16 逻辑核 ⇒ **4** |
| 小规模回退 | 车辆数 < `MinVehiclesForParallel`（默认 256）时**在调用线程内联执行**，不进线程池 |
| 并行范围 | 仅 E 段按 `TrafficId` 槽位区间切分；A/B/C/D/F/G 段仍单线程（提交者唯一） |
| 确定性 | workers=1/2/4 的每 tick 状态哈希、事件序列完全一致（Smoke 93–94 项检查内覆盖 ring 与路口两套场景） |
| 稳态分配 | 顺序执行 **0 B/tick**；并行执行仅 BCL `Parallel.For` 调度开销约 1.5–2.0 KB/tick（模拟自身 0） |
| 2 000 辆门禁 | **PASS**：最差场景 p95 = 0.385 ms（顺序）/ 0.370 ms（4 workers），阈值 2.0 ms；详见 §6 |
| 可关性 | `TrafficSimSettings.Workers = 1` 或构造时注入 `SequentialTrafficJobExecutor.Instance` 即完全回到 P2 顺序行为 |

## 2. 执行器抽象（`src/core/traffic/jobs/`）

### 2.1 `ITrafficJobExecutor.cs`

```csharp
public interface ITrafficRangeBody {
    void Execute(int start, int end);         // 处理 [start, end) 的槽位
}

public interface ITrafficJobExecutor {
    int WorkerCount { get; }
    bool IsParallel { get; }
    void Range(int count, ITrafficRangeBody body);
}

public sealed class SequentialTrafficJobExecutor : ITrafficJobExecutor {   // WorkerCount=1, IsParallel=false
    public static readonly SequentialTrafficJobExecutor Instance;
}

public static class TrafficJobExecutors {
    public static int AutoWorkerCount();                                   // min(4, max(1, ProcessorCount-2))
    public static ITrafficJobExecutor Create(int workers, int minVehiclesForParallel);
}
```

约定与理由：

- **body 必须是预分配的 `sealed class`，不是 `struct`**。早期版本是 `where TBody : struct`，每个 tick 传 struct 会装箱（每 tick 一次分配）；现在 `TrafficWorld._decisionBody` 在构造时创建一次，`Range` 只传引用。`Range(count, body)` 内部不分配。
- **区间划分只依赖 `count` 与 `workers`**，不看线程号、不做 work stealing：`chunkSize = clamp(count/(workers*4), 64, 512)`，`chunkCount = ceil(count/chunkSize)`。这样任意 worker 数下每个槽位恰好处理一次、处理顺序与 worker 数无关，是等序（determinism）的前提。
- 分区是"连续区间"而不是 `Parallel.For(count)` 的逐元素分区：决策函数按车辆独立读写自己的槽位列（`Cand*`），没有跨槽写入，因此区间之间无数据竞争。

### 2.2 `ParallelTrafficJobExecutor.cs`

- 构造时一次性建好 `ParallelOptions { MaxDegreeOfParallelism = workers }` 与 `Action<int> _chunkAction = RunChunk`（闭包只建一次，不是每 tick）。
- `Range` 流程：`count < minVehiclesForParallel || workers <= 1` → **内联** `body.Execute(0, count)`；否则写入 `_body/_count/_chunkSize/_chunkCount` 后 `Parallel.For(0, chunkCount, _options, _chunkAction)`，结束后 `_body = null` 防止悬挂引用。
- `LastChunkCount` 暴露诊断信息（测试用它断言分区数）。
- **为什么不用 `Parallel.For(0, count)`**：逐元素分区每元素一次 `Action<int>` 调用，10 000 辆时调度开销约为仿真本身；按块分区把调度次数压到 `4*workers` 量级。
- 不用 Godot `WorkerThreadPool`：`src/core` 引擎无关，且该池的调度策略不可控、会引入不可复现的线程归属。

## 3. 阶段计时（`TrafficStageTimes`）

`TrafficSimSettings.EnableStageTiming`（默认 `false`）开启后，`TrafficWorld.Tick` 在 A–G 各阶段边界取 `Stopwatch.GetTimestamp()`，写入 `TrafficTickOutput.Times` 与 `TrafficWorld.LastStageTimes`：

```csharp
public struct TrafficStageTimes {
    public float Structure, Occupancy, Intents, Arbitration, Decisions, Commit, Recycle, Publish, Total;
}
```

- 关闭时所有字段为 0（`[p3-stage-timing]` 有断言），不付 `Stopwatch` 调用成本。
- 计时值是该阶段**墙钟**耗时（含并行等待），所以 `Decisions` 在并行下会随 worker 数下降，`Commit/Publish` 保持单线程水平。
- 基准程序默认开启计时；`--no-stage-timing` 关闭，用于纯墙钟对照。
- 早期分支（图版本不匹配 / `WorldEpoch` 过期）也写 `Total`，便于诊断"整 tick 被丢弃"。

## 4. `TrafficWorld` 接线

```csharp
// 主 ctor：executor 为空时按 settings.Workers / MinVehiclesForParallel 自动创建
public TrafficWorld(ITrafficGraphSource source, TrafficSimSettings settings, ITrafficJobExecutor? executor = null);
public TrafficWorld(TrafficLaneGraph graph, TrafficSimSettings settings, ITrafficJobExecutor? executor = null);

public int WorkerCount { get; }          // 实际生效的 worker 数
public bool ParallelExecution { get; }   // executor.IsParallel
public ref readonly TrafficStageTimes LastStageTimes { get; }
```

`DecideAll()` 改为 `_executor.Range(_vehicles.Count, _decisionBody)`；`DecideRange(start, end)` 只处理 `[start,end)` 内的槽位，且只写自己的 `Cand*` 列与 `VehicleStore` 中按槽位独占的字段。**F 段提交仍是单线程**：提交顺序依赖 `CandFrontS` 排序与下游 `_limit` 传递，天然串行（设计稿 §6 允许 F 段串行起步）。

新增设置项：

| 设置 | 默认 | 含义 |
| --- | --- | --- |
| `Workers` | `0` | 0/负数 = auto（`min(4,max(1,ProcessorCount-2))`），1 = 强制顺序 |
| `MinVehiclesForParallel` | `256` | 低于该车辆数的 tick 直接内联，不进线程池 |
| `EnableStageTiming` | `false` | 阶段计时开关 |

## 5. 确定性等价

等序机制（与 P2 的确定性设计一致）：

1. 决策阶段每个槽位的数据只由**本 tick 开始前的不可变状态 + 本槽位字段**决定，不读其他槽位的 `Cand*`；
2. 分区只依赖 `count/workers`（见 §2.1），因此每个槽位的处理者无关紧要；
3. 提交阶段单线程、按 `ProcessOrder` + 候选车头降序（同车头按 `Id` 升序）排序，顺序与调度无关；
4. 事件按提交顺序发出；RNG 按 `TrafficId` 派生（`TrafficRng.Seed(worldSeed,id,generation)`），无共享 `Random`、无线程号依赖、无 `Dictionary` 遍历顺序依赖；
5. 哈希 `TrafficWorld.ComputeStateHash()` 覆盖 `Id/Generation/State/FrontLane/FrontS/Speed/CentreS`，用于逐 tick 对比。

Smoke 覆盖（`tools/BusDriver.Smoke/TrafficSimulationTests.P3.cs`）：

- `[p3-equivalence-ring]`：500 辆 ring，workers=1/2/4 三个世界同步跑 600 tick，每 50 tick 比对哈希与事件流（`Kind/Id.Generation/LaneId`），12 个检查点全等；结束 audit 无重叠。
- `[p3-equivalence-junction]`：4 向路口 80 辆、900 tick，workers=1 vs 4 哈希/事件全等，且 `JunctionsHeld<=1`、audit 无重叠。
- 本机实测哈希：ring 500 辆 **`0x2550334306F4A4B9`**（1/2/4 相同）。

## 6. 基准矩阵与门禁结论

命令：

```powershell
dotnet run --project tools/BusDriver.TrafficBench -c Release -- `
  --ticks 600 --warmup 120 --out bench-output/traffic-bench
```

默认矩阵：场景 `ring/queue/junction/chain/churn` × N=100/500/2 000/10 000 × workers=1/2/4，固定 seed `0x5EED1234`，预热 120 tick（JIT/分配器稳态）后采样 600 tick；每 tick 记录墙钟与各阶段耗时，结束后做重叠审计与哈希对比，输出 CSV + JSON。

### 6.1 结果

测量环境：Windows / 16 逻辑核 / .NET 10 Release / `TieredPGO`、无调试器；同一进程内按配置串行跑（避免互相争核），每次配置新建 `TrafficWorld` + 热身 120 tick。单位 ms（每 tick 墙钟），`alloc` 为进程级每 tick 分配。

N=2 000（门禁规模，节选 workers=1 / 4）：

| 场景 | workers | p50 | p95 | p99 | max | 加速比 p95 | alloc B/tick |
| --- | --- | --- | --- | --- | --- | --- | --- |
| ring | 1 | 0.177 | 0.289 | 0.320 | 0.475 | — | 0.0 |
| ring | 4 | 0.144 | 0.230 | 0.268 | 0.356 | 1.26× | 1 996 |
| queue | 1 | 0.159 | 0.270 | 0.300 | 0.465 | — | 0.0 |
| queue | 4 | 0.148 | 0.220 | 0.248 | 0.302 | 1.22× | 1 997 |
| junction | 1 | 0.245 | 0.385 | 0.466 | 0.720 | — | 0.0 |
| junction | 4 | 0.233 | 0.370 | 0.566 | 0.690 | 1.04× | 1 989 |
| chain | 1 | 0.153 | 0.258 | 0.336 | 0.523 | — | 0.0 |
| chain | 4 | 0.149 | 0.222 | 0.270 | 0.465 | 1.16× | 2 050 |
| churn | 1 | 0.041 | 0.137 | 0.164 | 0.200 | — | 0.0 |
| churn | 4 | 0.046 | 0.120 | 0.197 | 0.214 | 1.15× | 2 036 |

N=10 000（压力规模，workers=1 / 4 的 p95）：

| 场景 | w1 p95 | w4 p95 | 加速比 |
| --- | --- | --- | --- |
| ring | 1.301 | 0.940 | 1.38× |
| queue | 1.360 | 1.172 | 1.16× |
| junction | 2.480 | 1.955 | 1.27× |
| chain | 1.220 | 0.959 | 1.27× |
| churn | 0.776 | 0.623 | 1.24× |

N=100 / 500 的完整 15 行配置见 `bench-output/traffic-bench.csv`（含每配置哈希与 `equivalent` 列）；全部 60 个配置的 `hash` 与顺序基线一致、`audit=0`（无车体重叠）。

阶段分布（N=2 000 ring，workers=1 的 p95）：`decisions≈0.09ms`、`commit≈0.06ms`、`occupancy≈0.04ms`，其余阶段（结构/意图/仲裁/发布）合计 <0.1 ms——**tick 成本被固定开销（占用索引 + 安全提交 + 发布）主导，E 段只占约 30%**，这是并行加速比只有 1.0–1.4× 而非接近 4× 的原因。

### 6.2 门禁判定

| 门禁 | 阈值 | 实测 | 结论 |
| --- | --- | --- | --- |
| 2 000 辆顺序 ring/queue/junction/chain/churn p95 | ≤ 2.0 ms | 0.289 / 0.270 / 0.385 / 0.258 / 0.137 ms | **PASS**（最差 0.385 ms，余量 5.2×） |
| 2 000 辆 4 workers p95 | ≤ 2.0 ms | 0.230 / 0.220 / 0.370 / 0.222 / 0.120 ms | **PASS** |
| workers=1/2/4 输出等价 | 哈希 + 事件全等 | 全矩阵 60 配置 `eq`，Smoke 12 检查点全等 | **PASS** |
| 稳态分配（顺序） | 0 B/tick | 0.0 B/tick（全场景、含 10 000 辆与 churn） | **PASS** |
| 稳态分配（并行） | ≤ 16 KB/tick | ~1.5–2.1 KB/tick（全部为 `Parallel.For` 调度状态） | **PASS** |
| 无重叠 | audit violations = 0 | 全配置 0，10 000 辆 junction 也没出现穿线 | **PASS** |

**默认决定**：2 000 辆门禁在本机通过，因此并行执行器保留为默认（`Workers=0` ⇒ auto=4），但 `MinVehiclesForParallel=256` 保证小规模走顺序；`Workers=1` 或注入 `SequentialTrafficJobExecutor.Instance` 可随时整体退回顺序路径。综合"并行收益有限（1.0–1.4×）+ `Parallel.For` 带来的 p99 尾巴"，对 CPU 余量紧张的机器（如低于 8 逻辑核）建议显式设 `Workers=1`。

## 7. 分配（allocation）

- 顺序路径：`[p3-allocation-sequential]` 400 辆 ring，预热 60 tick 后 200 tick 的 `GC.GetAllocatedBytesForCurrentThread()` 差值为 **0 B**（此前为 7 680 B/tick，根因是 `Array.Sort(..., IComparer<int>)` 每次调用为 `Comparison<T>` 分配委托；已用 `TrafficSort` 的零分配 introsort 替换）。
- 并行路径：进程级约 1.5–2.0 KB/tick，全部来自 BCL `Parallel.For` 的调度状态（任务对象/分区状态），模拟自身仍是 0；`[p3-scheduler-alloc-bounded]` 以 16 KB/tick 为上限断言（记录实测值）。
- 基准 CSV 同时记录 `alloc_bytes_per_tick`（进程）与 `thread_alloc_bytes_per_tick`（主线程）。

## 8. 已知限制 / 缺口

1. **并行只在 E 段**：F 段（安全提交）与 G 段（姿态发布）串行；若要进一步加速需把提交拆成"按 lane 分桶 + 下游优先"的两阶段，属后续优化，不在 P3 门禁内。
2. **调度开销下限**：`Parallel.For` 每次派发约 1.5–2 KB 分配与十微秒级延迟，因此 <~500 辆时并行（p95）反而略慢于顺序；`MinVehiclesForParallel=256` 与 bench 数据都支持"小规模走顺序"。
3. **换道争用场景 N/A**：P2/P3 固定单车道（设计稿 §5.5 第二版功能），基准不含换道争用，`bench` 场景注释中已标注 N/A。
4. **基准噪声**：本机同时有其他构建/代理任务运行时 p95/p99 尾巴会明显抬高（实测同一配置 p95 可在 0.2–1.9 ms 间波动）；门禁结论按"同一次完整矩阵运行"给出，并记录 p50/p95/p99/max 供复核。
5. 真实烘焙图（`TrafficGraphBuilder.Build(MbdFile)`）不参与基准：基准只用合成图（`SyntheticGraphs`），保证可复现；真实图的并行/性能验证归 P4。
