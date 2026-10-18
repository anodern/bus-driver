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

## 对照项

| 编号 | 实现关联 |
|------|----------|
| M1-10 | 相邻段剖面连续（列 0 = 后向邻段剖面）；道路—道路保留原始基点覆盖关系；Prefab 端点由道路侧前向剖面过渡对齐，不移动基点 |
| M1-11 | `TerrainRowLayout` + `TerrainTransitionResolver` |
| M1-20 | `PrefabMeshBuilder` PDD 程序化路面 |
| M1-21 | PDD→MBD 轮转节点映射 + 顺时针边拓扑 + Prefab 自有行数 + 路口条带首尾端点道路 profile 对齐（含 `terrQuad=0` 收拢） |

正式勾选需在「证据」列填写对比日期与原版录像/截图。
