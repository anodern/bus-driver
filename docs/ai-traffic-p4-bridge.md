# AI 交通 P4 前置：区块桥接 + 车辆资产库

状态：M1/M2 完成并通过无头回归（2026-10-24）。本文是 P4（场景集成：区块桥接 / 物理保留 / 渲染池 / 车灯 / 事故支撑）
的前置交付物说明，也是 task-6「P4 生产桥接」的接手指南。

结论摘要：

- `WorldChunkManager` 现在有区块就绪通知、物理保留引用计数、碰撞就绪查询（3 处最小钩子，不改既有流式/滞回语义）。
- `TrafficAssetLibrary` 可从 VFS 枚举并解析全部 **19 款** AI 交通车（`base/vehicle/ai/*/!desc.sii`），给出模型路径、
  网格 AABB、PMC 碰撞壳、质量/惯量（项目默认，SII 里没有）、速度与速度等级、轮模型与轮半径、轮位（保守默认）。
- 设计文档里写的「25 款车」与实际数据不符：`base/vehicle/ai/` 有 20 个目录，其中 `police1` 只有贴图没有描述文件，
  实际可用 **19 款**。本表与资产库以 19 为准。
- 无头回归：`TrafficChunkBridgeTest` 37 项断言全过（exit 0），`TrafficAssetTest` 19/19 款车断言全过（exit 0），
  `BUSDRIVER_MAP_STREAM_TEST=1` 的 `MapDriveTest` 仍然 PASS（exit 0）。

---

## 1. M1 区块就绪 / 物理保留桥接

文件：`src/world/WorldChunkManager.Traffic.cs`（partial class，324 行）。
设计动机见 `docs/ai-traffic-system-design.md` §7.3、§8.1：AI 车不由 `WorldChunk` 持有，被撞出相机流式范围后区块会按
512/768 m 滞回卸载，车会掉进虚空；所以需要「AI 侧声明一段区域正在使用 → 该区域的区块即使远离相机也保持加载」。

### 1.1 公开契约

| 成员 | 语义 |
|---|---|
| `event Action<WorldChunk>? ChunkReady` | 区块完成 spawn（`MarkLoaded` + 计入 active）后触发，节点已挂在 map root 下。 |
| `event Action<WorldChunk>? ChunkBeforeUnload` | 区块即将释放子节点前触发（**节点仍存活**，可现场读 transform/回收）。保留（retained）区块不会触发。 |
| `bool IsCollisionReady(Aabb bounds)` | bounds 覆盖到的所有**已建元数据区块**都已 loaded 时返回 true；`_mbd`/`_mapRoot` 未就绪时 false。bounds 完全落在地图区块之外时真空为 true（见 1.4 注意）。 |
| `PhysicsRegionLease AcquirePhysicsRegion(string owner, Aabb bounds)` | 申请物理保留区：对 bounds 覆盖的每个区块 +1 引用。owner 用于泄漏诊断。 |
| `IReadOnlyList<(string Owner, Aabb Bounds, int Chunks)> GetPhysicsRegionLeases()` | 当前所有存活租约快照（诊断/日志）。 |
| `string DescribePhysicsRegions()` | 一行摘要：`leases=N retainedChunks=M epoch=E [owner:Nch, ...]`。 |
| `void ResetTrafficStreaming()` | 清空所有租约与保留计数、epoch+1、旧租约立即失效（Dispose 变 no-op）。用于传送/重载前的硬重置。 |
| `bool IsChunkRetainedAt(Vector3 worldPosition)` | 该位置所在区块当前是否被保留。 |
| `ChunkReadyCount` / `ChunkBeforeUnloadCount` / `ChunkBridgeErrorCount` | 事件计数与订阅者异常计数（订阅者抛异常不会打断流式加载，异常计数 + `GD.PushError`）。 |
| `RetainedChunkCount` / `PhysicsRegionLeaseCount` / `PhysicsStreamEpoch` | 保留区块数、存活租约数、当前流式 epoch。 |

`PhysicsRegionLease`（嵌套 `sealed class : IDisposable`）：

- `Owner` / `Bounds` / `ChunkCount` / `IsActive`；
- `Dispose()` 幂等：活跃时对每个区块 -1 引用，引用归零后允许正常滞回卸载；重复 Dispose、或租约因
  `ResetTrafficStreaming()` 失效后再 Dispose 都是 no-op（不会误减别人的引用）。
- 单个区域上限 `MaxChunksPerPhysicsRegion = 256`，越界抛 `ArgumentException`（防止一个超大 AABB 意外钉住全图）。

### 1.2 保留语义

1. 租约存活 → 覆盖的区块被记入 `_trafficRetained` 引用计数。
2. `UpdateStreaming` 构建 desired 集合后调用 `AddRetainedChunksTo(desired)`，把**已被保留的区块补进 desired**：
   所以保留区即使远在流的加载半径外也会被加载；否则保留一个未加载区块没有意义。
3. `UnloadChunk` 入口先查 `IsChunkRetained(coord)`：保留中的区块直接 return，**不触发** `ChunkBeforeUnload`，
   也不释放子节点。
4. 最后一个引用释放后，区块回到普通滞回行为：只有 `ChunkDistance > UnloadRadius` 时才会在下一帧被卸载，
   与未保留时完全一致（回归场景专门断言了这一点）。

引用计数是「按区块」的，多个租约重叠的区块共享计数；`RetainedChunkCount` 是**去重后的区块数**，不是租约数。

### 1.3 主文件的 3 处最小钩子

`src/world/WorldChunkManager.cs`（只加调用，不改既有逻辑）：

| 行 | 位置 | 内容 |
|---|---|---|
| 214 | `UpdateStreaming`，desired 构建完之后、加载循环之前 | `AddRetainedChunksTo(desired);` |
| 333 | `LoadChunkAsync` 末尾，`LoadedChunkCount = _activeChunks.Count;` 之后 | `NotifyChunkReady(chunk);` |
| 342 / 347 | `UnloadChunk` 开头，`_chunks.TryGetValue` 守卫之后 | `if (IsChunkRetained(coord)) return;` + `NotifyChunkBeforeUnload(chunk);` |

### 1.4 语义边界与注意

- **`IsCollisionReady` 只回答「这段 bounds 需要的地图内容是否都已加载」**。它无法区分「地图在这里本来就是空的」
  和「地图在这里还没加载」——完全落在地图区块集合之外的 bounds 会返回 true。生产代码在传送/跨图场景应先用
  `HasChunkAt()`/`IsPositionLoaded()` 判定所在区域是否属于已建地图，再问碰撞就绪。
- AABB→区块换算用 `FloorToInt(min/ChunkSize)..FloorToInt(max/ChunkSize)`（含端点）：**恰好贴边会算上远端区块**，
  偏保守（宁可多等一帧，不会少加载）。
- 本桥接不知道 AI 实体在哪，也不做任何车辆生成/回收；`ChunkReady`/`ChunkBeforeUnload` 只是让 traffic 层能挂钩。
- 与既有多区块 mover 引用计数（`_sharedOrigins`）的区别：那是「一个 origin 被哪些区块共享」，本桥接是
  「一段世界区域被外部租约钉住」；两者独立，互不修改。mover 的航线归属策略不适用于 AI 的位置所有权。

### 1.5 回归场景与结果

`scenes/dev/TrafficChunkBridgeTest.tscn`（`src/traffic/dev/Chunk/TrafficChunkBridgeTestScene.cs`）：

- 自建 `MapRoot` + `Camera3D` + `WorldChunkManager`（关掉自动流式与全部 spawn，测试手动调 `UpdateStreaming`），
  只加载元数据；断言不依赖渲染。
- 覆盖：`ChunkReady` 计数与事件一致；锚点区块碰撞就绪；远处区块未租约前不加载；租约后**相机不动**也会加载；
  相机移走 4 km 后保留区不卸载、旧锚点正常卸载并收到 `ChunkBeforeUnload`；两个租约重叠只算 1 个保留区块；
  释放一个引用仍保留、重复 Dispose 无副作用、最后一个释放后恢复卸载；`ResetTrafficStreaming` 清计数、epoch+1、
  旧租约失效，之后再回到锚点则正常按滞回加载/卸载；订阅者异常计数为 0。
- 结果（`--headless --fixed-fps 60`）：

```
TrafficChunkBridgeTest: checks=37 failures=0
TrafficChunkBridgeTest PASS
exit 0
```

关键数值：地图 chunks=485 origins=7615（多区块 origin 15）；锚点 A=(-1,-1)，远端 B=(-9,-29) 距原点 7454.8 m；
租约覆盖 1 区块，`retainedChunks=1 leases=1`；两租约重叠仍 `retainedChunks=1`；`ResetTrafficStreaming` 后 epoch 0→1；
`ChunkBeforeUnload` 通知数 5 == 管理器计数；订阅者异常 0。

既有回归 `BUSDRIVER_MAP_STREAM_TEST=1` + `scenes/dev/MapDriveTest.tscn`：spawn `chunks=9/485 origins=75/7615`，
传送 (0,0,0)→(1280,0,0) 后 `chunks=12/485 origins=129/7615`、旧区块卸载，`MapStreamTest PASS`，exit 0。
说明 3 处钩子没有改变正常滞回行为。

---

## 2. M2 AI 交通车辆资产库

文件：`src/traffic/TrafficAssetLibrary.cs`（618 行）、`src/core/fs/units/TrafficModelUnit.cs`。

### 2.1 数据来源与解析链

```
GamePaths.Vfs.EnumerateFiles("/vehicle/ai", "!desc.sii")   // 19 个描述文件
  → new SiiNunit(path)                                     // 默认使用 CoreUnitFactory
    → "traffic_model" => new TrafficModelUnit()            // 新增的 1 行工厂注册
      → TrafficModelUnit: low_model_desc / speed / speed_class / wheel_f / wheel_r / allowed_count
        → TrafficAssetLibrary.Load()                       // 测量 PMD/PMG/PMC + 补项目默认
          → TrafficModelInfo                               // P4 消费的不可变数据快照
```

- `!desc.sii` 里的 `low_model_desc` **总是指向低模 `lod.pmd`**（不是高模）；高模按约定推导为
  `/vehicle/ai/<目录>/<目录>.pmd`（19 款全部存在）。
- `wheel_f` / `wheel_r` 不是轮位，而是**轮模型索引**，解析为 `/vehicle/wheel/<idx>/wheel.pmd`
  （base 中存在目录：0,1,2,3,4,5,6,7,7r,8,8r,9,10,10r,11,12,16,16r）。
- 网格 AABB 直接读 `PmgFile.meshes[].vertex`，不建 Godot 节点（引擎无关，可在任意无头场景里做）。
  SCS 模型空间 → 车辆空间（+Z 前 / -X 右 / +Y 上）换算：`x' = -x, y' = y, z' = -z`（绕 Y 转 180°）。
- 碰撞形状优先用 PMC（`<目录>.pmc`，缺失时 `lod.pmc`）的盒子，经同一 180° 旋转合成到车辆空间。

### 2.2 19 款车（SII authored 数据）

来自 `base/vehicle/ai/*/!desc.sii`，`speed` 单位 m/s，`speed_class` 1–4，轮列是 `wheel_f/wheel_r` 模型索引。
`allowed_count` 只在 ambulance / fire_dep / mustang / toyota_supra 上出现（值均为 1），其余车款无该字段。

| 车款 | speed | class | 轮 f/r | allowed_count |
|---|---|---|---|---|
| ambulance | 30.0 | 4 | 1/1 | 1 |
| buick_century | 18.0 | 2 | 1/1 | — |
| chevrolet_blazer | 18.0 | 3 | 2/2 | — |
| chevrolet_metro | 20.0 | 3 | 0/0 | — |
| chevrolet_monte_carlo | 35.0 | 4 | 1/1 | — |
| chevrolet_suburban | 18.0 | 2 | 2/2 | — |
| chevrolet_venture | 15.0 | 1 | 1/1 | — |
| fire_dep | 20.0 | 3 | 3/3 | 1 |
| ford_escape | 17.0 | 2 | 2/2 | — |
| ford_ranger | 16.0 | 2 | 2/2 | — |
| ford_taurus | 20.0 | 3 | 1/1 | — |
| ford_transit1 | 15.0 | 2 | 1/1 | — |
| ford_transit2 | 15.0 | 2 | 1/1 | — |
| gmc_10ft | 15.0 | 1 | 8/8r | — |
| hyundai_accent | 20.0 | 3 | 0/0 | — |
| hyundai_sonata | 20.0 | 3 | 1/1 | — |
| mustang | 40.0 | 4 | 6/6 | 1 |
| oldsmobile_alero | 36.0 | 4 | 1/1 | — |
| toyota_supra | 38.0 | 4 | 4/4 | 1 |

`police1/` 只有 `police.dds` + `police.tobj`，没有 `!desc.sii`/pmd/pmg，**不是**可用车款（20 目录 / 19 可用）。

### 2.3 测量结果（高模，车辆空间）

| 车款 | speed | class | 轮 f/r | 质量 kg* | 包围盒 X×Y×Z (m) | 碰撞壳 X×Y×Z (m) | 三角形 | PMC 盒数 |
|---|---|---|---|---|---|---|---|---|
| ambulance | 30.0 | 4 | 1/1 | 3500 | 2.32×2.02×5.39 | 1.96×1.97×5.09 | 18561 | 1 |
| buick_century | 18.0 | 2 | 1/1 | 1550 | 1.86×1.26×4.95 | 1.61×1.26×4.95 | 13005 | 1 |
| chevrolet_blazer | 18.0 | 3 | 2/2 | 2000 | 2.02×1.32×4.68 | 1.84×1.30×4.65 | 14697 | 1 |
| chevrolet_metro | 20.0 | 3 | 0/0 | 1150 | 1.78×1.19×4.20 | 1.63×1.20×4.20 | 11487 | 1 |
| chevrolet_monte_carlo | 35.0 | 4 | 1/1 | 1550 | 2.08×1.22×4.99 | 1.84×1.22×4.98 | 12783 | 1 |
| chevrolet_suburban | 18.0 | 2 | 2/2 | 2400 | 2.30×1.65×5.58 | 2.10×1.64×5.59 | 15471 | 1 |
| chevrolet_venture | 15.0 | 1 | 1/1 | 1900 | 2.06×1.49×5.09 | 1.86×1.50×5.08 | 16443 | 1 |
| fire_dep | 20.0 | 3 | 3/3 | 8000 | 2.71×2.83×9.16 | 2.46×2.76×9.06 | 21528 | 1 |
| ford_escape | 17.0 | 2 | 2/2 | 1700 | 2.04×1.42×4.54 | 1.97×1.42×4.53 | 15129 | 1 |
| ford_ranger | 16.0 | 2 | 2/2 | 1900 | 1.82×1.41×4.88 | 1.73×1.41×4.87 | 15513 | 1 |
| ford_taurus | 20.0 | 3 | 1/1 | 1500 | 1.84×1.23×4.99 | 1.84×1.22×4.98 | 14823 | 1 |
| ford_transit1 | 15.0 | 2 | 1/1 | 2200 | 2.32×2.29×5.24 | 2.11×1.90×5.21 | 14697 | 1 |
| ford_transit2 | 15.0 | 2 | 1/1 | 2400 | 2.32×1.99×5.20 | 2.07×1.90×5.20 | 15975 | 2 |
| gmc_10ft | 15.0 | 1 | 8/8r | 3000 | 2.34×2.12×5.29 | 2.22×1.93×5.11 | 18705 | 1 |
| hyundai_accent | 20.0 | 3 | 0/0 | 1250 | 1.93×1.18×4.22 | 1.72×1.18×4.21 | 12765 | 1 |
| hyundai_sonata | 20.0 | 3 | 1/1 | 1450 | 1.88×1.20×4.73 | 1.84×1.20×4.74 | 14817 | 1 |
| mustang | 40.0 | 4 | 6/6 | 1500 | 1.95×1.16×4.50 | 1.93×1.02×4.48 | 16860 | 2 |
| oldsmobile_alero | 36.0 | 4 | 1/1 | 1400 | 2.02×1.22×4.74 | 1.81×1.20×4.74 | 14283 | 1 |
| toyota_supra | 38.0 | 4 | 4/4 | 1450 | 2.03×1.14×4.43 | 1.84×1.12×4.39 | 14703 | 1 |

\* 质量是**项目默认值**（见 2.5），不是游戏数据。包围盒含后视镜等凸出物，所以通常比碰撞壳宽。

轮模型半径（由对应 `wheel.pmd` 网格 AABB 的 Y 高度 / 2 得到）：索引 0=0.300 m，1=0.350，2=0.400，3=0.500，
4=0.325，6=0.365，8/8r=0.434。解析失败时回退 `DefaultWheelRadius = 0.33`。

### 2.4 碰撞壳（P4 物理壳）契约

每款车输出**一个**轴对齐盒壳 `CollisionShellAabb` + `CollisionShellCenter`：

- 由该车**全部** PMC 盒并集得到（不是只取最大盒子）。原因：`mustang` 与 `ford_transit2` 各有 2 个盒子
  （车身 + 座舱/车厢），只取最大盒子时 `ford_transit2` 只有 2.31 m 长（真实 5.2 m），撞车时会漏检半个车身。
- PMC 盒旋转先合成 180°（模型→车辆空间），再按 8 个角点求并集 AABB；因此 `CollisionShellRotationRadians` 恒为
  `(0,0,0)`（旋转被 AABB 吸收），P4 建 `BoxShape3D` 时不需要设旋转。
- 回退链：PMC 缺失 / 无有效盒 / 解析异常 → 用网格包围盒（AABB）当壳，并在 `TrafficModelInfo.Warnings` 里记一条。
- 数值示例：`mustang` 壳 1.93×1.02×4.48（座舱盒把它抬高了一小段）、`ford_transit2` 壳 2.07×1.90×5.20
  （两个盒子并集把高度补到 1.90，单独最大盒只有 0.53 高）、`fire_dep` 壳 2.46×2.76×9.06。

### 2.5 未知字段与保守默认（重要）

| 字段 | 数据来源 | 本项目处理 | 备注 |
|---|---|---|---|
| 质量 `MassKg` | SII 无此字段 | 按车款硬编码表 + `VehicleClass` 默认；未知车款按 `speed_class` 回退 | 3500 ambulance / 8000 fire_dep / 1150–1550 轿车 / 1500–1450 跑车 / 1700–2400 SUV / 1900–2400 厢式 / 1900–3000 轻卡 |
| 惯量 `InertiaKgM2` | SII 无此字段 | 按均质长方体公式从包围盒算：X=俯仰 `m(h²+l²)/12`，Y=偏航 `m(w²+l²)/12`，Z=侧倾 `m(w²+h²)/12` | 未含发动机/载重分布，属于量级正确的占位值 |
| 轮位（轴距/轮距/离地） | SII 无此字段；PMG 里也没有可用的轮 locator | `AxlePositionsAreDefaults = true`：轴距 = 0.58×车长（前后各 0.29L），轮距 = 0.82×车宽，`groundY` 由包围盒底 + 轮半径得到 | **未知**；P4 若需要精确轮位需另外从 PMD locator 或原版数据挖 |
| 轮半径 | `wheel.pmd` 网格 AABB | 高度/2；解析失败回退 0.33 m | 派生值，不是 authored |
| `allowed_count` | SII 可选 | 缺失时 `HasAllowedCount = false`，`AllowedCount = 0` | 语义（是否限 1 辆）未验证，暂作元数据 |
| 高模路径 | SII 只有 `low_model_desc` | 按约定推导 `<dir>/<dir>.pmd` | 19 款全部存在，已断言 |
| 车辆分类 `VehicleClass` | SII 无 | 按车款名手工分类（Sedan/Sports/Suv/Van/LightTruck/Emergency） | 仅用于取质量与默认参数 |

`TrafficModelInfo.UnknownFields` / `Warnings` 会把这些不确定性显式带出来，便于 P4 记录或后续替换。

### 2.6 P4 消费的公共 API（已锁定）

`TrafficModelInfo`：

- 身份/路径：`VehicleName`、`DescPath`、`UnitName`、`HighModelPath`、`LowModelPath`、`HasHighModel`、`HasLowModel`
- authored：`Speed`（m/s）、`SpeedClass`、`AllowedCount`、`HasAllowedCount`
- 视觉：`High`/`Low`（`TrafficMeshStats`：`Path/Exists/MeshCount/TriangleCount/VertexCount/VehicleAabb/Size/Center`）
- 物理壳：`BoundingBox`、`BodySize`、`HasCollisionShell`、`CollisionShellAabb`、`CollisionShellCenter`、
  `CollisionShellSize`、`CollisionShellHalfExtents`、`CollisionShellRotationRadians`（恒 0）、
  `CollisionShellMassKg`（= `MassKg`）、`CreateCollisionShellShape(): BoxShape3D?`（尺寸非正时返回 null）、
  `CollisionBoxes: TrafficCollisionBox[]`、`PrimaryCollisionBox`、`PrimaryCollisionBoxIndex`
- 动力学：`MassKg`、`InertiaKgM2`、`VehicleClass`、`AxlePositionsAreDefaults`
- 轮：`FrontWheel`/`RearWheel`（`TrafficWheelInfo`：`ModelIndex/ModelPath/ModelExists/MeshAabb/Radius`）、
  `FrontAxleLeft/Right`、`RearAxleLeft/Right`
- 诊断：`UnknownFields`、`Warnings`

库入口：`TrafficAssetLibrary.LoadAll()`（排序后返回 19 款）、`TrafficAssetLibrary.Load(string descriptorOrFolderPath)`、
`TrafficAssetLibrary.ReadMeshStats(string pmdPath)`、`TrafficAssetLibrary.Describe(...)`。
`TrafficCollisionBox` 另有 `CreateShape()`（单个 PMC 盒）；P4 应优先用 `CreateCollisionShellShape()`。

### 2.7 资产场景断言

`scenes/dev/TrafficAssetTest.tscn`（`src/traffic/dev/Asset/TrafficAssetTestScene.cs`）：枚举 → 逐车断言描述文件/
高低模/网格/三角形/尺寸区间/速度/等级/轮模型存在/PMC 与盒子合理性/质量/惯量/AABB/壳尺寸/壳 shape 一致性/
`CollisionShellMassKg`；再在 5×4 网格里**真的**用 `PmgMeshBuilder` 建出 19 台车（校验 `VisualMeshInstances > 0`、
`MeshBuildErrors == 0`），每台车挂 1 个 `StaticBody3D + CollisionShape3D(CreateCollisionShellShape())`
（与 P4 生产壳同构，便于肉眼核对壳是否包住车）。

---

## 3. 命令与结果

```bash
cd /d/Code/Godot/bus-driver
dotnet build "Bus Driver.csproj"                       # 0 errors

# M1 桥接回归（无头）
"D:/Application/Godot_v4.8-beta1_mono_win64/Godot_v4.8-beta1_mono_win64_console.exe" \
  --path . --headless --fixed-fps 60 scenes/dev/TrafficChunkBridgeTest.tscn
# → checks=37 failures=0 / PASS / exit 0

# M2 资产库回归（无头）
... --path . --headless --fixed-fps 60 scenes/dev/TrafficAssetTest.tscn
# → descriptors=19 failures=0 / PASS / exit 0

# M2 并排截图（必须去掉 --headless，headless 不渲染）
BUSDRIVER_CAPTURE=/d/Code/Godot/bus-driver/artifacts/traffic-assets-preview.png \
  ... --path . --fixed-fps 60 scenes/dev/TrafficAssetTest.tscn
# → capture frame=150 error=Ok size=1920x1080 / PASS / exit 0

# 既有流式回归（必须保持 PASS）
BUSDRIVER_MAP_STREAM_TEST=1 ... --path . --headless --fixed-fps 60 scenes/dev/MapDriveTest.tscn
# → MapStreamTest PASS / exit 0
```

两个场景都用 `GetTree().Quit(code)` 返回退出码，**不要**用 `System.Environment.Exit`：在 Godot 帧内调用后者会抛
`CLR: Assert failure(... Attempt to execute managed code after the .NET runtime thread state has been destroyed.)`，
进程被 shell 记成 127，回归结果反而丢失。

截图存证：`artifacts/traffic-assets-preview.png`（1920×1080，19 台车按 5×4 摆放，材质/涂装正常；
`artifacts/` 已 gitignore）。

已知无关噪音：场景退出时 Godot 会打印 `41 ObjectDB instances leaked at exit / 3 resources still in use`
（桥接场景），不影响 exit code 与断言。

---

## 4. task-6（P4 生产桥接）接手指南

### 4.1 物理层与掩码（lead 已定）

- `WorldPhysicsLayers.Traffic = 16`（`src/world/WorldPhysicsLayers.cs`，已由 lead 加入）。
- AI 碰撞壳：`CollisionLayer = Traffic(16)`；`CollisionMask = Road | Terrain | Traffic | Vehicle`
  —— 落地、互撞、撞玩家都够用。
- 玩家 mask 追加 `Traffic` 由 lead 在 M6 集成时改（避免玩家撞自己的挂车）。
- 普通（未接管）AI 车**不开物理**，只做运动学位姿；只有被接管的车由 Jolt 驱动。

### 4.2 钩子清单（traffic 侧要接的）

| 时机 | 用哪个 API |
|---|---|
| 区块就绪 → 生成/绑定该区块附近的 AI 车渲染实例与壳 | `ChunkReady` 事件（或 `IsCollisionReady(bounds)` 轮询） |
| 区块即将卸载 → 回收该区块独占的渲染实例、清理不再需要的壳 | `ChunkBeforeUnload` 事件（节点仍存活） |
| 接管/事故现场需要「这段区域别卸载」 | `AcquirePhysicsRegion(owner, bounds)` + `IDisposable` 作用域 |
| 传送 / 重载 / 世界重置 | `ResetTrafficStreaming()`（旧租约变 no-op）→ 重新按需取租约 → 等 `IsCollisionReady` |
| 诊断 | `DescribePhysicsRegions()`、`ChunkReadyCount/ChunkBeforeUnloadCount/ChunkBridgeErrorCount` |

建议：接管期间对「事故影响范围」取一个租约（owner 用 `traffic:incident:<id>`），锁存结束后释放；不要把整张图
租住（单区域 256 区块上限会抛异常）。

### 4.3 接管硬约束（lead 的 P0 结论，必须遵守）

1. **接触可见性**：在 `RigidBody3D._IntegrateForces` 入口读 `GetContactCount()` / `GetContactImpulse()`。
   同一物理帧内 `_IntegrateForces` 先于 `_PhysicsProcess`。
2. **接管唯一合法路线**：`_IntegrateForces` 里见到接触（impulse > 0）立即锁存，**本帧起不再写速度/位姿**；
   锁存同时把该 body 的 `CustomIntegrator = false`（P0 实测：`CustomIntegrator=true` 时 drop=0、重力被屏蔽）。
   禁止「`_PhysicsProcess` 写目标速度 + `body_entered` 锁存」——实测首冲量损失 15%。
3. **生产壳**：每辆 AI 车一个独立 `RigidBody3D` + 一个 `BoxShape3D`（`CreateCollisionShellShape()`），
   位置 `CollisionShellCenter`；锁存期间不重建 body/shape、不二次接管。
4. **未碰撞的车不开物理**；渲染池按距离分级（近 = 真实 mesh + 物理壳，远 = 简化/合批）。
5. 物理壳参数来自 `TrafficAssetLibrary`（质量/半尺寸）；拿不到的车款用 2.5 的保守默认并在实现里记录。

创建壳的最小代码形态：

```csharp
TrafficModelInfo info = TrafficAssetLibrary.Load("/vehicle/ai/mustang");
if (info.CreateCollisionShellShape() is BoxShape3D shape) {
    var body = new RigidBody3D {
        Name = "TrafficShell",
        Mass = info.MassKg,
        CollisionLayer = WorldPhysicsLayers.Traffic,
        CollisionMask = WorldPhysicsLayers.Road | WorldPhysicsLayers.Terrain
                      | WorldPhysicsLayers.Traffic | WorldPhysicsLayers.Vehicle,
        CustomIntegrator = true,          // 接管前由脚本写运动学速度
    };
    body.AddChild(new CollisionShape3D { Shape = shape, Position = info.CollisionShellCenter });
    // body.Inertia 用 info.InertiaKgM2（或先让 Jolt 由 shape+mass 自动算，量级相近）
}
```

### 4.4 尚未完成 / 已知缺口

- 渲染池（近/中/远三级 + MultiMesh 合批 + 车灯合批）未实现——属于 P4，不在本前置范围。
- `IsCollisionReady` 的「地图外真空为 true」语义需要在 P4 调用侧兜底（先判 `HasChunkAt`/`IsPositionLoaded`）。
- 轮位、质量、惯量是项目默认值（2.5）；轮位若要做悬挂/转向视觉，需要更精确的来源。
- 设计文档「25 款车」与实际 19 款不符，P4 的车辆分布配置应按 19 款写。
- `BusDriver.Smoke`（无头工程）当前因 lane-graph 正在写的 `src/core/traffic/simulation/JunctionArbiter.cs`
  编译失败（CS0192），不是本次改动导致；`TrafficModelUnit.cs` 与 `CoreUnitFactory.cs` 的 smoke 链接行已存在，
  等对方修好后应能通过。
- `src/traffic/dev/P0/**` 是 p0-collision 的既有文件，本工作未修改；物理壳思路相同但未 import 其场景。

---

## 5. 文件清单（本次增量）

新增：

- `src/world/WorldChunkManager.Traffic.cs` — 区块桥接 partial class
- `src/traffic/TrafficAssetLibrary.cs` — 车辆资产库
- `src/core/fs/units/TrafficModelUnit.cs` — `traffic_model` SII 单元
- `src/traffic/dev/Chunk/TrafficChunkBridgeTestScene.cs` + `scenes/dev/TrafficChunkBridgeTest.tscn`
- `src/traffic/dev/Asset/TrafficAssetTestScene.cs` + `scenes/dev/TrafficAssetTest.tscn`
- `docs/ai-traffic-p4-bridge.md`（本文）

修改：

- `src/world/WorldChunkManager.cs` — 3 处最小钩子（见 1.3）
- `src/core/fs/units/CoreUnitFactory.cs` — 1 行 `"traffic_model" => new TrafficModelUnit(),`

未修改：`src/vehicle/**`、`src/world/WorldPhysicsLayers.cs`、`src/core/traffic/**`、`src/traffic/dev/P0/**`、
`docs/ai-traffic-system-design.md`、`docs/ai-traffic-impl-plan.md`。
