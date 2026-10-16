# 道路 / 路口地形生成逻辑梳理

> 更新日期：2026-07-17。结论以 Bus Driver 实际 MBD/PDD 数据和当前 Godot 实现为准；TruckLib / 旧 Unity 工程只作辅助参考，不能直接当作原版规格。

## 当前生成链路

### 道路

1. `RoadOriginHandler` 调用 `RoadMeshGenerator.BuildRoadSegment`。
2. MBD 道路起终节点及方向生成三次贝塞尔中心线；`HalfRoadStep` 决定 5 m 或 15 m 纵向采样。
3. 路面、车道线、路缘/人行道、道路两侧地形和护栏分别累积网格。
4. 地形横向行数取 `RoadData.terrQuad`；`profile.height[0]` 属于道路边缘的隐式基准点，第 `j` 行累计 `profile.step[j-1]`，高度读取 `profile.height[j] * terrCoef`。`terrQuad=0` 表示该侧不生成横向地形行。
5. 当前段起点从相邻前段 profile/coef/横向坐标过渡到本段。**过渡语义已于 2026-10-16 修正**：
   过渡宽度取本段自身 flag 的 `0x30`/`0xC0`（16/8/4 列），
   过渡**终点列** `k = 本段列数 − 宽度`，夹到 ≥ 1；**列 0 = 完全后向邻段剖面，列 ≥ k = 完全本段剖面**，
   中间按 **smoothstep**（`t²(3−2t)`）缓动而非线性；且**过渡混合期间同样施加噪声**（原版无条件施加）。
   实现：`TerrainTransitionResolver.GetTransitionEndColumn` / `GetEndBlendFactor`（旧的 `GetStartBlendFactor`
   名称已删除，因为它描述的是终点语义）。
6. 道路—道路只过渡剖面，不强制移动地形基点。地图中道路宽度、人行道宽度及 Terrain-only 中心线之间存在有意的覆盖关系；把当前基点硬拉到前段基点会产生 5–12 m 的三角扇。
7. 只有道路—Prefab 端点使用显式内侧连接面，把道路/人行道固定外缘连接到实际 PDD 边界。道路—道路情况下该行保持零宽。碰撞构建会跳过有意生成的零面积三角形。
8. 两段行数不同时，各自保留 MBD 序列化的网格行数，只对当前段真实存在的行做 profile/coef 过渡。相邻条带允许覆盖；禁止把额外行折叠到前段外缘，否则它们会从同一点展开成大三角扇。

非 CityRoad 的 1 m 路面外扩是当前确认的正确行为；旧 Unity 参考实现对此不准确，不应回退。
**噪声语义已确证（2026-10-16）**：原版确实对地形顶点做随机位移，规则是
「顶点世界坐标**取整** → 查一张 `256×256` 的 float 噪声表（每 256 单位平铺、**不插值**）→ 乘以该侧倍率 → 加到顶点 Y」，
倍率为**未置位 1.5f / 「50%」0.85f / 「00%」0.0f**，且**只对横断面索引 > 1 的行生效**（前两行＝路缘/人行道不抖动）。
我们原来的哈希噪声 + `MaxAmplitude = 0.35f` 只是占位实现，**已于 2026-10-16 替换为原版规则**
（`TerrainNoiseSampler`：启动期生成 256×256 无缝平铺表、按世界坐标取整有序查表、倍率 1.5/0.85/0、
横断面第 3 行起生效；`TerrainTransitionResolver`：16/8/4，删除 32）。已知差异：表内 3 个八度的
确切频率/权重常量未解出（只复刻规则与量级）、值域取 `[-1,1)`、过渡混合期间不加噪声。

### Prefab 路口

1. `PrefabSpawner` 放置 prefab 静态 PMD；`PrefabMeshBuilder` 另外生成调试用路口车道线，必须保留。
2. `PrefabTerrainMeshBuilder` 按 PDD 每个节点的 terrain-point 折线生成外围地形条带。
3. PDD 节点不能直接按同号索引 MBD `prefab.indexs/terrain`。映射以 `prefab.nodeIndex` 为锚点循环轮转：

   `slot = positiveModulo(pddNodeIndex - prefab.nodeIndex, nodeCount)`

4. PDD 地形边按顺时针拓扑存储：边所属节点是首端，节点表中循环前一个节点是尾端。端点关联必须按该拓扑映射，不能用“离哪个节点最近”的空间启发式替代。
5. 条带始终保留 Prefab 自身的 `terrQuad` 拓扑；首端和尾端使用相邻道路侧的 profile/coef 过渡，但不扩成道路的最大行数。仅当连接道路侧 `terrQuad=0` 时，Prefab 自身行才在该显式 PDD 端点渐进收拢。极短 PDD 边仍保持两个端点对齐。
6. 道路进入或离开 Prefab 时，道路剖面始终是端点权威值；道路只把内侧边界移动到实际变换后的 PDD 边界点，不再错误地从 Prefab 剖面反向混合。

## 已确认的格式语义

| 字段/机制 | 当前结论 |
|---|---|
| `RoadData.terrQuad` | 道路地形横向 Quad Count |
| `PrefabTerrain.terrQuad` | 路口地形横向 Quad Count |
| Prefab 12 字节地形块中的 2 字节值 | 保留字段；当前 base 恒为 0，不是 `terrSize` |
| `profile.step[]` / `height[]` | `height[0]` 为边缘基准，`step[0]` 后的首行取 `height[1]` |
| `RoadData.height` | 当前地图恒为 0，语义未证实，暂不参与生成 |
| Noise 位 | 参考库存在解释，但原版效果未证实，暂不参与生成 |
| Transition 位 | 4/8/16/32 列起点剖面过渡；短段按实际列数截断 |

## 验证

```powershell
dotnet run --project tools/BusDriver.Smoke -- --terrain-tests
dotnet run --project tools/BusDriver.Smoke
```

- 单元测试覆盖横向/高度索引、行数不等时保持当前段拓扑、短段过渡限制和 Prefab 循环节点映射。
- `TerrainBoundaryValidator` 使用实际 `bus1.mbd` 检查 693 组相邻道路共有剖面行的连续性，并单独报告有意存在的基点及行数差异，避免再次把覆盖关系误判为裂缝。
- `JunctionHeightValidator` 只统计生成前的原始道路/Prefab 剖面差异；这些差异由双端点过渡处理，不代表生成后的裂缝。
- 最终画面一致性仍需在 `MapDriveTest.tscn` / `WorldLoadTest.tscn` 中与原版截图或录像对照验收。

## 仍需后续确认

- 急弯处中心线采样和原版的弧长分布是否一致。
- **Prefab 自身条带与路口对齐仍按 `min(宽度, 可用列数)` 作为混合区长度**（`PrefabTerrainMeshBuilder`、
  `JunctionTerrainAligner`）：原版疑似共用同一规则，但未确认，暂不改动以免影响 693 组边界验收。
- 过渡列数换算成物理跨度时用的「列距」（MBD 路段记录 `+0x88` 的单位是 1 m 还是 `HalfRoadStep` 的 5/15 m）未坐实。
- PDD 路口边界的道路左右侧判定在所有特殊路口上的画面结果。
- Noise、`RoadData.height`、植被和手工地形偏移是否存在尚未识别的 Bus Driver 专用语义。
  → **噪声已确证**：查表型噪声（256×256、按世界坐标取整、256 单位平铺、不插值）× 倍率 1.5/0.85/0，
  仅横断面索引 > 1 的行生效；`flag` 低 4 位中 `0x03/0x0C` = 左右噪声倍率、`0x30/0xC0` = 左右过渡列数（16/8/4）、
  `0x300/0xC00` = 人行道宽度。我方 `Flag` 命名与位序正确，仅幅值/列数取值需修正。
  `RoadData.height`、植被与手工偏移仍待查。
- 真实原版是否具有独立道路地形 LOD；当前格式没有足够证据，未接入推测性实现。
  → **第一轮结论：不存在**（`lod`/`level_of_detail`/`simplif` 零命中；唯一渲染开关 `g_quality`/`r_texture_detail` 仅影响贴图），
  该项与噪声问题相互独立、可信度较高；若后续发现反证再更新。
  网格 LOD 仍属**我方增强项**（roadmap §2.2），不是对等验收要求。
