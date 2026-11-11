using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.traffic.recovery;

/// <summary>机动段的行进方向：前进挡或倒挡。</summary>
public enum RecoveryGear : byte {
    Forward = 0,
    Reverse = 1,
}

/// <summary>
/// 二维车辆位姿（地面平面）。<see cref="Heading"/> 采用本仓库车道图的约定：
/// 车头方向 = <c>(sin h, 0, cos h)</c>，即 Godot 绕 +Y 的偏航角（正 = 左转），单位弧度。
/// </summary>
public struct RecoveryPose {
    public Vec3 Position;
    public float Heading;

    public RecoveryPose(Vec3 position, float heading) {
        Position = position;
        Heading = heading;
    }

    public Vec3 Forward => new(MathF.Sin(Heading), 0f, MathF.Cos(Heading));
}

/// <summary>一段定曲率机动：以固定前轮转角前进/倒车固定距离（自行车模型的圆弧）。</summary>
public struct RecoveryPrimitive {
    public RecoveryGear Gear;
    /// <summary>前轮转角（弧度，正 = 左转；0 = 直行）。</summary>
    public float SteerRadians;
    /// <summary>行驶距离（米，恒为正；方向由 <see cref="Gear"/> 决定）。</summary>
    public float DistanceMeters;
}

/// <summary>
/// 事故车"回到车道"的运动学机动轨迹：若干前进/倒车圆弧段 + 预采样的位姿序列。
///
/// <para>由 <see cref="TrafficRecoveryPlanner"/> 生成、TrafficDirector 逐 tick 执行（运动学壳按
/// <see cref="SampleAt"/> 取位姿下发命令）。不含高度：执行方在每个采样点用地面射线探测贴合路面。</para>
/// </summary>
public sealed class RecoveryTrajectory {
    public RecoveryPrimitive[] Primitives { get; internal set; } = Array.Empty<RecoveryPrimitive>();
    public int Count { get; internal set; }
    /// <summary>所有段的行驶距离之和（米）。</summary>
    public float TotalDistance { get; internal set; }

    /// <summary>采样步长（米）。</summary>
    public float SampleStep { get; internal set; } = 0.25f;
    public int SampleCount { get; internal set; }
    public Vec3[] SamplePositions { get; internal set; } = Array.Empty<Vec3>();
    public Vec3[] SampleForwards { get; internal set; } = Array.Empty<Vec3>();
    public RecoveryGear[] SampleGears { get; internal set; } = Array.Empty<RecoveryGear>();

    public bool IsEmpty => Count <= 0 || TotalDistance <= 0f;

    /// <summary>
    /// 按轨迹弧长取位姿（线性插值采样点）。<paramref name="distance"/> 会被夹取到 [0, TotalDistance]；
    /// <paramref name="gear"/> 返回该位置所在段的行进方向（执行方据此决定速度符号）。
    /// </summary>
    public void SampleAt(float distance, out Vec3 position, out Vec3 forward, out RecoveryGear gear) {
        if (SampleCount <= 0) {
            position = default;
            forward = new Vec3(0f, 0f, 1f);
            gear = RecoveryGear.Forward;
            return;
        }
        float d = Math.Clamp(distance, 0f, MathF.Max(0f, TotalDistance));
        int i0 = (int)(d / MathF.Max(1e-4f, SampleStep));
        if (i0 < 0) {
            i0 = 0;
        }
        if (i0 >= SampleCount - 1) {
            position = SamplePositions[SampleCount - 1];
            forward = SampleForwards[SampleCount - 1];
            gear = SampleGears[SampleCount - 1];
            return;
        }
        int i1 = i0 + 1;
        float t = Math.Clamp((d - i0 * SampleStep) / MathF.Max(1e-4f, SampleStep), 0f, 1f);
        Vec3 a = SamplePositions[i0];
        Vec3 b = SamplePositions[i1];
        position = new Vec3(a.x + (b.x - a.x) * t, 0f, a.z + (b.z - a.z) * t);
        Vec3 fa = SampleForwards[i0];
        Vec3 fb = SampleForwards[i1];
        float fx = fa.x + (fb.x - fa.x) * t;
        float fz = fa.z + (fb.z - fa.z) * t;
        float lengthSq = fx * fx + fz * fz;
        forward = lengthSq > 1e-8f
            ? new Vec3(fx / MathF.Sqrt(lengthSq), 0f, fz / MathF.Sqrt(lengthSq))
            : fa;
        gear = SampleGears[i0];
    }
}

/// <summary>混合 A* 规划参数（默认值按公交/长途客车尺寸整定）。</summary>
public sealed class RecoveryPlannerOptions {
    /// <summary>单段步长（米）：越大越快、越粗糙；1.25 m × 48 段可覆盖约 60 m。</summary>
    public float StepMeters = 1.25f;
    /// <summary>最多展开的段数（A* 深度上限）。</summary>
    public int MaxSteps = 48;
    /// <summary>最多展开节点数（性能上限；真实场景一次规划应在毫秒级）。</summary>
    public int MaxExpandedNodes = 4000;
    /// <summary>离散化网格边长（米，只用于 closed 判重，不影响连续位姿）。</summary>
    public float CellMeters = 0.9f;
    /// <summary>朝向分箱数（只用于 closed 判重）。</summary>
    public int HeadingBins = 72;
    /// <summary>到达判定的位置容差（米）。</summary>
    public float GoalPositionTolerance = 0.45f;
    /// <summary>到达判定的朝向容差（弧度）。</summary>
    public float GoalHeadingToleranceRadians = 0.20f;
    /// <summary>倒车每米代价倍率（&gt;1 表示偏好前进）。</summary>
    public float ReverseCostFactor = 1.35f;
    /// <summary>换挡（前进↔倒车）附加代价（米）。</summary>
    public float GearSwitchCostMeters = 2.5f;
    /// <summary>打方向附加代价（每米 × 该系数）。</summary>
    public float SteerCostFactor = 0.10f;
    /// <summary>轨迹预采样步长（米）。</summary>
    public float SampleStepMeters = 0.25f;
    /// <summary>轮距下限（米，防止数据缺失时 tan 爆炸）。</summary>
    public float MinimumWheelbaseMeters = 2.0f;
}

/// <summary>
/// 事故车回车道机动规划器（纯核心、无引擎依赖）。
///
/// <para><b>为什么不是"直接开回车道"</b>：AI 车被撞后可能横在路肩、车头朝向错误、被推到车道外侧
/// 甚至贴墙。只做"朝向车道点前进"的闭环控制会卡在需要多次换挡的场景；这里用混合 A* 在
/// (x, z, heading, gear) 上搜索定曲率前进/倒车圆弧，天然支持三点掉头/倒车入位，
/// 输出可直接执行的运动学轨迹。</para>
///
/// <para><b>代价与判重</b>：段代价 = 距离 ×（倒车倍率）+ 打方向附加 + 换挡附加；closed 集合按
/// (网格单元, 朝向分箱, 挡位) 判重，连续位姿不量化，所以同一格内不同细位姿只会保留更优的一条。
/// 启发函数 = 平面距离 + 0.8 × 朝向差，属于加权 A*（不追求严格最优，只求实用与确定性）。</para>
///
/// <para><b>不做的事</b>：不检查障碍物（调用方在执行前后用物理形状查询逐段验收），不处理高度
/// （调用方按地面射线贴地），不申请/占用车道（完成后由核侧 RejoinRequest 交还模拟）。</para>
/// </summary>
public static class TrafficRecoveryPlanner {
    /// <summary>默认前轮最大转角（≈35.5°，公交/客车常见值）。</summary>
    public const float DefaultMaxSteerRadians = 0.62f;

    private const float Epsilon = 1e-4f;
    private const float IntegrationChunkMeters = 0.25f;

    /// <summary>用默认参数规划一条从 <paramref name="start"/> 到 <paramref name="goal"/> 的机动轨迹。</summary>
    public static bool TryPlan(in RecoveryPose start, in RecoveryPose goal, float wheelbase,
                               float maxSteerRadians, out RecoveryTrajectory trajectory) =>
        TryPlan(start, goal, wheelbase, maxSteerRadians, null, out trajectory);

    public static bool TryPlan(in RecoveryPose start, in RecoveryPose goal, float wheelbase,
                               float maxSteerRadians, RecoveryPlannerOptions? options,
                               out RecoveryTrajectory trajectory) {
        options ??= new RecoveryPlannerOptions();
        float step = MathF.Max(0.4f, options.StepMeters);
        float wheelbaseSafe = MathF.Max(MathF.Max(1.0f, options.MinimumWheelbaseMeters), wheelbase);
        float maxSteer = Math.Clamp(maxSteerRadians, 0.15f, 1.2f);
        float tanMax = MathF.Tan(maxSteer);

        // 已经在容差内（含朝向）：空轨迹即成功，调用方直接 rejoin。
        if (TryAccept(start.Position.x, start.Position.z, start.Heading, goal, options)) {
            trajectory = BuildSinglePoint(start, options);
            return true;
        }

        int capacity = Math.Max(16, options.MaxExpandedNodes);
        var nodeX = new float[capacity];
        var nodeZ = new float[capacity];
        var nodeH = new float[capacity];
        var nodeCost = new float[capacity];
        var nodeParent = new int[capacity];
        var nodeGear = new RecoveryGear[capacity];
        var nodeSteer = new float[capacity];
        var nodeDepth = new byte[capacity];

        var bestCost = new Dictionary<long, float>(capacity);
        var openHeap = new int[capacity];
        var openF = new float[capacity];
        int openCount = 0;

        int nodeCount = 1;
        nodeX[0] = start.Position.x;
        nodeZ[0] = start.Position.z;
        nodeH[0] = NormalizeAngle(start.Heading);
        nodeCost[0] = 0f;
        nodeParent[0] = -1;
        nodeGear[0] = RecoveryGear.Forward;
        nodeSteer[0] = 0f;
        nodeDepth[0] = 0;
        Push(0, Heuristic(nodeX[0], nodeZ[0], nodeH[0], goal), openHeap, openF, ref openCount);

        int bestGoalNode = -1;
        float bestGoalCost = float.PositiveInfinity;
        int expanded = 0;

        while (openCount > 0) {
            int current = Pop(openHeap, openF, ref openCount);
            if (nodeCost[current] >= bestGoalCost) {
                continue;
            }
            if (expanded >= options.MaxExpandedNodes) {
                break;
            }
            if (nodeDepth[current] >= options.MaxSteps) {
                continue;
            }
            expanded++;

            for (int gearIndex = 0; gearIndex < 2; gearIndex++) {
                RecoveryGear gear = gearIndex == 0 ? RecoveryGear.Forward : RecoveryGear.Reverse;
                float sign = gear == RecoveryGear.Forward ? 1f : -1f;
                for (int steerIndex = 0; steerIndex < 3; steerIndex++) {
                    float steerRadians = steerIndex switch {
                        0 => -maxSteer,
                        1 => 0f,
                        _ => maxSteer,
                    };
                    float tanSteer = steerIndex switch {
                        0 => -tanMax,
                        1 => 0f,
                        _ => tanMax,
                    };
                    float x = nodeX[current];
                    float z = nodeZ[current];
                    float h = nodeH[current];
                    IntegrateArc(ref x, ref z, ref h, sign * step, tanSteer, wheelbaseSafe);

                    float cost = nodeCost[current] + PrimitiveCost(step, gear, steerRadians, nodeGear[current], options);
                    if (cost >= bestGoalCost) {
                        continue;
                    }
                    if (TryAccept(x, z, h, goal, options)) {
                        bestGoalCost = cost;
                        bestGoalNode = AddNode(nodeX, nodeZ, nodeH, nodeCost, nodeParent, nodeGear, nodeSteer,
                            nodeDepth, ref nodeCount, capacity, x, z, h, cost, current, gear, steerRadians,
                            nodeDepth[current] + 1);
                        continue;
                    }

                    long key = CellKey(x, z, h, gear, options);
                    if (bestCost.TryGetValue(key, out float existing) && existing <= cost) {
                        continue;
                    }
                    bestCost[key] = cost;
                    int child = AddNode(nodeX, nodeZ, nodeH, nodeCost, nodeParent, nodeGear, nodeSteer, nodeDepth,
                        ref nodeCount, capacity, x, z, h, cost, current, gear, steerRadians, nodeDepth[current] + 1);
                    if (child < 0) {
                        continue;
                    }
                    Push(child, cost + Heuristic(x, z, h, goal), openHeap, openF, ref openCount);
                }
            }
        }

        if (bestGoalNode < 0) {
            trajectory = new RecoveryTrajectory();
            return false;
        }
        trajectory = Reconstruct(bestGoalNode, nodeX, nodeZ, nodeH, nodeParent, nodeGear, nodeSteer,
            start, step, options, wheelbaseSafe, tanMax);
        return true;
    }

    private static bool TryAccept(float x, float z, float h, in RecoveryPose goal, RecoveryPlannerOptions options) {
        float dx = goal.Position.x - x;
        float dz = goal.Position.z - z;
        if (dx * dx + dz * dz > options.GoalPositionTolerance * options.GoalPositionTolerance) {
            return false;
        }
        return MathF.Abs(AngleDelta(goal.Heading, h)) <= options.GoalHeadingToleranceRadians;
    }

    private static float PrimitiveCost(float distance, RecoveryGear gear, float steerRadians,
                                       RecoveryGear previousGear, RecoveryPlannerOptions options) {
        float cost = distance * (gear == RecoveryGear.Reverse ? options.ReverseCostFactor : 1f);
        if (steerRadians != 0f) {
            cost += options.SteerCostFactor * distance;
        }
        if (previousGear != gear) {
            cost += options.GearSwitchCostMeters;
        }
        return cost;
    }

    private static float Heuristic(float x, float z, float h, in RecoveryPose goal) {
        float dx = goal.Position.x - x;
        float dz = goal.Position.z - z;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        return distance + 0.8f * MathF.Abs(AngleDelta(goal.Heading, h));
    }

    private static void IntegrateArc(ref float x, ref float z, ref float heading, float signedDistance,
                                     float tanSteer, float wheelbase) {
        float remaining = MathF.Abs(signedDistance);
        float dir = signedDistance >= 0f ? 1f : -1f;
        while (remaining > Epsilon) {
            float chunk = MathF.Min(IntegrationChunkMeters, remaining);
            float dTheta = dir * chunk * tanSteer / wheelbase;
            float headingMid = heading + 0.5f * dTheta;
            x += MathF.Sin(headingMid) * dir * chunk;
            z += MathF.Cos(headingMid) * dir * chunk;
            heading += dTheta;
            remaining -= chunk;
        }
    }

    private static int AddNode(float[] nodeX, float[] nodeZ, float[] nodeH, float[] nodeCost, int[] nodeParent,
                               RecoveryGear[] nodeGear, float[] nodeSteer, byte[] nodeDepth, ref int nodeCount,
                               int capacity, float x, float z, float h, float cost, int parent,
                               RecoveryGear gear, float steer, int depth) {
        if (nodeCount >= capacity) {
            return -1;
        }
        int index = nodeCount++;
        nodeX[index] = x;
        nodeZ[index] = z;
        nodeH[index] = h;
        nodeCost[index] = cost;
        nodeParent[index] = parent;
        nodeGear[index] = gear;
        nodeSteer[index] = steer;
        nodeDepth[index] = (byte)Math.Min(255, depth);
        return index;
    }

    private static long CellKey(float x, float z, float heading, RecoveryGear gear, RecoveryPlannerOptions options) {
        float cell = MathF.Max(0.2f, options.CellMeters);
        long cx = (long)MathF.Floor(x / cell);
        long cz = (long)MathF.Floor(z / cell);
        int bins = Math.Max(8, options.HeadingBins);
        long hb = (long)MathF.Floor(NormalizeAngle(heading) / (2f * MathF.PI) * bins);
        if (hb < 0) {
            hb += bins;
        }
        hb %= bins;
        // 打包成一个 long：网格坐标各 20 bit（±52 km @ 1 m 内足够），朝向 9 bit，挡位 1 bit。
        return (cx & 0xFFFFF) | ((cz & 0xFFFFF) << 20) | ((hb & 0x1FF) << 40) | ((long)gear << 49);
    }

    private static void Push(int node, float f, int[] heap, float[] fScore, ref int count) {
        if (count >= heap.Length) {
            return;
        }
        int i = count++;
        heap[i] = node;
        fScore[i] = f;
        while (i > 0) {
            int parent = (i - 1) >> 1;
            if (fScore[parent] <= fScore[i]) {
                break;
            }
            (heap[parent], heap[i]) = (heap[i], heap[parent]);
            (fScore[parent], fScore[i]) = (fScore[i], fScore[parent]);
            i = parent;
        }
    }

    private static int Pop(int[] heap, float[] fScore, ref int count) {
        int result = heap[0];
        count--;
        if (count > 0) {
            heap[0] = heap[count];
            fScore[0] = fScore[count];
            int i = 0;
            while (true) {
                int left = (i << 1) + 1;
                if (left >= count) {
                    break;
                }
                int right = left + 1;
                int smallest = right < count && fScore[right] < fScore[left] ? right : left;
                if (fScore[i] <= fScore[smallest]) {
                    break;
                }
                (heap[i], heap[smallest]) = (heap[smallest], heap[i]);
                (fScore[i], fScore[smallest]) = (fScore[smallest], fScore[i]);
                i = smallest;
            }
        }
        return result;
    }

    private static RecoveryTrajectory Reconstruct(int goalNode, float[] nodeX, float[] nodeZ, float[] nodeH,
                                                  int[] nodeParent, RecoveryGear[] nodeGear, float[] nodeSteer,
                                                  in RecoveryPose start, float step, RecoveryPlannerOptions options,
                                                  float wheelbase, float tanMax) {
        var chain = new List<int>(32);
        for (int node = goalNode; node >= 0; node = nodeParent[node]) {
            chain.Add(node);
        }
        chain.Reverse();

        // 合并连续同挡位同转角的段，减少下发的段数与换挡抖动；同时记录每段的终点节点。
        var merged = new List<RecoveryPrimitive>(chain.Count);
        var mergedEndNode = new List<int>(chain.Count);
        for (int i = 1; i < chain.Count; i++) {
            int node = chain[i];
            var primitive = new RecoveryPrimitive {
                Gear = nodeGear[node],
                SteerRadians = nodeSteer[node],
                DistanceMeters = step,
            };
            if (merged.Count > 0) {
                RecoveryPrimitive last = merged[^1];
                if (last.Gear == primitive.Gear
                    && MathF.Abs(last.SteerRadians - primitive.SteerRadians) < 1e-5f) {
                    last.DistanceMeters += primitive.DistanceMeters;
                    merged[^1] = last;
                    mergedEndNode[^1] = node;
                    continue;
                }
            }
            merged.Add(primitive);
            mergedEndNode.Add(node);
        }

        float total = 0f;
        for (int i = 0; i < merged.Count; i++) {
            total += merged[i].DistanceMeters;
        }

        float sampleStep = MathF.Max(0.05f, options.SampleStepMeters);
        int capacity = (int)(total / sampleStep) + 8 + merged.Count;
        var positions = new Vec3[capacity];
        var forwards = new Vec3[capacity];
        var gears = new RecoveryGear[capacity];
        int sampleCount = 0;
        float x = start.Position.x;
        float z = start.Position.z;
        float h = NormalizeAngle(start.Heading);
        positions[sampleCount] = new Vec3(x, 0f, z);
        forwards[sampleCount] = new Vec3(MathF.Sin(h), 0f, MathF.Cos(h));
        gears[sampleCount] = merged.Count > 0 ? merged[0].Gear : RecoveryGear.Forward;
        sampleCount++;

        for (int i = 0; i < merged.Count; i++) {
            RecoveryPrimitive primitive = merged[i];
            int endNode = mergedEndNode[i];
            int chunks = Math.Max(1, (int)MathF.Ceiling(primitive.DistanceMeters / sampleStep));
            float chunkDistance = primitive.DistanceMeters / chunks;
            float tanSteer = primitive.SteerRadians == 0f
                ? 0f
                : Math.Clamp(MathF.Tan(primitive.SteerRadians), -tanMax, tanMax);
            float signedChunk = primitive.Gear == RecoveryGear.Forward ? chunkDistance : -chunkDistance;
            for (int k = 0; k < chunks; k++) {
                IntegrateArc(ref x, ref z, ref h, signedChunk, tanSteer, wheelbase);
                if (sampleCount < capacity) {
                    positions[sampleCount] = new Vec3(x, 0f, z);
                    forwards[sampleCount] = new Vec3(MathF.Sin(h), 0f, MathF.Cos(h));
                    gears[sampleCount] = primitive.Gear;
                    sampleCount++;
                }
            }
            // 浮点累计误差收敛到规划节点（端点精确），避免最后 rejoin 位姿偏差。
            x = nodeX[endNode];
            z = nodeZ[endNode];
            h = nodeH[endNode];
            positions[sampleCount - 1] = new Vec3(x, 0f, z);
            forwards[sampleCount - 1] = new Vec3(MathF.Sin(h), 0f, MathF.Cos(h));
        }

        return new RecoveryTrajectory {
            Primitives = merged.ToArray(),
            Count = merged.Count,
            TotalDistance = total,
            SampleStep = sampleStep,
            SampleCount = sampleCount,
            SamplePositions = Shrink(positions, sampleCount),
            SampleForwards = Shrink(forwards, sampleCount),
            SampleGears = Shrink(gears, sampleCount),
        };
    }

    private static T[] Shrink<T>(T[] source, int count) {
        if (count == source.Length) {
            return source;
        }
        var result = new T[count];
        Array.Copy(source, result, count);
        return result;
    }

    private static RecoveryTrajectory BuildSinglePoint(in RecoveryPose start, RecoveryPlannerOptions options) {
        return new RecoveryTrajectory {
            Primitives = Array.Empty<RecoveryPrimitive>(),
            Count = 0,
            TotalDistance = 0f,
            SampleStep = options.SampleStepMeters,
            SampleCount = 1,
            SamplePositions = new[] { start.Position },
            SampleForwards = new[] { start.Forward },
            SampleGears = new[] { RecoveryGear.Forward },
        };
    }

    /// <summary>把角度归一化到 (-π, π]。</summary>
    public static float NormalizeAngle(float radians) {
        float twoPi = 2f * MathF.PI;
        float result = radians - twoPi * MathF.Floor((radians + MathF.PI) / twoPi);
        if (result <= -MathF.PI) {
            result += twoPi;
        }
        return result;
    }

    /// <summary>两角之差（-π..π）。</summary>
    public static float AngleDelta(float a, float b) => NormalizeAngle(a - b);
}
