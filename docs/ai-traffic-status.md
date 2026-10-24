# AI 交通系统：状态板

最后更新：2026-10-24（Lead）。
总体方案：`docs/ai-traffic-system-design.md`；勘误/契约：`docs/ai-traffic-impl-plan.md`（冲突以它为准）。

## 阶段状态

| 阶段 | 状态 | 负责人/任务 | 门禁证据 |
|---|---|---|---|
| 方案验证 + 勘误 | ✅ 完成 | Lead | `docs/ai-traffic-impl-plan.md` §1（事实 + M1–M9） |
| P0.0 引擎门禁（4.8/Jolt custom_integrator 时序） | ✅ 可行 | `p0-collision` / task-2 | `docs/ai-traffic-p0-collision.md` §2（6 run 数值表） |
| P0 碰撞接管原型 | ✅ 完成（44/44） | `p0-collision` / task-2 | `TrafficCollisionTest PASS` exit 0；Lead 独立复跑通过 |
| P1 车道图 | 🔄 M1–M3 完成（真实图 5779 lanes；Lead 复跑 audit + 61 checks PASS），M4 可视化/M5 文档收尾 | `lane-graph` / task-1 | `--traffic-graph-audit PASS`、`--traffic-graph-tests PASS`（61 checks） |
| P2 顺序模拟 | ✅ 完成（94/94 checks） | `sim-core` / task-4 | `--traffic-sim-tests PASS` exit 0；Lead 复跑 67/67→94/94 |
| P3 并行 + 基准 | ✅ 完成（N=2000 p95 最差 0.385 ms，余量 5.2×） | `sim-core` / task-5 | `TrafficBench PASS`；60 配置哈希与顺序全等；顺序 0 B/tick |
| P4 前置：区块桥接 | ✅ 完成（37 checks） | `scene-bridge` / task-3A | `TrafficChunkBridgeTest PASS` exit 0；MapStreamTest PASS；Lead 复跑 |
| P4 前置：资产库 | ✅ 完成（19 款） | `scene-bridge` / task-3B | `TrafficAssetTest PASS` exit 0；`artifacts/traffic-assets-preview.png` |
| P4 物理桥接 | 🔄 进行中 | `p0-collision` / task-7 | `TrafficPhysicsBridgeTest`（待出） |
| P4 渲染/场景集成 | ⏳ 排队（等 P1 完成后启动） | `scene-bridge` / task-6 | `TrafficIntegrationTest` + 既有回归（待出） |

## 已验证的既定事实

- 4.8/Jolt：接触在双方 `_IntegrateForces` 入口可见且冲量已施加，同帧 `_IntegrateForces` 先于 `_PhysicsProcess`；`custom_integrator=true` 不吞碰撞响应但屏蔽默认重力（锁存时置 `false` 恢复）。
- 接管唯一合法路线：IF 见接触即刻锁存并停写；`_PhysicsProcess` 写目标 + `body_entered` 锁存会损失首冲量 15%（实测 −18.07 vs 理论 −21.33 m/s）。
- 基站/基线（Lead 复跑通过）：两处 build 0 错；`VehicleDynamicsTest` 8/8；`VehicleSystemsTest` 40 项；`MapDriveTest` + `BUSDRIVER_MAP_STREAM_TEST=1` PASS。
- 交通资产实际 19 款（不是 25；`police1` 只有贴图无 `!desc.sii`），全部解析成功。
- 玩家 mask 已加 Traffic 层（`src/vehicle/physics/VehicleController.cs:173-176`，M6）：改后 Lead 复跑 8/8 动力学 + 40 项系统回归均 PASS；AI 壳 layer=Traffic(16)、mask=Road|Terrain|Traffic|Vehicle。

## 提交记录

| commit | 内容 |
|---|---|
| `3811e8e` | docs(traffic): 验证并修正设计稿（design 副本 + impl-plan + 本状态板） |
| `85a3bba` | feat(traffic): P0 碰撞接管原型（`src/traffic/dev/P0/` + `TrafficCollisionTest` + P0 报告） |
| `31ccb9f` | feat(traffic): P4 前置（区块物理保留 `WorldChunkManager.Traffic.cs` + 19 款 AI 车资产库 + `Traffic=16` 物理层） |
| `830ac71` | feat(traffic): P1 全图车道图（`src/core/traffic/graph/` 9 文件 + 审计/测试工具 + 可视化场景 + p1 文档） |
| `764491a` | feat(traffic): P2/P3 顺序/并行模拟核心（`simulation/` + `jobs/` + 94 项模拟测试 + p2/p3 文档） |

未提交的业务改动（路线停站/存档/高分，34 文件）始终留在工作区。

## 每阶段必跑的既有回归（不得回归）

```powershell
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj -c Release
& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn      # 8/8 PASS
& 'D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn       # 40 项 PASS
# MapDriveTest 无头自检：BUSDRIVER_MAP_STREAM_TEST=1
```

## 决策日志

- 2026-10-24：采纳设计稿架构；修正 9 项（impl-plan §1.2）。
- 2026-10-24：P0.0 判定"可行"，**不降级**；生产桥接按 impl-plan §4.4 的 IF-锁存路线。
- 2026-10-24：车道图/模拟/桥接三线并行；写域互斥；P2 输入契约为 `src/core/traffic/simulation/ITrafficGraphSource.cs`，P1 负责提供 `TrafficGraphSource` 适配器。
- 2026-10-24：场景脚本退出一律用 `GetTree().Quit(code)`，不用 `Environment.Exit`（headless 下会被 CLR assert 变成 127）。
- 2026-10-24：提交策略——每阶段只 add 交通路径；开工前 34 个未提交的业务改动（路线停站/存档/高分）不混入交通提交。
- 2026-10-24：P2 不做换道（设计稿 §5.5 明确换道属第二版）；P3 基准中"换道争用"场景标 N/A，不为它造数据。
- 2026-10-24：P3 并行默认开启（auto=min(4, Proc-2)），但保留 `Workers=1` 一键回退与 `<256` 辆内联；顺序路径为默认回退与基准基线。
- 2026-10-24：`bench-output/` 加入 .gitignore（基准产物为生成物，不入库）；`artifacts/` 同理。
- 2026-10-24：P4 拆两线并行——task-7 物理桥接（p0-collision，P0 专家）与 task-6 导演/渲染/场景集成（scene-bridge）；物理 API 契约先出文档再并行开发。
