# 地形格式调研结论

> 第 0 步产出，供 `TerrainRowLayout` / MBD 接入参考。

## 横向铺展（Bus Driver 实测修正）

- `terrain.def` 中 `profile.height[0]` 是道路/路口边缘的隐式基准顶点；`profile.step[0]` 从该基准推进到第一个显式横向顶点。
- 第 `j` 个横向行（从 1 开始）累计 `step[j-1]`，高度读取 `height[j]`。例如 `plain scarp` 的第一个顶点在 2 m 外降到 -0.15 m；若错误读取 `height[j-1]`，这一地形特征会整体错后一行。
- **Quad Count（`terrQuad`）** 决定行数；**不是**用 `RowWidthSequence` 替换 step（TruckLib/ETS 机制，Bus Driver 2007 地图不适用）。
- 例：origin **3534** 左侧 `up slowly`、5 行 → step 累计 62 m、第 5 行高度 8 m（16×0.5）；误用 RowWidthSequence 则只铺展 11 m，会严重扭曲坡面。
- `RowWidthSequence` 仅在 profile 缺少 `step` 时回退，不参与当前 base 的正常生成。

## Terrain.Size（道路）

- **TruckLib**：`RoadTerrain.Size`（0–6500 m）独立字段，行数由 `CalculateQuadRows(Size)` 推算。
- **Bus Driver MBD**：`RoadData` 无独立 Size；`terrQuad`（ushort）为编辑器 **Quad Count**，与 TruckLib `QuadData.Rows` 等价。
- **策略**：严格以 `terrQuad` 作为行数；不从该格式臆造 Size 或距离 LOD。

## Terrain.Size（Prefab）

- **12 字节块**（`PrefabTerrain`）：`quad(1) + type(1) + reserved(2) + mat(2) + coef(4) + tree(2)`。
- `reserved` 在写入时恒为 0；**Bus Driver 无可用 Size 字段**。
- **策略**：行数用 `terrQuad`（byte）；列数沿 PDD 边折线 `pointCount - 1`。

## TerrainTransition 标志

Bus Driver 使用**独立位**（非 TruckLib 2-bit）：

| 位 | 含义（**2026-10-16 由原版 exe 取证修正**） |
|----|------------------|
| `LeftTrans4` / `RightTrans4`（`0x20`/`0x80`） | 过渡 **4** 列 |
| `LeftTrans8` / `RightTrans8`（`0x10`/`0x40`） | 过渡 **8** 列 |
| ~~两者皆设~~ | **原版不存在 32 列档位**（旧的 32 来自 TruckLib `Quads32` 的外推，已删除）；两位都置位时按 8 列处理 |
| 皆未设 | 默认 **16** 列 |

> 依据：`docs/terrain-exe-recon.md` §5.2（消费点 `FUN_00514df0` 的 `0x515c6c–0x515d45`）。

## TerrainNoise 标志

| 位 | 噪声倍率（**2026-10-16 取证修正**） |
|----|----------|
| `*Noise00` | 倍率 **0.0f**（`fldz`） |
| `*Noise50` | 倍率 **0.85f**（`.rdata 0x6ab830`） |
| 皆未设 | 倍率 **1.5f**（`.rdata 0x66b878`） |

> 不是百分比线性值。位移 = `噪声表[(round(X)&0xFF)*256 + (round(Z)&0xFF)] × 倍率`，
> 且只对横断面第 3 行起生效。详见 `docs/terrain-exe-recon.md` §5。

上述是参考库的位解释，尚无 Bus Driver 原版画面/网格证据；运行时暂不施加随机顶点位移。

## RoadData.height

- 当前 `bus1.mbd` 的道路两侧该字段均为 0，语义未被 Bus Driver 数据证实；运行时暂不作为高度偏移。

## TerrainQuadData.Offsets

- Bus Driver MBD `Road` 载荷在 `brushCount` 后结束，**无** TruckLib 式四边形顶点偏移扩展。
- P1 保留 API 占位；地图含手修偏移时需另做二进制版本探测。

## 纵向列数

- `HalfRoadStep` → 路面 5 m 分段（已接入）。
- HighPoly（15 m 内 3 列）/ Superfine（1 m）在 Bus Driver `Road.Flag` 中**无对应位**；`TerrainColumnLayout` 提供 API，默认 Normal（15 m）。
