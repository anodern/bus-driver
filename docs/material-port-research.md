# Bus Driver 材质风格 → Godot 移植研究（结论与实施方案）

> 版本说明（2026-10-24）：当前工程已升级为 Godot 4.8 beta1 / .NET 10。下列专项研究中的 Godot 4.6/4.6.3 能力核对和测量是历史依据，升级后的 shader 行为与画面仍以 4.8 复测为准。

> 问题：原版 `base/effect/` 是 shader 所在地、`.mat` 引用对应 shader；这套 2007 年的材质风格如何移植到 Godot？
> 如果要求兼容 Godot 的光照、反射、PBR，能否实现？
>
> 本文是结论汇总。细节证据见同目录下的 5 份专项文档：
> [`01-effect-format.md`](material-research/01-effect-format.md)（效果/材质/光照数据格式）、
> [`02-world-shading.md`](material-research/02-world-shading.md)（通用 `dry*` 族数学）、
> [`03-bus-shading.md`](material-research/03-bus-shading.md)（车辆/建筑族数学与光照公式）、
> [`04-godot-capabilities.md`](material-research/04-godot-capabilities.md)（Godot 4.6 历史能力矩阵与集成点，当前工程为 4.8）、
> [`05-pbr-conversion.md`](material-research/05-pbr-conversion.md)（PBR 逐族转换规则与裁决）。
> 文中 `01 §x`… 即指向这些文档的小节；`❓` = 数据中无法唯一确定、需后续标定。

---

## 0. 直接回答：能否实现？

**能实现，但必须分档；"兼容 Godot 光照/反射/PBR"与"逐像素复刻原版观感"不可兼得。**

| 诉求 | 结论 | 说明 |
|---|---|---|
| 把 `.mat` 的材质风格（贴图、着色、反射、雾、混合）搬到 Godot | ✅ 可行 | 数据侧可解析率 3540/3550（99.7%），现代路径语义完整可重建 |
| 接入 Godot 光照（方向光/聚光灯/阴影/SDFGI/SSAO/SSR） | ✅ 可行 | 原版光照极简（1 方向太阳 + 1 车辆聚光灯），映射到 `DirectionalLight3D`/`SpotLight3D` 代价低 |
| 接入 Godot 反射探针/天空 IBL | ✅/🟡 | 用 Godot 反射则观感偏现代；要保留原版"常量色 × 立方图加法反射"须自建 `Cubemap` + 自定义 shader |
| PBR 材质（albedo/roughness/metallic/specular/emission） | ✅ 可行（近似） | 原版参数可量化换算（shininess→roughness 等），但原版不是物理能量模型，需标定 |
| 原版观感逐像素一致 | ❌ 不可行 | 逐顶点光照、2× 过亮+clamp、固定功能混合、常量色×立方反射、gamma 空间，四道鸿沟 |
| 精确复刻观感（作为可选 Classic 模式） | ✅ 可行 | `unshaded` + 手写原版公式 + 全局 uniform + 6 面 Cubemap；代价是放弃 Godot 光照/阴影/探针 |
| 精确还原 `tintadd`/`zfill`/`zgreater`/`zeq`/`sub`/`mult2` 混合 | ❌/🟡 | Godot 无任意 blend factor/color write mask/depth equal；只能 next_pass、屏幕纹理、Decal 节点近似 |
| 性能 | ✅ | 材质与几何数量不变；变体 shader 约 14 个族，缓存可控 |

**推荐路线**：默认 `Modern` 档走 **Tier A+**（Godot 负责光照/阴影/探针/天空/后处理 + 自定义 gdshader 保留原版特有项），`Classic` 档保留 **Tier B**（legacy-faithful）作为观感验收/复古模式。两者共用同一份材质数据层（`MaterialSpec`/`EffectLibrary`），只在 shader 选择与少量 uniform 上分叉。

**数据优先级（实测）**：`base/` 有 3550 个 `.mat`、93 个效果名，但扫描全部 1262 个 `.pmd/.pmg/.pmc` 后发现**只有 879 个材质（2543 处引用）真的被模型使用**，集中在约 19 个效果族（`05 §3.9`）。其中 405 个 `bus.paint.dif_mask…` 车漆材质、66 个 tintadd 玻璃材质**零模型引用，且基色/gloss 槽贴图缺失**（反射立方槽仍在），属于其他 SCS 作品遗留数据，默认不移植。移植顺序应按"实际引用量"而非"库内数量"。

---

## 1. 原版材质系统结构（事实基础）

### 1.1 数据链路

```
.mat  材质实例：效果名 + texture[i]（.tobj）+ diffuse/specular/shininess/tint/env_factor/aux/queue_bias
 └→ .rfx 效果定义（effect "bus.dif_spec.add.env"）
      └→ technique{predicate.path}  10 个路径：arb/arb1（固定功能）、arb2/nv1x/nv2x/nv3x/nv4x/r2xx/sm2x/sm3x（可编程）
           └→ pass{ state_setup(.rs), texture_setup(.ts), vertex_setup, fragment_setup }
                 ├→ .rs：depth/cull/blend/alpha 状态（138 文件、101 种组合）
                 ├→ .ts：material.texture[i] → texture_base/over/mask/spec/reflection/attenuation
                 └→ 着色程序（文本可读：.vgl/.fgl/.vp/.fp/.nvrc/.nvfp/.atifs；二进制：.vso/.pso）
全局：base/def/sun_data.def（37 个太阳：ambient/diffuse/specular/environment/方向/昼夜）
      base/def/sky_data.def（14 个天空：side/top 贴图/雾色/雾密度/雨雪）
      base/effect/bus/defaults.sii（7 个参数包：camera/model/fog/scene_light/truck_light/paint/texcoord）
```

几个关键事实（`01`）：
- `.mat` 的 `material` 名字带 `.fx` 后缀，效果名不带；解析 = 去 `.fx` 查 `base/effect/**/<name>.rfx`；另有 4 条别名（`bus.sign→dry.sign`、`bus.flare→dry.vcol.tex.fog.add`、`bus.none→dry.none`、`ui→ui.over`），`wos.*/eut.*` 用 `bus.` 前缀可 100% 命中（`01 §7`）。
- 每个 `.rfx` 固定 10 个 technique（10 个渲染路径），现代路径与固定功能路径**数学一致、pass 数可能不同**。移植只应取现代路径（建议 `arb2`，可读性最好；`sm3x` 为其 DX9 等价物）。
- **现代路径只有 4 个效果需要 2 pass**：`dif.a.asmooth`、`flat.dif.a.asmooth`、`dif_opac.add.env`、`none_spec.add.env.tintadd`；其余（含 `add.env`、`paint`）在现代路径已合并为单 pass（`03 §2`）。
- `flags` 是效果生成器的特性标签（随 render.class 私有），**不驱动渲染状态**，解析后存起来即可（`01 §2.3`、`02 §1.4`）。

### 1.2 当前仓库现状与缺口

现有管线（`src/materials/MatMaterialFactory.cs` + `shaders/*.gdshader`）只做了"按效果名启发式分类 → albedo + 部分 normal + alpha scissor"，与原版数据的差距是结构性的（`04 §1`）：

| 缺口 | 影响 |
|---|---|
| 顶点色从未写入网格（`PmgMeshBuilder` 不输出 `ArrayType.Color`，但 2450/2450 网格都有 COLOR0） | 世界/车辆明暗、`weight` 双纹理混合、玻璃透明度全错 |
| 未解析 `normalmap[i]`、`aux[i]`、`queue_bias`、`alpha_ref`、`texture_name[i]`、`matter` | 法线/UV 缩放/排序/裁剪阈值/纹理语义丢失 |
| 六面 `.tobj` 只读第一面 | 车辆/玻璃/水面反射只有单张 2D 图，无法采样 Cubemap |
| 无 `.rs` 状态体系 | 6 种混合模式、4 种深度函数、alpha test 全部丢失 |
| 无按效果族的 shader，只有 4 个"大锅"shader | 无法表达 `add.env`/`dif_lum`/`weight`/`paint`/`decal` 差异 |
| `sun_data.def`/`sky_data.def` 未接入（固定 `OutdoorSceneLighting` 太阳） | 昼夜/雾/天空反射不随 `sun_idx/sky_idx` 变化 |
| 解析器 bug：`shininess` 用 `long.Parse`（数据里有 `4.0001` 会抛异常） | 个别材质加载失败 |

---

## 2. 原版"材质风格"到底是什么（定量）

### 2.1 光照：1 方向光 + 1 车辆聚光灯，逐顶点 Blinn-Phong

所有车辆/建筑/地形/道路材质（`bus.*` 族）共用同一段顶点光照（`03 §4`，逐条 ARB 指令核对）：

```
P_es = MV·p ;  N = MV 3×3 · n（未归一化、无逆转置）
L_s  = -sun.es_direction ;  H_s = normalize((0,0,1) - sun.es_direction)
L_t  = truck.es_position - P_es ;  d = |L_t| ;  L̂_t = L_t/d ;  H_t = normalize(L̂_t + (0,0,1))
spot = max(dot(-L̂_t, truck.es_direction), 0)^truck.spot_exponent
att  = truck.attenuation.x + truck.attenuation.y·d + truck.attenuation.z·d²

D = COLOR0.rgb · ( sun.ambient + sun.diffuse·max(N·L_s,0)
                 + (spot/att)·( truck.ambient + truck.diffuse·max(N·L̂_t,0) ) )
S = sun.specular·pow(N·H_s, shininess) + (spot/att)·truck.specular·pow(N·H_t, shininess)
```

像素阶段（按族略有差异，`03 §5.1`）：

```
color = 2·D·tex + [tex.a]·S + [envTerm]                  // 2× 过亮合成系数
fog   = exp(-(fog_density·d_view)²)                      // d_view = -z_es
final = mix(fog_color, color, fog)                       // α = COLOR0.a · tex.a
```

要点：
- **`2×` 是关键风格系数**：`.fgl` 写 `result = 2*primary*tex[0]`、`.nvrc` 写 `scale_by_two()`、ARB 汇编里是常数 2。静态网格的顶点色中灰 `0x7F`（0.5）正好被 `2×` 抵消 → 默认网格净亮度 ≈1。
- 太阳与车灯颜色来自 `sun_data.def`，材质 `ambient/diffuse/specular/shininess` 由引擎调制进这些常量（强推断，`03 §3.3`）；可编程 shader 里**没有**材质光常量（`01 §9`）。
- `sun_data.def` 的 diffuse/specular/environment 允许 >255（overbright，实测 diffuse 最大 409、environment 最大 331）。这不是笔误，是 2007 年"过亮后 clamp"的观感来源。

### 2.2 雾

`fog_vis = exp(-(density·d)²)`，`d = -z_view`，`fog_color = sky_data 的雾色/255`，`density` = `sky_data.def` 的雾密度（0.0010–0.0140）；程序里 `1.4423828 ≈ 1/ln2` 只是把 `exp` 写成 `exp2`（`02 §2.3`、`03 §5.2`）。注意它是**平方指数**，与 Godot 的 `FOG_MODE_EXPONENTIAL` 形状不同，不能只调密度等价。

### 2.3 环境反射：两套"常量色 × 立方图"加法项

| 族 | 公式 | 数据 |
|---|---|---|
| `dif_spec.add.env`（车身零件/建筑，178+169 引用） | `env = fresnel · tex.a · environment.rgb · cube(R)`，`fresnel = sat((1-N·R)·w + z)`（w/z 数值未在数据中 ❓） | `texture[1]` = 6 面 `vehicle_reflection.tobj` |
| `dif_mask.add.spec.add.env`（车漆） | `painted = base·paint_color`；`mix = lerp(base, painted, base.a)`；`color = 2·(D·mix + gloss.a·S) + gloss.a·environment·cube` | `texture[1]` = gloss 图（只用 α），`texture[2]` = 反射立方 |

`environment` 来自 `sun_data.def` 的 environment 列 × 材质 `env_factor`（39 个材质）。这是**加法项**，不参与 `2×`，且叠加在雾之前。

### 2.4 自发光与 alpha 语义（不能一律当透明处理）

- `dif_lum`（夜间亮窗，267 材质）：`final = mix(2·D·tex + S, tex.rgb, tex.a)` —— 贴图 α 是**亮度掩码**，α=1 的像素颜色不受光（自发光），α=0 正常受光。
- `dif`/`dif_spec`：α = `COLOR0.a · tex.a`，普通透明度。
- `paint/mask` 族的 gloss 图 α = 高光/反射遮罩。
- `a` 后缀 = alpha test（`gequal 0.05`）；`asmooth` = 两遍 alpha 阈值 0.9/0.05 做树叶边缘。

### 2.5 世界几何分两类，不能混为一谈

| 类别 | 效果 | 是否动态光照 | 顶点色语义 |
|---|---|---|---|
| 地形/道路/建筑/车辆（世界主体） | `bus.dif_spec.weight*`、`bus.building.*`、`bus.dif_spec*`、`bus.dif*`、`bus.dif_lum*` | ✅ 有（太阳+车灯逐顶点） | `COLOR0 × 光照`，中灰 0.5 被 2× 抵消 |
| 贴花/招牌/光晕/阴影/UI/地图 | `dry_tex`/`dry_vcol`/`dry_vcol_tex`（含 `bus.sign`/`bus.flare` 别名）、`ui` | ❌ 无（unshaded） | COLOR0 **就是**烘焙光/颜色，公式 `tex×COLOR0` |

⚠️ 这是移植时的关键分界（`02 §5`）：给 `dry*` 开 PBR 光照会"双倍光照"；给建筑用 unshaded 会丢失昼夜变化。实测：`material/terrain` 32/34、`material/road` 41/49 用 `bus.dif_spec.weight*`，没有一个是 `dry.*`；`dry.*` 的 24 个直接引用全部落在贴花/UI/编辑器材质上。

### 2.6 混合/深度/alpha 状态体系

`.rs` 共 101 种状态组合，等价于 D3D 固定功能状态（`01 §4`）：

| 后缀 | src/dst | 方程 |
|---|---|---|
| `over` | src_alpha / one_minus_src_alpha | `Cs·As + Cd·(1-As)` |
| `add` | src_alpha / one | `Cs·As + Cd` |
| `mult` | dst_color / zero | `Cs·Cd` |
| `mult2` | dst_color / src_color | `2·Cs·Cd` |
| `sub` | zero / one_minus_src_color | `Cd·(1-Cs)` |
| `tintadd` | src_alpha / const_color | `Cs·As + Cd·K`（K = 材质 tint，玻璃） |
| `decal` | 无混合 + depth offset | 贴地叠加 |
| `zfill`/`zgreater`/`zless`/`zeq` | 颜色写关 / depth always / greater / equal | 深度预填、投影贴花 |
| `a` / `asmooth` | alpha gequal 0.05（asmooth 0.9+0.05） | 镂空/平滑边缘 |

### 2.7 数据分布（决定转换参数怎么定）

- `shininess`：100×1747、4×663、16×136、1×97、50×71、…（39 个值；有小数 `4.0001`）。
- `specular` 非零 1733/2955（58.7%）——多数 `bus.dif` 为 0（原版本意就是无高光）。
- `tint` 2427、`tint_opacity` 112（99 个是玻璃 tintadd）、`env_factor` 39、`normalmap[0]` 仅 2、`queue_bias` 18、`texture_name[i]` 23、`aux[]` 191。
- 纹理语义（`.ts`）：`texture_base`/`texture_over`/`texture_mask`/`texture_spec`/`texture_reflection`/`texture_attenuation` 按槽位绑定。

---

## 3. 为什么"兼容 PBR"与"逐像素复刻"不能同时成立

| 鸿沟 | 原版 | Godot PBR | 后果 |
|---|---|---|---|
| 光照计算域 | 逐顶点（`.vp` 里算完，插值到片元） | 逐像素 GGX/`light()` | 高光形状/大小不同；Tier A 只能用 roughness 下限补偿 |
| 能量语义 | `2×` + 过亮(>255) + 固定功能 clamp + gamma 空间 | 线性 HDR + 能量守恒 + tonemap | "亮而不爆"的曲线不同，只能整体曝光标定，不能逐材质修 |
| 环境反射 | 常量色 × 预烘焙立方图直接**加法**，不参与光照 | 探针/天空 IBL/SSR，能量守恒镜面 | 同时开会双计反射；只留一边则观感偏离 |
| 固定混合/状态 | 任意 blend factor（`const_color`）、颜色写掩码、depth greater/equal、polygon offset | 只有固定 `render_mode` 组合 | `tintadd`/`zfill`/`zgreater`/`zeq` 无法硬件等价 |
| 顶点色 | 烘焙在 COLOR0 里的调制/光照 | PBR 的 albedo/AO 语义 | 直接乘会暗 2×（中灰 0.5）；不乘则丢失 376 个有渐变网格的细节 |

因此本研究的结论不是"选一个折中"，而是**同一份数据、两套 shader 档位**：

- **Tier A+（默认 Modern）**：Godot 光照/阴影/探针/天空/后处理全部启用，原版特有项用自定义 gdshader 保留 —— 回答"兼容 Godot 光照/反射/PBR"。
- **Tier B（Classic）**：`unshaded` + 手写原版公式 + 全局 uniform —— 回答"复刻原版观感/做 A-B 验收"。
- **Tier C**：Tier A 的可选项集合（C1–C8，见 §4.4），可逐项开关，不是独立管线。

---

## 4. 实施方案

### 4.1 架构（数据层 / 转换层 / 渲染层）

```
base/ 数据                          新增/改造（C#）                        渲染产物
.mat/.tobj/.rfx/.rs/.ts   →  MatFile(补字段) + TobjFile(6面)      →
sun_data/sky_data.def     →  SunDef/SkyDef 解析器                  →
                          →  MaterialSpec（纯数据：族/状态/纹理/参数，core 层无 Godot）
                          →  EffectLibrary/EffectFamily（效果名→族/变体）
                          →  MaterialConverter（MaterialSpec+Profile → Material）
                          →  MaterialCache / CubemapLibrary / TextureCache(sRGB)
                          →  SunSkyProfile / MaterialGlobals（global uniforms）
                                                                       → 14 个 family gdshader + next_pass
                                                                       → 灯光/环境/雾由 Godot 负责（Tier A）
```

关键决策：**解析 `.rfx` 只在需要时做（离线工具/调试面板）**，运行期使用"效果名→族/变体"的规则表即可（2891 直接命中 + 463 别名 + 186 前缀 = 3540/3550，另 10 个兜底，`01 §7`）。`flags` 不作为渲染依据。

### 4.2 Tier A+（默认）：PBR 映射 + 原版附加项

光照/环境映射（`05 §3.1`）：

```csharp
// sun_data/sky_data → DirectionalLight3D + WorldEnvironment
float peak = max(sun.Diffuse);                       // 允许 >255
light.LightColor = new Color(sun.Diffuse.x/peak, sun.Diffuse.y/peak, sun.Diffuse.z/peak);
light.LightEnergy = peak / 255f;                     // 过亮折成 energy（线性等价，不再乘 2）
env.AmbientLightSource = Color; env.AmbientLightColor = sun.Ambient/255;
env.FogLightColor = sky.FogColor/255;                // 雾用 shader FOG 覆写更精确（见 C2）
// 方向：sun_data 的方向向量 → DirectionalLight3D 的 -Z（符号需一次标定 ❓）
```

PBR 参数换算（数据可直接算，`05 §3.2–3.5`）：

| 原版 | 换算 | 依据/备注 |
|---|---|---|
| `shininess` → `ROUGHNESS` | `r = clamp(sqrt(2/(n+2)), 0.15, 0.95)`；`specular≈0` 的族直接 0.85–0.9 | Blinn-Phong→GGX 标准近似；n=1→0.85, 4→0.61, 16→0.36, 50→0.23, 100→0.17 |
| `specular` → `SPECULAR` | `SPECULAR = clamp(luminance(mat.specular),0,1)`；<0.02 取 0 | Godot 的 SPECULAR 缩放电介质 F0（0.5≈0.04）；原版 >1 的增亮必须压缩 |
| `METALLIC` | 恒 0（原版无金属概念，金属感来自 add.env 加法项） | |
| `diffuse` → albedo tint | 仅当 ≠(1,1,1) 时乘入 | 数据 93% 为 1 |
| `ambient` | **忽略，绝不当环境光** | 原版环境光来自 sun_data；`.mat ambient` 几乎恒为 1 |
| 顶点色 | `ALBEDO *= clamp(2·COLOR.rgb, 0, 1)`；`weight` 族用 `COLOR.a` 作双纹理混合权重；`dry*` unshaded 直接 `tex×COLOR` | 2× 与中灰 0.5 抵消；丢弃会错 487 个材质 |
| `dif_lum` 的贴图 α | `ALBEDO = tex·(1-lum)`，`EMISSION = tex·lum·2` | α 是亮度掩码，不是透明度 |
| `add.env` 立方项 | `EMISSION += env_color · texture(cube, R).rgb · mask`；`env_color = sun.environment/255 × env_factor`；mask = gloss 图 α（paint）或 Schlick Fresnel（add.env） | 这是保留原版反射观感的最佳挂载点；与 Godot 探针/SSR 二选一，避免双计 |
| `tint/tint_opacity` | 玻璃：`ALBEDO=tint.rgb`、`ALPHA=tint_opacity`；其它族作 albedo 乘子 | |
| `queue_bias` | `render_priority = clamp(round(queue_bias·k), -128, 127)` | 18 个 decal/投影材质 |
| `alpha_ref` | `ALPHA_SCISSOR_THRESHOLD` | 0.05（`.a`）、0.5（植被） |
| 混合模式 | over→`blend_mix`、add→`blend_add`、mult→`blend_mul`、sub→黑 albedo+alpha 近似、tintadd→`next_pass` 双 pass（C6） | `05 §5` |
| 雾 | `FOG = 1 - exp2(-(density·d)²·1.4427)`（写片元 `FOG` 内建，`render_mode fog_disabled` 或 Environment 兜底） | 精确平方指数雾；`FOG` 符号需标定 ❓ |

按族策略（模型引用量 top 19，覆盖 94.4%，`05 §3.9`）：

| # | 效果族 | 引用 | Tier A shader 变体 | 特别处理 |
|---:|---|---:|---|---|
| 1 | `bus.dif_spec.weight` | 418 | `pbr_dif_spec` | shininess=1 → r≈0.85（哑光路面） |
| 2 | `bus.dif` | 319 | `pbr_dif` | 92% specular=0 → SPECULAR=0 |
| 3 | `bus.dif.a.decal.over` | 251 | `pbr_dif` + decal | alpha scissor 0.05、不写深度、depth bias、over |
| 4 | `bus.dif_spec` | 223 | `pbr_dif_spec` | 逐顶点高光形状只能近似 |
| 5 | `bus.dif_lum` | 219 | `pbr_dif_lum` | 亮窗自发光拆分 |
| 6 | `bus.dif_spec.add.env` | 178 | `pbr_dif_spec_env` | +Cubemap EMISSION 项 |
| 7 | `bus.building.add.env.day` | 169 | `pbr_building_env` | 昼夜由 sun_data.night 切换 |
| 8 | `bus.dif_spec.weight.tg0` | 158 | `pbr_dif_spec_tg` | `aux[0]` 平面 UV（5×5/10×10/20×20） |
| 9 | `bus.none_spec.add.env.tintadd` | 92 | `pbr_glass_tintadd` | 玻璃：tint+tint_opacity+反射加法 |
| 10 | `bus.sign`（→`dry.sign`） | 80 | `unlit_vcol_tex` | unshaded、tex×COLOR、scissor；50 个材质纹理缺失需占位（`/model/sign/overlay` 目录不在 base 内） |
| 11 | `bus.dif_spec.weight.weight…tg1` | 70 | `pbr_weight2` | `mix(tex0,tex1,COLOR.a)` 双地形纹理 |
| 12 | `bus.dif.a.asmooth` | 50 | `pbr_dif` + asmooth | alpha_to_coverage 或两 pass |
| 13 | `bus.paint.dif_spec.add.env` | 30 | `pbr_dif_spec_env` + paint | `paint_color` 涂装 |
| 14 | `bus.dif_lum.a` | 29 | `pbr_dif_lum` + scissor | 同 5 |
| 15 | `bus.flat.dif.a` | 29 | `pbr_flat_dif` | 原版法线退化为常数 (0,1,0) |
| 16 | `bus.dif.a` | 26 | `pbr_dif` + scissor | |
| 17 | `bus.flare`（→`dry.vcol.tex.fog.add`） | 24 | `unlit_vcol_tex_add` | blend_add、HDR 下加色偏色需标定 |
| 18 | `bus.dif.decal.over` | 18 | `pbr_dif` + decal | |
| 19 | `dry.vcol.tex.fog.decal.sub` | 18 | `unlit_vcol_tex`（sub） | 黑 albedo + `ALPHA=源亮度`，灰度源下精确 |
| — | 其余长尾（≈142） | 5.6% | 上述变体 + add/over 开关 | |
| — | 不移植：`bus.paint.dif_mask…`(405)、`bus.dif_spec.add.env.tintadd`(66)、`wos.*`(177+) | 0 | — | 零引用 + 贴图缺失，mod 提供纹理时再启用 |

**两个关键子问题的答案**：
1. `.mat` 的 `ambient/diffuse/specular/shininess` 在可编程路径中不是光照能量（shader 常量表里没有它们，`01 §9`）。Tier A 只把它们当材质参数（specular→SPECULAR、shininess→ROUGHNESS、diffuse→albedo tint），`ambient` 必须忽略；Tier B 才按"引擎把 .mat 乘进光源常量"的强推断处理（`05 §3.4`）。
2. 顶点色默认作为**归一化 albedo 乘子** `clamp(2·COLOR)`，`weight` 族用 `COLOR.a` 作混合权重；AO 模式只作为可选开关，绝不能全局丢弃（否则贴花/招牌/光晕 487 个材质全错）（`05 §3.5`）。

### 4.3 Tier B（Classic / legacy-faithful）

- `shader_type spatial; render_mode unshaded, cull_back;`
- `vertex()` 内逐项复刻 §2.1 的光照、反射向量、fog_coord；`fragment()` 只做 `2·D·tex + tex.a·S + envTerm` 与雾覆写；
- 所有场景级参数走 **global uniforms**：`u_sun_*`、`u_truck_*`（位置/方向/spot_exp/attenuation/三色，数值原版由引擎逐帧注入、不在数据内 ❓）、`u_environment`、`u_fog_*`、`u_paint_color`、`u_fresnel`；每材质参数走普通 uniform；
- 立方反射：6 面 `.tobj` → `Cubemap`（面序需标定 ❓）；
- 2 pass：`tintadd`、`asmooth` 用 `next_pass`（顺序不保证紧跟，需统一 `render_priority`）。

**互斥项**：实时阴影、`light()`、反射探针/SSR、SDFGI/SSAO 全部失效（`unshaded` 不参与光照）；tonemap/Glow/MSAA 仍可用。工作量约 9–13 人日（`05 §4.4`）。定位：A-B 标定参考渲染器 + 复古模式，不作默认。

### 4.4 Tier C：可叠加的原版附加项

| # | 项 | 实现 | 保留程度 |
|---|---|---|---|
| C1 | 顶点色归一化乘子 | `ALBEDO *= clamp(2·COLOR.rgb,0,1)`；`COLOR.a` 按族 | ✅ |
| C2 | exp² 雾覆写 | 片元 `FOG = 1-exp2(-(density·d)²·1.4427)` | ✅（符号待标定） |
| C3 | legacy 立方加法反射 | `EMISSION += env_color·cube·mask` | 🟡（Fresnel 常数未知） |
| C4 | dif_lum 自发光拆分 | `ALBEDO=tex(1-lum)`、`EMISSION=tex·lum·2` | 🟡（原式是 mix） |
| C5 | decal 深度/排序 | `depth_draw_never` + NDC `POSITION` 偏移 + `render_priority` | 🟡（无 slope-scale offset） |
| C6 | tintadd 玻璃双 pass | pass1 `blend_mul`(ALBEDO=tint) + pass2 `blend_add`(env) | 🟡（`next_pass` 顺序） |
| C7 | asmooth 两 pass | 0.9 写深度 + 0.05 over | 🟡 |
| C8 | 2× 亮度折入校准 | 顶点色 ×2 抵消 + 曝光/tonemap 标定 | 🟡 |

### 4.5 不可精确项（Godot 限制）与最佳近似

| 项 | 原版语义 | Godot 最佳近似 | 判定 |
|---|---|---|---|
| `tintadd`（dst=const_color） | `Cs·As + Cd·K` | `next_pass` 双 pass 或 over 近似 | 🟡 不能精确 |
| `zfill`（只写深度） | 颜色写掩码全关 | `depth_prepass_alpha` 拼接 | ❌/🟡（仅 2 个 showroom 材质，可不移植） |
| `zgreater`/`zeq` | depth greater / equal | `depth_test_inverted` / Decal 节点 + 偏移 | 🟡/❌ |
| `sub` | `Cd·(1-Cs)` | 黑 albedo + `ALPHA=灰度` + `blend_mix`（灰度源精确） | ✅灰度/🟡彩色 |
| `mult2` | `2·Cs·Cd` | `blend_mul` + HDR 预乘 2 | 🟡（需 HDR） |
| 逐顶点光照/高光 | 顶点算完插值 | 逐像素 PBR + roughness 下限 | ❌（仅 Tier B） |
| polygon offset | 斜率缩放深度偏移 | NDC 深度偏移/顶点推法线 | 🟡 |
| 2× 过亮 + clamp | 固定功能观感 | 折入顶点色归一化 + 曝光标定 | 🟡 |

---

## 5. 可行性裁决表（逐需求）

| 需求 | 判定 | 原因 / 代价 |
|---|---|---|
| Godot 方向光 + 实时阴影 + SSAO/SDFGI | ✅ Tier A | 标准 PBR 路径；阴影形状由 Godot 决定 |
| 37 个太阳预设 / 14 个天空 / 昼夜切换 | ✅ | `sun_data/sky_data` 逐列映射；>255 用 energy 吸收 |
| 车辆聚光灯 | 🟡 | `SpotLight3D` 可表达，但衰减曲线（`k0+k1d+k2d²`）无直接对应、原版常量不在数据内 |
| 反射探针 / SSR / 天空 IBL | ✅ Tier A | 现代反射观感；与原版"预烘焙立方"内容不同 |
| 原版立方加法反射 | 🟡 Tier C | 自建 Cubemap + EMISSION；面序/Fresnel 需标定 |
| PBR 参数换算 | ✅（近似） | 换算规则见 §4.2；能量模型差异无法消除 |
| 雾 | 🟡/✅ | Environment 雾形状不同；写 `FOG` 可精确 |
| 多纹理 `weight`/`paint`/`mask` | ✅ 自定义 shader | 通道语义/UV 生成需实测 |
| dif_lum 自发光 | 🟡 | 拆 ALBEDO+EMISSION，原式 mix 不可精确 |
| decal / 投影贴花 | 🟡 | depth bias + priority；投影用 Decal 节点 |
| tintadd 玻璃 / zfill / zgreater / zeq | 🟡/❌ | 见 §4.5 |
| 与原版逐像素一致 | ❌ | §3 四道鸿沟 |
| 性能 | ✅ | 变体约 14 个族；透明 next_pass 占比 <5% |

---

## 6. 实施路线（P0 → P2）

| 阶段 | 内容 | 模型引用覆盖 | 交付/验收 |
|---|---|---|---|
| **P0** 4–6 人日 | 数据层（`MatFile` 补字段、`TobjFile` 6 面、`PmgMeshBuilder` 输出 COLOR、`SunDef/SkyDef`、`MaterialSpec/EffectFamily`）+ Tier A 顶层 6 族 shader（dif/dif_spec/dif_spec_env/dif_lum/building_env/weight）+ `SunSkyProfile` + 雾覆写 + `MaterialProbe.tscn`（每族一行网格，非 headless 收集 `SHADER ERROR`） | **60.0%** | 白天/夜晚 A/B 截图；灰卡色彩标定（先做，最大风险）；shader 零编译错误 |
| **P1** 5–8 人日 | 其余 13 族（decal/over、weight/tg、glass 近似、sign/unlit、asmooth、paint、flat、flare、sub 阴影）+ `MaterialCache` + 缺失纹理占位 + 六面 Cubemap | **94.4%** | 每族一张 1024×576 截图 + 材质覆盖率报表 |
| **P2** 5–8 人日 | legacy 立方（C3）、tintadd 精确双 pass（C6）、water/sky/projection/light、normalmap（2 材质）、Tier B 全套、未引用族清理 | +长尾 5.6% | 六方向立方标定图；Tier A/B 并排评审 |

**关键改造清单**（`04 §5`、`05 §7.1`）：
`src/core/fs/MatFile.cs`（补 `normalmap/aux/queue_bias/alpha_ref/texture_name/matter`，`shininess` 改 float）、`src/core/fs/TobjFile.cs`（6 面记录）、新增 `src/core/fs/MaterialSpec.cs`、`EffectLibrary`/`EffectFamily`、`src/materials/MaterialConverter.cs`、`MaterialCache`、`src/textures/CubemapLibrary.cs`、`src/loaders/PmgMeshBuilder.cs`（`ArrayType.Color`，法线材质 `regen_normal_maps()`）、`src/world/OutdoorSceneLighting.cs` → `SunSkyProfile`（按任务/天气切换）、`shaders/include/*.gdshaderinc` + `shaders/families/*.gdshader`（约 14 个）+ `shaders/legacy/*`。

**最大风险（按优先级）**：
1. **色彩管线**（sRGB/tonemap/曝光）：运行期 DDS→`ImageTexture` 的 sRGB 处理未实测 ❓；Forward+ 线性 + AgX 会让所有颜色换算失效 → P0 第一步先做 MaterialProbe + 灰卡 + `sun0/sun12` 两预设标定。
2. **2× 与顶点色中灰 0.5 的抵消关系**处理错 → 整车亮度差 2 倍。
3. legacy 立方与 Godot 探针/SSR 同时开会双计反射 → 全局三值开关 `legacy_env_mode = {Off, Cube, ProbeOnly}`。
4. `next_pass` 排序不保证紧跟 → 玻璃/树叶重叠闪烁。
5. 纹理缺失（1954/5677 处引用在 `base/` 中不存在，多为 `/vehicle/truck`、`/model/sign` 等遗留目录）→ 占位纹理策略。

**验收标准**：模型引用材质覆盖率 ≥99.5%、零 `SHADER ERROR`、昼/黄昏/夜/雨 4 张同机位 A/B 截图、雾三点（50/200/800m）误差 <1%、18% 灰卡线性误差 <5%、同机位 GPU 帧 ≤16.6ms、`dotnet run --project tools/BusDriver.Smoke` 通过（`MaterialSpec` 必须保持 core 层无 Godot 依赖）。

---

## 7. 未解问题（需专项实测/标定）

1. **sRGB**：运行期 `ImageTexture`/`Cubemap` 在 `source_color` 下是否做 sRGB→linear（决定整条色彩管线方案）。
2. **`FOG` 内建的语义方向**（写 1 是"全雾"还是"无雾"）与 `Environment.fog_light_color` 的合成方式。
3. **六面立方朝向**：`vehicle_reflection.tobj` 的 `s,s,t,b,s,s`（侧面×4/顶/底）与 Godot `X+,X−,Y+,Y−,Z+,Z−` 的轴/手性映射。
4. **`fresnel`（w/z）/`blend`/`opacity` 常量来源**：`.mat` 与 `.def` 中均无对应字段。
5. **`truck.*` 车灯常量**（range/angle/attenuation/颜色）不在 `base/` 内，需车辆数据/后续专项。
6. **`tg0/tg1` 的 texgen 向量**与 `weight` 族双纹理通道语义（`aux[]` 到 UV 矩阵的构造在引擎侧）。
7. **顶点色字节序**（AARRGGBB 还是 RRGGBBAA；用 `FFFF0000` 样本比对一次）。
8. **`.tobj` filter/address 枚举**编号与 Godot wrap/filter 的对应。
9. **原版是否真的把 `.mat ambient/diffuse/specular/shininess` 乘进光源常量**（H1）还是仅固定功能路径使用（H2）；数据无法唯一判定，参考帧可判定但成本高。

---

## 8. 一句话总结

原版材质风格 = **"2× 过亮 + 逐顶点双光源 + 平方指数雾 + 常量色×立方加法反射 + 固定功能混合/深度"**。移植到 Godot 后：
**要兼容 Godot 光照/反射/PBR → 走 Tier A+（默认）**，把参数换算成 PBR、特有项用自定义 gdshader 保留，覆盖率可分阶段做到 94%+；
**要复刻原版观感 → 保留 Tier B（Classic）** 作为可切换参考渲染器。二者共用同一套数据与材质架构，且任何档位都无法与原版逐像素一致——这不是工程问题，而是两代渲染模型的本质差异。
