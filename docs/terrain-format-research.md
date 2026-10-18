# 地形格式调研结论

> 更新：2026-10-17。供 `TerrainRowLayout` / `TerrainStripSampler` / `TerrainTransitionResolver` 参考；详细逐项对照见 [terrain-road-comparison.md](terrain-road-comparison.md)。

## 横向铺展

- `terrain.def` 中 `profile.height[0]` 是道路/路口边缘的隐式锚点（base 数据恒 0，不参与几何）；`profile.step[0]` 从该锚点推进到第一个显式横向顶点。
- 第 `j` 个横向行（从 1 开始）累计 `step[0..j-1]`，高度读取 `height[j] × terrCoef`；`terrCoef` 不乘 step。
- **Quad Count（`terrQuad`）** 决定显式行数；**不是**用 `RowWidthSequence` 替换 step（TruckLib/ETS 机制，Bus Driver 2007 地图不适用）。
- 例：origin **3534** 左侧 `up slowly`、5 行 → step 累计 62 m、第 5 行高度 8 m（16×0.5）。
- `RowWidthSequence` 仅在 profile 缺少 `step` 时回退，不参与当前 base 的正常生成。

## Terrain.Size（道路）

- **TruckLib**：`RoadTerrain.Size`（0–6500 m）独立字段，行数由 `CalculateQuadRows(Size)` 推算。
- **Bus Driver MBD**：`RoadData` 无独立 Size；`terrQuad`（u16）为编辑器 **Quad Count**，即显式行数；每列另有 1 个边缘锚点顶点（总顶点 = terrQuad+1）。
- **策略**：严格以 `terrQuad` 作为行数；不从该格式臆造 Size 或距离 LOD。

## Terrain.Size（Prefab）

- **12 字节块**（`PrefabTerrain`）：`quad(1) + type(1) + reserved(2) + mat(2) + coef(4) + tree(2)`。
- `reserved` 在写入时恒为 0；**Bus Driver 无可用 Size 字段**。
- **策略**：行数用 `terrQuad`（byte）；列数沿 PDD 边折线 `pointCount`。

## 纵向段数

- `N = ceil(tangent / 段长)`；`tangent` 为曲线长度；长度低于半个段长时 N=0（不生成网格）。列号 `0..N`。
- 普通道路段长 15 m；`HalfRoadStep`（0x01000000）时 5 m。
- terrain-only 道路（flag 0x010000）使用 Quad size：默认 4 m、0x800 → 12 m、0x400 → 16 m。
- `TerrainColumnLayout.ComputeSegmentCount` 为唯一实现入口；`ComputeSegmentNum`（护栏链）复用同一规则。

## TerrainTransition 标志

| 位 | 含义 |
|----|------|
| `LeftTrans4` / `RightTrans4`（`0x20`/`0x80`） | 后向过渡 **4** 列 |
| `LeftTrans8` / `RightTrans8`（`0x10`/`0x40`） | 后向过渡 **8** 列 |
| 两位都置位 | 按 8 列处理（不存在 32 列档位） |
| 皆未设 | 默认 **16** 列 |

- 后向过渡占据本段**前 `宽度` 列**：列 0 = 完全后向邻段剖面，列 ≥ 宽度 = 完全本段剖面。
- **高度 smoothstep、横向线性**。
- 前向（Prefab）过渡：起始列 `max(1, N−宽度)`、末列 N，列 N = 完全 Prefab 剖面；同样高度 smoothstep、横向线性。

## TerrainNoise 标志

| 位 | 噪声倍率 |
|----|----------|
| `*Noise00` | **0.0f** |
| `*Noise50` | **0.85f** |
| 皆未设 | **1.5f** |

- 位移 = `噪声表[(round(X)&0xFF)*256 + (round(Z)&0xFF)] × 倍率`，加到顶点 Y。
- **只对顶点索引 > 1 施加**（锚点行与第一条显式行不加）；列 0 与末列同样加；列 0 用后向邻段的倍率。
- 当前我方表为启动期生成的无缝平铺 `[-1,1)` 三 octave 表；原版表值域与八度常量仍未完全坐实。

## RoadData.height

- 当前 `bus1.mbd` 的道路两侧该字段均为 0，语义未被 Bus Driver 数据证实；运行时暂不作为高度偏移。

## TerrainQuadData.Offsets

- Bus Driver MBD `Road` 载荷在 `brushCount` 后结束，**无** TruckLib 式四边形顶点偏移扩展。
- P1 保留 API 占位；地图含手修偏移时需另做二进制版本探测。
