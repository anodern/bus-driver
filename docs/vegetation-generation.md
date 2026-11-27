# 道路 / 地形植被（Vegetation）

> 状态：**已实现并验证**（2026-10-19；`bus1` 全图 14,575 个 billboard 实例、2,166 个模型批次、8,478 个假阴影带）。
> 本文是原版植被的数据模型、加载方式、生成算法与分布规律说明，也是当前移植实现的规格。
> 与原版对照的底层细节仅保留在本地工作副本中，不随仓库分发。
> 关联：[world-pipeline.md](world-pipeline.md)（世界管线）、[terrain-road-comparison.md](terrain-road-comparison.md)（地形条带）、
> [material-port-research.md](material-port-research.md)（植被镂空材质）。

## 1. 数据模型

### 1.1 `def/world/vegetation.def`

两段数据（全部在启动期一次性解析）：

- `model_count:47` + `model%u:"/model/vegetation/…/xxx.pmd"`：植被模型表。模型是**单网格平面
  billboard 广告牌**（PMD v4 / PMG v0x11，深度 0，3–42 顶点），共享 1024×1024（snow 族 1024×512）
  DXT5 图集；材质为镂空 alpha（`alpha_ref` 0.5，`bus.dif.a.asmooth.fx`）。
- `scheme_count:31` + `scheme%u:"..."`：每条 9 个 `|` 字段，按顺序为

| # | 字段 | 类型 | 含义 |
|---|------|------|------|
| 0 | `name` | string | 方案名（oak1 / spruce1 / oak4-near / desert3_bush …） |
| 1 | `models` | `-` 分隔的模型索引 | 该方案随机使用的模型列表（可重复、可混排）；索引指向 model0..46 |
| 2 | `road_off_min` | float, m | 植被带**内侧**界限（离地形内缘的距离） |
| 3 | `road_off_max` | float, m | 植被带**外侧**界限 |
| 4 | `wrap_size` | float, m | 点阵模板的**平铺周期**（不是沿路间距，见 §4） |
| 5 | `variation` | bool | 变体/随机化开关（运行时读者未定位，见 §9） |
| 6 | `shadows` | bool | 假阴影：压暗植被带下方地形顶点颜色（§5.4） |
| 7 | `collide` | bool | 碰撞开关（运行时读者未定位） |
| 8 | `sort` | bool | 排序/绘制顺序开关（运行时读者未定位） |

解析规则（原版行为）：行必须恰好 9 段，否则跳过该方案并记录日志；模型索引必须是 `0..model_count-1`，
越界时记日志并回退为 0；bool 只认字面量 `true`（其余为 false）；缺省字段为空串/0。

### 1.2 MBD 数据

- 道路每侧一份 `RoadData.tree`（u16，记录 +0x14；内存右=`road+0x6C`，左=`road+0x88`）。
- Prefab 每个地形槽一份 `PrefabTerrain.tree`（u16，记录 +0x0A；内存 `prefab_item+0x6C`）。
- `0xFFFF` = 无植被；其余值是 **scheme 索引**（不是模型索引），合法范围 `0..scheme_count-1`。

### 1.3 bus1.mbd 实际使用

| 项 | 数值 |
|---|---|
| 有 tree 的道路侧 | 846（full 191 右/221 左；terrain-only 264 右/170 左） |
| 有 tree 的 prefab 槽 | 17 / 356 |
| **原版真正会生成的侧** | **545**（其余 301 为死数据：162 个 terrain-only 左侧永不建、139 个 `terrQuad==0` 侧无地形行） |
| bus1 实际使用方案 | 19 / 31；秋叶族（leaves*）整族未用，desert 只用 `desert3_bush` |
| 期望实例总数 | **≈16 384**（道路 16 271 + prefab 113） |

## 2. 加载流程

1. 世界/def 管理器构造期解析 `vegetation.def`：按 `model%u` 路径经资源管理器加载 PMD，得到
   `vegetation_model_t{ model* }` 数组（47 项，stride 8）；再解析方案为
   `vegetation_scheme_t` 数组（31 项，stride 0x2C）。
2. 方案记录内嵌模型索引数组（`array<u32>`），运行期只做索引查表，不再访问 def 文本。
3. MBD 载入时 `tree` 只是 u16，不预加载任何模型；植被在**道路/Prefab 段网格构建时**按需生成。
4. 渲染端按材质把实例批处理，模型资源首次使用时加载并缓存（§6）。

移植对应：

- `src/core/fs/VegetationDefLoader.cs`：解析 `vegetation.def` → `VegetationDef`
  （models: `ModelPath[]`；schemes: `VegetationScheme { Name, ModelIndices[], RoadOffMin, RoadOffMax,
  WrapSize, Variation, Shadows, Collide, Sort }`）。
- `MbdFile.RoadData.tree` / `PrefabTerrain.tree` 已解析，无需改格式。
- 模型路径用现有 PMD/PMG 加载器；材质走 `MaterialSpec` 的 `vegetation` 镂空分支。

## 3. 道路植被生成（原版算法）

触发：道路网格构建完成后，对**完整道路**（两侧）与 **terrain-only 道路**（仅右侧）调用植被生成器；
同一 origin 重建时清空实例数组重新生成。

输入：`builder`（该段的顶点池，两侧地形条带；9 float/顶点：pos、normal、颜色、uv）、
`mesh_info`（右/左地形行数 `terrQuad`、两侧顶点数、纵向段数 `N`）、`origin`（每侧 `tree`）。

```
seed = 221778                       # 常量：每条 road origin 重新播种 MT19937
for side in [right, left]:          # terrain-only：左侧行数恒 0 ⇒ 自动跳过
    tree = origin.tree[side]; rows = mesh_info.terrQuad[side]
    if rows == 0 or tree == 0xFFFF or N == 0: continue
    scheme = vegetation.schemes[tree]
    for column i in 0 .. N-1:                       # band 跨列 i、i+1
      for row band j in 0 .. rows-1:                # band 跨行 j、j+1
        P0..P3 = 该 band 的 4 个地形顶点（列 i/i+1 × 行 j/j+1）
        d0..d3 = |P0-V0|, |P1-V1|, |P2-V0|, |P3-V1|   # V0/V1 = 两列 row0 内缘顶点；3D 距离（含高差）
        if max(d0,d1) > road_off_max:        continue band
        if not (min(d2,d3) >= road_off_min): continue band
        # 按 [min,max] 裁剪成新的 4 边形（把内边界推到 min、外边界收到 max，斜边近似）
        points = query_pattern(feature_quad=[P0..P3], wrap=scheme.wrap_size)   # §4
        if scheme.shadows and points not empty: mark 4 band vertices            # §5.4
        n = normalize(sum(normal(P0..P3)))          # 地形法线平均
        for p in points:
            model  = scheme.models[ rand_uint() % len(scheme.models) ]          # 唯一随机量
            colour = grey( min(1, lightmap(p) * (0.5 + 0.35*noise(p))) )        # §5.3
            append_sprite(pos=p, dir=n, model=model, colour=colour, 0)
```

要点：

- **无首/末列特殊处理**；`i=0..N-1`、`j=0..rows-1` 全量遍历，越界由数组尺寸保证。
- band 的内/外边界用**3D 行距**（Σstep 与 height×terrCoef 合成后的欧氏距离），坡地上比纯横向距离略大。
- 被裁剪的 band 仍按 4 点查询，模板点是否命中由“点在四边形内”测试决定。
- `tree`/`rows`/`N` 任一为 0/空即整侧跳过；terrain-only 左侧永不生成（数据里 162 侧 tree 是死数据）。

## 4. 分布规律：固定 25×25 点阵 × `wrap_size` 平铺

这是原版植被分布的核心，和“沿路按间距撒点”的直觉完全不同：

- 世界原点处锚定一张**单位正方形内的 625 点模板**（25×25 分层抖动栅格：x 分 25 槽，槽宽 1/25，
  每槽 1 个随机 x；z 同理；点 y 恒 0）。模板还复制 4 份（单位方格四角 shift），用于跨 tile 边界无缝。
- 查询：把 band 四边形的 x/z 除以 `wrap_size`，取 floor 得到 tile 坐标；把模板点还原为世界坐标
  `x=(tile_u+px)*wrap`、`z=(tile_v+pz)*wrap`，再判断点是否落在 band 四边形内。
- ⇒ **植被点阵每 `wrap_size` 米在世界 X/Z 方向重复一次，锚定世界原点**；`wrap_size` 越大越稀疏。
  等效密度 **625 / wrap_size²**（棵/m²）；名义点距 ≈ `wrap_size/25`：
  `wrap=350 → 1 棵/196 m²（14 m 间距）`，`wrap=450 → 1 棵/324 m²（18 m）`，`wrap=1300 → 1 棵/2704 m²（52 m）`。
- 同一世界坐标永远对应同一模板点 ⇒ **位置完全确定、与载入顺序无关**；不是随机溅射。
- 模型索引是唯一的随机量：MT19937，每条 road origin 以同一个常量种子（221778）重新开始，
  每个实例消耗 1 次抽取（顺序：列 i → 行带 j → 点 k；左右两侧共用一个流）。因此所有道路的
  **模型序列开头相同**，差异只来自该路实例总数与顺序。
- 颜色（亮度）是**空间函数**而非随机：`lightmap_bilinear(p) × (0.5 + 0.35 × 256×256 噪声表[p.x,p.z])`，
  钳到 ≤1；RGB 三通道相同（灰阶），A=255。
- 实例的 y = 在 band 的三角形平面上按重心坐标插值出的**地形高度**（不是 0、不是 band 角点直接拷贝）；
  朝向 = band 4 个地形顶点法线的归一化平均。

单条道路预期实例数 ≈ `625 × band 面积 / wrap²`，band 面积 = 道路长度 × 裁剪后横向带宽
（`[road_off_min, road_off_max]` 与地形行实际覆盖范围的交集）。小 band（< wrap²/625 ≈ 300–500 m²）
可能 0 或 1 个点，实际数在期望值附近波动。

### bus1 分布特征

- 方案频率（按生成侧）：`oak5`(20) → 3630 棵、`spruce2_s`(29) → 2879、`spruce2`(21) → 2448、
  `oak1`(0) → 1606、`oak2`(1) → 1400、`spruce3_far_s`(30) → 986、`spruce1_s`(28) → 819、`oak4-near`(8) → 530；
  其余方案 < 400。合计 ≈16.4k。
- **雪区**：`trees_snow` 的 27–30 号方案只出现在地图东侧（x≈1–5 km、z≈−1..2 km），合计 ≈5.0k 棵
  （约 30% 实例）——移植不能只做绿色族。
- **城市行道树**：`oak5-garden`(9) 的 121/130 个生成侧挂在 CityRoad 双向城市路上。
- **乡道/高速**：`hw 4` 乡道以 `oak1`/`oak4-near`/`oak5`/`spruce1-near` 为主；18 m 半宽 `city 9_s4.5`
  与 hw 大路多挂 `oak5`/`spruce2`（林带观感）。
- **terrain-only 道路**（只有地形、无路面）最常见 `oak1`(122 侧)、`oak4-near`(56)、`spruce1-near`(44)、
  `spruce2_s`(39)、`oak5`(37)。
- **HalfRoadStep（5 m 采样）** 道路实例密度约为 15 m 道路的 3 倍（N 更大 ⇒ band 数更多，但模板密度不变，
  实际是“每列都查一次模板”，列数↑ ⇒ 命中机会↑；同一个模板点可能被相邻列/带重复收录，原版无去重）。
- 数据里 301 个 tree 侧是死数据（162 terrain-only 左 + 139 `terrQuad==0`），实现时先做门控再统计，
  否则会多出约 55% 的植被。

## 5. 实例记录与假阴影

### 5.1 `sprite_item_t`（36 B = 9 dword）

| 偏移 | 类型 | 内容 |
|---|---|---|
| +0x00 | f32×3 | 世界位置（y = band 三角形重心插值出的地形高度） |
| +0x0C | f32×3 | 朝向：band 4 个地形顶点法线的归一化平均 |
| +0x18 | u32 | 植被模型索引（`vegetation_model_t` 数组下标，即 scheme.models 的值） |
| +0x1C | u32 | 颜色：`0xFF000000 | v<<16 | v<<8 | v`（灰阶亮度，见上） |
| +0x20 | u32 | 生成期恒 0；原版消费端会写入队列指针（渲染用） |

模型是**平面 billboard**，实例记录里没有旋转/缩放。原版渲染行为（作者确认）：
**billboard 朝向摄像机“位置”而不是摄像机朝向** —— 只旋转视角时树不动（朝向由树→相机的水平向量决定，
相机位置不变则朝向不变）；只有平移相机时树才转向新的相机位置。移植实现即按此规则写 billboard shader
（见 §8）。朝向字段另用于地面贴合/光照。

### 5.2 追加

实例数组挂在段的 builder 上（内嵌 `array<sprite_item_t>`：vtable/数据指针/数量/容量）；
每次追加先 `reserve(1)` 再 `count++` 后拷 9 dword。**不是**过滤器（分配失败才会返回 false）。

### 5.3 颜色

- 噪声表：启动期确定性生成两张 256×256 float（`noise(x*0.5,z*0.5)` 与转置版本），按世界坐标取整查表。
- 光照：对 builder 的 lightmap patch 做双线性采样（patch 布局与 terrain lightmap 同源）。
- `v = round(255 × min(1, light × (0.5 + 0.35 × noise)))`，RGB=v，A=255。同一位置恒定；不随实例随机。

### 5.4 假阴影

`scheme.shadows == true` 且该 band 命中至少 1 个实例时，把 band 的 4 个角顶点标记进临时 mask；
两侧都处理完后，对 mask 中顶点把颜色 RGB 乘 **0.86**（alpha/normal/uv 不变）。`j==0` 时跳过 row0
（地形内缘）两个顶点，避免路面/路肩边缘变暗（原版行为）。这是**顶点颜色**阴影，不生成阴影贴图/几何。

## 6. Prefab / 路口植被

- 独立生成函数（与道路同构，共用模板查询/颜色/模型选择）：
  对每个 prefab 段、每个 PDD 节点槽 `slot=(nodeIndex+k) mod nodeCount`：
  `tree=prefab.terrain[slot].tree`；门控 `tree != 0xFFFF 且 quad>0 且 PDD 地形点数>1`。
- 轴与道路相反：**沿边行 = 该 slot 的 PDD 地形点数**，**跨断面列 = terrQuad+1**；
  band = `(rows-1) × (quad+1)` 个四边形，行距取 PDD 点折线，横向取 terrain profile 行。
- 裁剪、模板查询、y 插值、颜色、模型选择、假阴影与道路完全一致；`wrap_size` 同样来自 scheme。
- bus1：17 个槽（15 个 prefab origin），其中 3 个槽 PDD rows=0 → 不生成；合计约 **113 棵**。
- 原版道路生成器与 prefab 生成器是兄弟函数：道路调前者（全路两侧 / terrain-only 右侧），prefab 调后者。

## 7. 实例消费与渲染

1. 段构建完成后，实例数组交给世界管理器：逐实例取 `vegetation_model_t`（模型资源缓存），
   按模型材质找到/创建 **per-material `sprite_queue_t`**，把实例挂入队列；世界管理器持有所有队列。
2. 渲染按材质批处理 billboard；植被材质是镂空 alpha（`alpha_ref` 0.5），需要 alpha scissor / discard，
   并按原版 alpha 状态设置排序（`sort` 语义未确定，默认按材质队列绘制即可）。
3. 原版是**整图一次性构建**（无区块流式）；移植按区块流式生成时，注意每条 road/prefab 的生成是
   确定性的（固定种子 + 世界锚定模板），任意加载顺序结果一致。
4. 碰撞：`collide` 开关在该生成函数中未被读取，消费者未定位（§9）；移植初期可只做视觉，碰撞后补。

## 8. 移植实现（2026-10-19 已完成）

1. **数据层**（`src/core/`，引擎无关）
   - `src/core/fs/VegetationDefLoader.cs`：解析 `vegetation.def`（47 模型 / 31 方案，9 字段校验、模型越界回退、
     `true` 严格解析）；`VegetationDef`/`VegetationScheme` 见 `src/core/world/VegetationTypes.cs`。
   - 模型 PMD 由渲染层按路径懒加载并缓存，不在 def 解析期加载。
2. **生成层**（`src/core/world/`，引擎无关）
   - `Mt19937.cs`：标准 MT19937；`NextBelow(range) = high32(next*range)`；每 road/prefab 段以常量 221778 播种。
   - `VegetationPattern.cs`：**同分布重建**的 25×25 分层抖动模板（固定 seed；不取原版 625 点表），
     世界锚定 + 4 角 shift 查询，对角线切分三角形内测试并插值 y。
   - `VegetationPlanner.cs`：逐列 × 逐行带；3D 行距 → `[offMin, offMax]` 裁剪 → 模板查询 → 每点 1 次模型抽取；
     输出实例（世界坐标/法线/模型/灰阶）与假阴影 band 四边形。
   - 接入：`RoadMeshGenerator`（右→左顺序、两侧共用一个随机流，terrain-only 仅右）与
     `PrefabTerrainMeshBuilder`（每个 prefab 段一个随机流）。
3. **渲染层**（`src/world/`）
   - `VegetationRenderer.cs`：模型 mesh/材质静态缓存；每模型一个 `MultiMeshInstance3D`
     （实例变换=世界位置、custom data=灰阶、正对相机的 yaw-only billboard）；缺失模型 warn-once 跳过。
   - `shaders/vegetation_billboard.gdshader`：`skip_vertex_transform` 的 yaw-only billboard +
     alpha scissor 0.5；**朝向摄像机位置**（`INV_VIEW_MATRIX` 求相机世界位置，树→相机水平向量决定 yaw）：
     纯旋转视角时朝向不变，平移相机时才转向——与原版行为一致（作者确认）；**unshaded**（原版 sprite
     颜色已烘焙 lightmap×noise；Godot Forward+ 的 lit 路径在 `skip_vertex_transform` 下渲染为黑，见 §9）。
   - **精确点阵校准**：`BUSDRIVER_VEG_PATTERN_FILE=<txt>`（`VegetationPatternCalibration`）可在启动时
     从本地文本载入原版 625 点表（每行 `x z`），替换同分布重建模板；取值文件不入库。实测
     14,496 vs 重建 14,575 实例（差 0.5%），说明重建模板统计等价、剩余总量差来自数据侧面积估算。
   - **材质 tint**：`.mat` 的 `tint`（灌木/落叶/沙漠/雪树为 0.7，橡树/云杉绿树未定义）作为 albedo
     乘子折入 billboard 颜色（`MaterialConverter` 的 cutout 族未包含它）。
   - 假阴影：每个有植被的 band 一个黑色 14% 透明四边形（overlay），近似原版地形顶点色 ×0.86。
4. **验证**
   - 核心单测：`dotnet run --project tools/BusDriver.Smoke -- --vegetation-tests`
     （def 47/31、MT19937、625 点模板、合成 150 m 直路 scheme2：28 实例 = 连续密度期望 24 / 原版示例 26）。
   - 全图审计：`godot --headless scenes/dev/VegetationAudit.tscn`
     → `instances=14575 modelGroups=2166 shadowQuads=8478 roadSides=545 prefabSlots=14`，PASS
     （期望量级 8k–30k；数据侧按 `625·bandArea/wrap²` 估算 ≈16.4k，实现为估算的 **89%**）。
     分方案对照（实现 / 数据估算）：`oak5` 3138/3692、`spruce2_s` 2680/2881、`spruce2` 2085/2448、
     `oak1` 1518/1606、`oak2` 1269/1425、`spruce3_far_s` 860/986、`spruce1_s` 701/819、
     `oak4-near` 516/545、`oak3-near` 377/377、`oak3-far` 362/390、`oak5-garden` 272/268……
     比例在各方案上一致（不是某个方案缺失），差异主要来自**数据侧估算用 3D 行距宽度 × tangent**
     （坡地会高估面积），而模板实际命中按 XZ 投影面积；另有同分布重建模板的离散实现差异。
   - 视觉（当前 Godot 4.8 beta1）：`& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . scenes/dev/VegetationRenderTest.tscn`
     （`BUSDRIVER_VEG_CAPTURE=...png`）验证 6 个模型族的 billboard 朝向/图集/镂空/tint/假阴影；
     `WorldLoadTest.tscn` + `BUS_DRIVER_DEBUG_CAMERA_POS/TARGET` + `BUS_DRIVER_DEBUG_CAPTURE` 做地图内定点截图
     （oak1 林地、城市花园、东侧雪区三处已验收；见 `artifacts/vegetation/`）。

## 9. 未决问题 / 已知偏差

1. `variation` / `collide` / `sort` 三个 bool 的运行时消费者未定位（生成函数只读 `shadows`）；
   `collide` 碰撞路径、`sort` 绘制排序均未实现。
2. `sprite_item_t +0x20` 在生成期恒 0，消费端改写为队列指针；是否存在其他运行时含义未知。
3. 模板 625 点默认采用**同分布重建**；可用 `BUSDRIVER_VEG_PATTERN_FILE` 载入原版精确表做逐点校准
   （实测总数差 <1%；取值数据不入库）。
4. 实例遍历顺序（原版 BVH 构建/查询顺序）未复刻：模型分配是确定的但“哪棵树用哪个模型”与原版不同，
   分布均匀性不受影响。
5. 颜色：移植 tint = 位置噪声 `round(255*clamp(0.5+0.35*noise))` × `.mat tint`（若有），
   未乘地形 lightmap（原版 = lightmap × noise）；lightmap patch 数据未接入。
6. 渲染用 unshaded（见 §8）；原版为受光 alpha 镂空材质，画面对照时可能要补一个方向光近似。
7. prefab 是否与道路共用同一张模板（现假设共用；prefab 仅占 0.7%）。
8. 相邻 band 边界上的模板点可能被两个 band 同时命中（原版无去重），移植保留同行为。

## 10. 复现与数据

- `base/def/world/vegetation.def`：47 模型 / 31 方案；`base/model/vegetation/**`：资产。
- `base/map/bus1.mbd`：846 个 tree 道路侧 + 17 个 prefab 槽；其中 14 个 prefab 槽实际生成植被（其余被 planner 跳过：无有效 scheme 或地形行数为 0，见 `VegetationBuildStats.PrefabSlots`）；19 方案被使用。
- 每方案/每道路的几何输入（N、terrQuad、row 距离、band 行、面积、期望实例数）已由独立探针逐条算出，
  可作为单测数据；原始统计与模型清单保存在本地分析资料中，不入库。
- 测速/回归入口：`tools/BusDriver.Smoke -- --vegetation-tests`、
  `scenes/dev/VegetationAudit.tscn`（全图计数）、`scenes/dev/VegetationRenderTest.tscn`（渲染自检）。
