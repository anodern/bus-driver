# 地形/道路 Parity 回归说明

配合 [parity-checklist.md](parity-checklist.md) M1-10 / M1-11 / M1-20 / M1-21。

## 无头 smoke

```powershell
dotnet run --project tools/BusDriver.Smoke
dotnet run --project tools/BusDriver.Smoke -- --terrain-tests
dotnet run --project tools/BusDriver.Smoke -- --terrain-audit
```

- `TerrainRowLayoutTests` / `TerrainTransitionTests`：行宽、Prefab 节点轮转映射、短路段过渡、后向过渡（高度 smoothstep + 横向线性）、前向 Prefab 过渡与完整截面插值
- `MbdTerrainResearch`：`bus1.mbd` 道路标志分布
- `TerrainLoadingAuditProbe`（`--terrain-audit`）：`tangent` 与曲线长度一致性、段数公式（含 terrain-only 的 4/12/16 m）、terrain-only 数据分布、Prefab 邻居数量与剖面跳变
- `TerrainBoundaryValidator`：逐行检查相邻道路（含 Prefab 邻居）共有剖面行的连续性（当前 `bus1.mbd` 为 856 组），同时报告但不强拉道路宽度/人行道/terrain-only 造成的基点差异；不同 `terrQuad` 的额外行保持各段自身拓扑
- `JunctionHeightValidator`：统计路口原始剖面差异；生成器会在 PDD 边界两端对齐，不作为失败数

## 编辑器场景

| 场景 | 检查项 |
|------|--------|
| `scenes/dev/MapDriveTest.tscn` | 长直路远景路肩密度、车辆不坠落 |
| `scenes/dev/WorldLoadTest.tscn` | 复杂路口无裂缝、高度跳变 |

固定机位截图可设置以下环境变量后运行 `WorldLoadTest.tscn`：

```powershell
$env:BUS_DRIVER_DEBUG_CAMERA_POS='x,y,z'
$env:BUS_DRIVER_DEBUG_CAMERA_TARGET='x,y,z'
$env:BUS_DRIVER_DEBUG_CAPTURE='D:\temp\terrain.png'
```

## 原版地图用例对照（Phase 1.5，2026-11-11 追加）

本文上面的 `--terrain-tests` / `--terrain-audit` / 编辑器截图只证明**内部一致性**（我们的数据解释自洽），不能证明与原版生成一致。原版对等验收按 [original-map-parity-plan.md](original-map-parity-plan.md) 执行：

- 地形用例 T1–T5：横断面行（`terrQuad`/`step[]`/`height[]`/`terrCoef`）、噪声表（256×256、倍率 1.5/0.85/0、起始行/列 0 规则）、road→road 后向过渡（16/8/4 列、smoothstep/线性）、road→Prefab 前向过渡（`(nodeIndex+k) mod nodeCount` 槽位）、Prefab 条带（行方向 slerp、`terrQuad=0` 收拢、与道路基点重合）。
- 每个用例由原版编辑器导出最小 `.mbd` + 同机位俯视/透视截图，Godot 同图生成后 dump 逐站/逐行几何 JSON，按方案 §6 容差判定；原版资产放 `recon/parity/cases/<id>/`（不入库）。
- 本页 `TerrainBoundaryValidator`（bus1 856 组）/`JunctionHeightValidator` 继续作为提交级快速回归；只有 Phase 1.5 用例 PASS 才能在 parity-checklist M1-10/11/20/21 填原版对照证据。

## 对照项

| 编号 | 实现关联 |
|------|----------|
| M1-10 | 相邻段剖面连续（列 0 = 后向邻段剖面）；道路—道路保留原始基点覆盖关系；Prefab 端点由道路侧前向剖面过渡对齐，不移动基点 |
| M1-11 | `TerrainRowLayout` + `TerrainTransitionResolver` |
| M1-20 | `PrefabMeshBuilder` PDD 程序化路面 |
| M1-21 | PDD→MBD 轮转节点映射 + 顺时针边拓扑 + Prefab 自有行数 + 路口条带首尾端点道路 profile 对齐（含 `terrQuad=0` 收拢） |

正式勾选需在「证据」列填写对比日期与原版录像/截图；自 2026-11-11 起，M1-10/11/20/21 的原版对等证据统一走 [original-map-parity-plan.md](original-map-parity-plan.md) 的用例（证据填用例 ID + 日期），实现自检不得单独作为勾选依据。
