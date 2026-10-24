# 05 原版材质 → Godot PBR 转换设计、逐族映射与可行性裁决

> 版本说明（2026-10-24）：当前实现目标为 Godot 4.8 beta1 / .NET 10。下述研究范围与证据形成于 Godot 4.6.3 阶段，保留原测量口径；不据此宣称已在 4.8 重新完成材质验收。

> 范围：把 `base/` 的 `.mat` / `.rfx` / `.rs` / `.ts` / `.tobj` / `sun_data.def` / `sky_data.def` 描述的 2007 年材质体系，映射到 Godot 4.6.3（Forward+）的 PBR 光照/反射/雾管线，并给出可实现的转换规则与分层方案。
> 前置文档：`01-effect-format.md`、`02-world-shading.md`、`03-bus-shading.md`、`04-godot-capabilities.md`（下文引作 `01 §x`…）。
> 证据约定：引用 01-04 的结论写"文档 §节"（必要时带其内部文件行号）；本次实测写统计口径；`❓`＝推断或未从数据唯一确定。只读分析，未修改除本文件外的仓库文件；`base/` 已 gitignore，一律用 PowerShell 直读。

## 0. 裁决摘要（TL;DR）

**回答用户原问题："能否在兼容 Godot 光照/反射/PBR 的前提下移植原版材质？"——能，但必须分档，且不可能逐像素等价。**

| # | 结论 | 要点 |
|---|------|------|
| 1 | 可移植，分三档 | **Tier A（Modern PBR，默认）**：`.mat` 参数映射到 Godot PBR，原版特有项（顶点色、add.env 立方反射、dif_lum、decal、exp² 雾）用自定义 gdshader 保留；Godot 负责光照/阴影/反射探针/天空/后处理。**Tier B（Classic/legacy-faithful）**：`unshaded` + 手写原版逐顶点公式，精确复刻观感，放弃 Godot 光照体系。**Tier C**：A 的可选增强集合（逐项叠加原版附加项），不是独立管线。 |
| 2 | 逐像素等价不可行 | 光照域（逐顶点 Blinn-Phong vs 逐像素 GGX）、能量语义（2× 过亮 + 固定功能 clamp vs 线性 HDR + tonemap）、反射来源（常量色×立方加法 vs 探针/IBR）、固定混合（`const_color`/颜色写掩码 vs Godot 固定 render_mode）四道鸿沟，任一条都不是参数调优能消除的。 |
| 3 | 默认路线 | **Tier A+**（A 的 PBR 管线 + 原版附加项 C1–C7，见 §5）。它能覆盖 **94.4%** 的模型材质引用（19 个效果族，见 §3.9），保留 Godot 阴影/探针/天空/SSAO/后处理，观感"方向一致"。 |
| 4 | Tier B 的定位 | 作为**可切换的参考渲染器**：用于 A/B 标定截图、复古模式、以及"公式正确性"验收；不作为默认（失去阴影/探针/SSAO/天空 IBL，且 2-pass 材质排序更脆弱）。 |
| 5 | 数据优先级已明确 | 模型实际引用 2543 次 / 879 个不同 `.mat`（仅 2 处找不到）；`.mat` 库共 3550 个，其中 405 个车漆主体材质、66 个 tintadd 玻璃材质**无模型引用且贴图缺失**，属其他 SCS 作品遗留，默认不移植（本次实测，口径同 Lead 扫描）。 |
| 6 | 最大技术风险 | ①色彩管线（运行期 DDS 无 sRGB 标记、Forward+ 线性 + AgX tonemap）；②2× 过亮与顶点色中灰 0.5 的抵消关系若处理错，整车亮度差 2 倍；③legacy 立方反射与 Godot 探针/SSR 若同时开启会双计反射。 |
| 7 | 两个子问题的答案 | ①`.mat ambient/diffuse/specular/shininess` 在可编程路径中**不是光照能量**，只作材质参数（albedo tint / specular 强度 / roughness）；Tier B 才按 `03 §3.3` 的强推断乘进光照常量；`.mat ambient` 绝不能当环境光。②顶点色推荐**归一化后的 albedo 乘子**（`clamp(2·COLOR,0,1)`），weight 族用 `COLOR.a` 作双纹理混合权重；AO 模式仅作为可选，不可全局丢弃。 |
| 8 | 工作量 | P0（顶层 6 族 + 数据层）4–6 人日；P1（+13 族到 94%）5–8 人日；P2（特殊族/法线/遗留）5–8 人日；Tier B 追加 9–13 人日（§4.4）。 |

## 1. 两种目标与混合方案 C 的边界

### 1.1 目标定义

| 档位 | 目标 | 成功判据 | 明确不做 |
|---|---|---|---|
| **A. Modern（默认）** | 原版材质数据接入 Godot PBR：albedo/roughness/specular/emission/AO 从 `.mat`+贴图换算，光照/阴影/探针/天空/SSAO/tonemap 全部交给 Godot | 观感方向一致（昼/夜/雨/反射可辨识），材质系统可编辑、可替换、可在编辑器预览；单帧性能达预算 | 与原版逐像素一致；保留"2× 过亮的绝对亮度" |
| **B. Classic / legacy-faithful** | `unshaded` 手写 03 的精确公式：1 方向太阳 + 1 车辆聚光灯、逐顶点 Blinn-Phong、`2·D·tex+S`、`exp(−(density·d)²)` 雾、6 面立方加法反射 | 与参考帧（原版截图/录像）A/B 观感接近；公式与 03 §4.3/§5.1 逐项对应 | Godot 实时阴影、反射探针、SSR、SDFGI、SSAO、逐像素 `light()` |
| **C. Hybrid** | A 的管线 + 原版附加项逐项叠加（顶点色、legacy 立方反射、dif_lum、exp² 雾、decal、tint 叠层） | 每一项独立可开关、可回归；A+ = A + 全部 C 项 | 无法表达的原版固定功能混合（见 §6 表尾） |

### 1.2 为什么 A 与 B 不能"逐像素等价"

| 鸿沟 | 原版（数据实证） | Godot PBR | 后果 |
|---|---|---|---|
| 光照计算域 | 逐顶点：`LIT()` 在 `.vp` 里算完，插值到片元（`03 §4.2-4.3`） | 逐像素 `light()`/GGX | 高光形状/位置不同；原版低模高光被"抹平"，PBR 会清晰出现 |
| 能量语义 | `2×` 过亮合成 + 固定功能 clamp + gamma 空间（`03 §0`、`02 §2.2`） | 线性 HDR、能量守恒 BRDF、tonemap | 原版"亮而不爆"的观感来自过亮+clamp，PBR 靠曝光/tonemap，曲线不同 |
| 环境反射 | 常量 `environment` × 立方贴图直接加法，不参与光照（`03 §6`） | 探针/天空 IBL/SSR，能量守恒镜面 | 二者叠加会双计；只留其一则观感偏离另一侧 |
| 固定混合/状态 | `dst=const_color`、颜色写关、depth greater/equal、polygon offset（`01 §4`、`04 §3`） | 只有固定 render_mode 组合，无任意 blend factor | tintadd/zfill/zgreater 无法硬件等价 |
| 色彩空间 | 2007 固定功能管线假定 gamma 空间直接输出 | Forward+ 线性渲染 + sRGB 纹理 + AgX/Linear tonemap | 同一 RGB 常数在两条管线里不是同一颜色；必须整体标定而非逐材质修 |

### 1.3 C 的边界（可叠加 / 必须二选一）

- **可叠加**：顶点色归一化乘子、`exp²` 雾覆写（写 `FOG` 内建，`04 §2.2`）、legacy 立方加法项（进 `EMISSION`）、dif_lum 自发光拆分、decal 深度偏移/排序、`ALPHA_SCISSOR_THRESHOLD=0.05`、2-pass `next_pass`（tintadd/asmooth）、paint_color 涂装、雾色/太阳色 from `sun_data`/`sky_data`。
- **必须二选一**：legacy 立方反射 **vs** Godot 探针/SSR（同一材质同时开＝双倍反射）；`2×` 字面亮度 **vs** PBR 物理能量（只能折进一个全局校准系数）；逐顶点高光 **vs** 逐像素 PBR 高光（Tier A 中无法同时成立，只能靠 roughness 补偿）。

## 2. 原版材质模型 → Godot 概念映射总表

原版最终像素方程（`02 §2.2`、`03 §5.1`）：`out = fog( 2·D·tex + S + [envTerm] )`，其中 `D = COLOR0·(sunAmb+sunDif·NL_s + (spot/att)·(trkAmb+trkDif·NL_t))`，`S` 为 Blinn-Phong 高光，`fog = mix(fogColor, x, exp(−(density·d)²))`，`d = −z_view`。

| 原版项 | 数据来源（证据） | Tier A 目标 | 换算/规则 | Tier B |
|---|---|---|---|---|
| 太阳方向/ambient/diffuse | `sun_data.def` 列（`01 §10.1`；`03 §3.2`） | `DirectionalLight3D` + `Environment.ambient_light_*` | `color=diffuse/peak`，`energy=peak/255`，`ambient=ambient/255`（推导见 §3.1） | global uniform `sun.es_direction/ambient/diffuse` |
| 太阳 specular | 同上（90–300，可>255） | 不直接进光源；落入材质 `SPECULAR/ROUGHNESS` | `SPECULAR` 缩放电介质 F0（默认 0.5 ≈ F0 0.04），原版可 >1 的增亮只能被压缩 ❓ | uniform，乘 `.mat specular` |
| environment（反射环境色） | `sun_data.def` environment 列（`01 §10.1`） | legacy 立方项的颜色乘子；Modern 模式下忽略 | `env_color = environment/255 × env_factor`（`03 §3.3` 强推断） | uniform |
| truck 聚光灯 | `truck.*` 运行时注入（`03 §3.2`；数值不在 `base/` 内 ❓） | `SpotLight3D` ×2（车头/倒车） | `spot_angle≈半角`、`spot_attenuation` 标定；`k0+k1d+k2d²` 无直接对应 | 手写 uniform（`pos/dir/spot_exp/atten`） |
| 雾色/密度 | `sky_data.def`（`01 §10.2`） | `Environment.fog_light_color`；密度用 shader 覆写 | `FOG = 1 − exp2(−(density·d)²·1.4427)`（符号待标定 ❓） | 片元内精确 exp² |
| `2×` 过亮 | `03 §0/§5.1` | 折叠进"顶点色归一化 ×2"与全局曝光校准 | 见 §3.5，`2×` 与中灰 0.5 抵消 | 公式内直接 `2.0*` |
| `COLOR0` 顶点色 | PMG 全网格都有（`04 §1.3`） | 归一化 albedo 乘子（默认）；`COLOR.a` 按族语义 | `ALBEDO *= clamp(2·COLOR.rgb,0,1)`；weight 族 `mix(tex0,tex1,COLOR.a)` | `D = COLOR0·light` 精确 |
| `.mat ambient/diffuse/specular/shininess` | `01 §6.1`、`03 §3.3` | 仅作材质 PBR 参数（见 §3.4） | `specular→SPECULAR`、`shininess→ROUGHNESS`、`diffuse→albedo tint` | 乘进光照常量（强推断） |
| tint / tint_opacity | 2427 / 112 个材质（`01 §6.2`） | glass/opac 的 albedo+alpha；tintadd 近似 | 见 §5 tintadd 行 | shader 常量 / `next_pass` |
| env_factor | 39 个材质（`03 §3.3`） | legacy 立方项强度 | `environment ×= env_factor` | 同左 |
| aux[0..3] | 道路 UV 缩放/水面参数（`03 §9.1/§10`） | shader uniform：tg0/tg1 UV 生成或水面参数 | `uv = dot(objpos, gen)` 近似为 `objpos.xz*aux`（gen 向量语义 ❓） | uniform / texgen 矩阵 |
| `.ts` 纹理槽语义 | `01 §5` | 按槽索引取 `.mat texture[i]`，`texture_name[i]` 覆盖 | base/over/mask/spec/reflection 逐族绑定 | 同左 |
| `.rs` 状态（blend/depth/alpha） | 101 种组合（`01 §4`） | `render_mode` + `render_priority` + `depth_draw_*` + scissor | 逐项映射表见 `04 §3` | 同左 |
| fresnel（float4） | 未在数据中找到 ❓（`03 §13-1`） | 用 Schlick 近似或标定值 | `f = 0.04 + 0.96(1−N·V)⁵` | uniform 两参数 |
| paint_color | `car_colors.def` 39 色（`03 §3.2`） | 车身涂装的 albedo 乘子 | 每车一个 `uniform vec3 paint_color` | 同左 |
| 立方反射/法线立方 | 3 个 6 面 `.tobj`（`01 §8`；`04 §4.2`） | 自建 `Cubemap` + `samplerCube` | 面序 X+,X−,Y+,Y−,Z+,Z−；朝向标定 ❓ | 同左 |
| 逐顶点光照 | `.vp` 全部（`03 §4`） | Godot 逐像素光照 | 不可等价；用 roughness/曝光补偿 | 精确复刻 |

## 3. Tier A：Modern PBR 转换规则（量化）

### 3.1 光照能量标定（关键推导）

由 `04 §2.2`：Godot `light()` 的 `LIGHT_COLOR = 色 × energy × π`；漫反射 BRDF ≈ `albedo/π`，故出射漫反射 ≈ `albedo × 色 × energy × NL`。令 `色 = diffuse/peak`、`energy = peak/255`，则得到 `albedo × (diffuse/255) × NL`——与原版 `D` 项（不含 2× 与顶点色）**线性一致**。同理 `Environment.ambient_light_color = ambient/255`、`ambient_energy=1` 对应原版 ambient 项。2× 与顶点色中灰 0.5 相互抵消（§3.5），无需额外倍率。

```csharp
// src/materials/SunSkyProfile.cs（新增，Godot 层）
public static class SunSkyProfile {
    public static void Apply(SunDef sun, SkyDef sky, DirectionalLight3D light, Godot.Environment env) {
        float peak = MathF.Max(1f, MathF.Max(sun.Diffuse[0], MathF.Max(sun.Diffuse[1], sun.Diffuse[2])));
        light.LightColor = new Color(sun.Diffuse[0] / peak, sun.Diffuse[1] / peak, sun.Diffuse[2] / peak);
        light.LightEnergy = peak / 255f;                       // 线性等价映射，不再乘 2
        env.AmbientLightSource = Godot.Environment.AmbientSource.Color;
        env.AmbientLightColor = ToColor(sun.Ambient);          // /255
        env.AmbientLightEnergy = 1f;
        env.FogLightColor = ToColor(sky.FogColor);
        // 雾密度交给 shader 覆写 FOG，Environment.FogDensity 只作兜底
        MaterialGlobals.SetSun(sun); MaterialGlobals.SetSky(sky);   // global uniforms，供 Tier C 使用
    }
}
```

- 代表预设核对（`01 §10.1`）：`sun0 city_day_clear` amb 143/dif 255/spec 300/env 255；`sun12 schoolbus2` amb 70/dif **406**/spec 300/env `64 163 255`（过亮集中在 diffuse，用 energy 吸收）；`sun8 city_night` dif 0 → 只有 ambient 与自发光/路灯，夜间建筑靠 `dif_lum`。
- **色彩管线警告**：以上是线性空间等价；Forward+ 默认 AgX + 曝光会使成片偏灰/偏软。Tier A 默认保留 AgX（现代观感）；**A-Parity 校准档**改 `ToneMapper.Linear`、曝光 1.0、关闭 SDFGI/SSR/SSAO，用于 A/B 截图与雾/反射参数标定（不是第四档，是 A 的调试开关）。
- 运行期 DDS→`ImageTexture` 是否被 `source_color` 正确 sRGB→linear 属未实测项（`04 §7-1`、`src/textures/DdsTextureFactory.cs:33`）。**建议 CPU 侧一次性转换**：颜色贴图在 `DdsTextureFactory` 里解压后做 `sRGB→linear` 转换并缓存，避免 shader 内逐像素 `pow(2.2)` 或整场景发白；法线/遮罩贴图不转换。

### 3.2 shininess → roughness

原版高光指数 `n = .mat shininess`（实测 2955 个材质：100×1747、4×663、16×136、1×97、50×71…，`01 §6.2`），在 `LIT()` 中作为 exponent（`03 §3.3` 强推断，`04 §4.1` 采信）。用 Blinn-Phong→GGX 的标准换算：

```
r = clamp( sqrt(2 / (n + 2)), r_min, 0.95 )      // 峰值宽度匹配；r 为 Godot ROUGHNESS
```

| n | 1 | 4 | 10 | 16 | 50 | 100 | 128 |
|---|---|---|---|---|---|---|---|
| r 理论值 | 0.816 | 0.577 | 0.408 | 0.333 | 0.196 | 0.140 | 0.124 |
| Tier A 采用（r_min=0.15，逐顶点族 +0.03） | 0.85 | 0.61 | 0.44 | 0.36 | 0.23 | 0.17 | 0.15 |

规则：`shininess` 必须按 `float` 解析（现存 `src/core/fs/MatFile.cs:60` 用 `long.Parse`，遇 `4.0001` 会抛异常，`01 §6.2`）；`specular≈0` 的族（`bus.dif` 仅 8% 非零、`bus.dif_lum` 8%）直接 `ROUGHNESS=0.85–0.9`；`flat` 族 0.9；`weight.tg0`（全部 shininess=1）→ 0.85，视觉上接近哑光路面。逐顶点→逐像素的差异用 `r_min=0.15` 缓解"高光突然变锐"。

### 3.3 specular → SPECULAR / METALLIC（含 "specular=0 但 add.env" 的实际情况）

```
Lspec = clamp( luminance(.mat specular), 0.0, 1.0 )      // 原值可 >1（增强），Godot 电介质 F0 很小，必须压缩
SPECULAR = (Lspec < 0.02) ? 0.0 : Lspec                  // SPECULAR 缩放电介质 F0（默认 0.5 ≈ 0.04）
METALLIC = 0.0                                           // 原版无金属概念；金属感来自 add.env 加法项
```

- 实际数据：模型引用的 `dif_spec` 族 33% 材质 specular 非零，`add.env` 族 89%、`building.add.env.day` 99%、`dif_spec.weight` 100%、`weight.tg0` 100%。多数 `bus.dif` 材质 `specular=0`（`03 §5.1` 注），因此"无高光"是数据本意，不要给它们加默认高光。
- **`specular=0` 但车身仍有反射**：反射强度来自 `environment × env_factor` 与 gloss 图，不来自 `.mat specular`（`03 §6.2` 明确该族无 Fresnel 常量）；因此 **add.env 的 legacy 立方项不能以 specular 非零为开关**，开关应是"族名含 add.env"。
- Godot 侧 `base.a·S` 的"alpha 作高光权重"与"alpha 作透明度"在同族冲突：当 blend 状态 `= none`（不透明）时可用 `tex.a` 调制 roughness（现 `world_pbr.gdshader:29` 的 `use_alpha_smoothness` 思路）；当 blend 为 over/add 时必须把 alpha 留给不透明度，roughness 只由 shininess 决定。❓ 需逐族枚举决定。
- Modern 增强（可选，不进默认）：`METALLIC = 0.15 × Lspec` 仅用于 `add.env` 车体，提升环境反射权重；A-Parity 下关闭。

### 3.4 子问题①：`.mat ambient/diffuse/specular/shininess` 在 PBR 转换中怎么用

数据事实：293 个 `.vp` 的常量语义全集只有 transform/sun/truck/texgen/water，**没有材质光常量**（`01 §9`、`03 §3.3`）。两种解释都与数据相容：(H1) 引擎在绑定时把 `.mat` 因子乘进 `sun.*/truck.*`（`03 §3.3` 强推断）；(H2) 它们只服务固定功能 `arb/arb1` 路径（`01 §9`）。数据侧无法唯一判定，渲染参考帧可判定但成本高。

| 字段 | 数据分布 | Tier A 处理 | Tier B 处理 | 理由 |
|---|---|---|---|---|
| `ambient` | 2651/2880 = (1,1,1)（`03 §3.3`） | **忽略**；绝不当 `Environment.AmbientLightColor` | `sun.ambient_eff = sun.ambient × mat.ambient`（H1） | 场景环境光来自 `sun_data.ambient`，二者语义不同 |
| `diffuse` | 2671/2880 = (1,1,1)，其余 0.2–0.9 灰 | 仅当 ≠1 时乘入 albedo_color | `sun.diffuse_eff = sun.diffuse × mat.diffuse` | 视觉上等价于 albedo tint |
| `specular` | 1733/2955 非零（`01 §6.2`） | → `SPECULAR`（§3.3） | 乘进 `sun/truck.specular` | 材质高光强弱 |
| `shininess` | 39 个取值，100 占 1747 | → `ROUGHNESS`（§3.2） | 作 `LIT` exponent | 高光宽度 |
| `env_factor` | 39 个，全在 add.env 族 | → legacy 立方强度 | `environment × env_factor` | H1 强推断 |

结论：**Tier A 只把它们当材质参数（albedo tint/specular 强度/roughness/env 强度），绝不修改光照能量；Tier B 才按 H1 乘进光照常量。** 这样既不会二次调制，也保留了绝大多数材质的有效信息（因为 ambient/diffuse 几乎恒为 1，真正有信息的是 specular/shininess/env_factor）。

### 3.5 子问题②：顶点色（烘焙光照）在 PBR 路径下的处置

数据（`04 §1.3`、`src/core/fs/PmgFile.cs:222-223,351-354`）：2450/2450 网格都有 COLOR0；首顶点 `FF7F7F7F` 占 1854（中灰、A=1）；2074 个网格整网格常量；38 个网格 alpha 在 85–86（≈0.335，供 weight 族混合）；无 COLOR2/TANGENT；`PmgMeshBuilder.cs:597-650` 当前完全不输出 `ArrayType.Color`。

原版里 `D = COLOR0·light`，最终漫反射 = `2·D·tex`。因此 **`2×` 与中灰 0.5 恰好抵消**：默认网格的顶点色对漫反射的净贡献 ≈ 1.0。Tier A 若直接 `ALBEDO*=COLOR` 会整体暗一倍；若乘 `2·COLOR` 则归一。

| 方案 | 公式 | 优点 | 缺点 | 推荐 |
|---|---|---|---|---|
| A. 原始乘子 | `ALBEDO *= COLOR` | 最直观 | 中灰网格整体暗 2×，与原版亮度差一倍 | ❌ |
| **B. 归一化乘子（默认）** | `ALBEDO *= clamp(2·COLOR.rgb, 0, 1)`；weight 族另用 `COLOR.a` | 中灰网格净贡献=1；保留 376 个有渐变网格的明暗细节；与原版 `2·COLOR·light` 数学同构 | 亮度 >1 的顶点被 clamp；不是物理 albedo | ✅ 默认 |
| C. AO 模式 | `AO = clamp(2·COLOR.rgb, 0, 1)`，albedo 不变 | 更"物理"：只遮挡环境光/镜面，不遮挡直射太阳 | 原版顶点色里烘焙的**直射光阴影**会丢失；且与实时阴影可能叠加变脏 | 🟡 可选（现代风格开关） |
| D. 丢弃 | — | 最省 | 招牌/贴花/光晕（`dry*` 共 487 材质，`02 §1.3`）完全错；weight 族失去混合权重 | ❌ 禁止全局 |

- **按族**：`dry*`（unshaded）必须 1:1 相乘（公式 `dry_vcol_tex = T×V`，`02 §2.2`，无 2×）；`bus.*` 受光族用方案 B；`weight`/`weight.weight` 族用 `COLOR.a` 作 `mix(tex0,tex1,COLOR.a)`（`03 §8`），RGB 同 B；`dif_lum` 的 α 语义来自贴图 α 而非 COLOR.a。
- **`COLOR.a` 语义表**：`dif/dif_spec/dif_lum/...`：最终 α = `COLOR0.a × tex.a`（透明度乘子）；`dif_weight_dif` 族：`COLOR0.a` 是双纹理权重，最终 α = `base.a`；`asmooth`：两 pass 用固定阈值。❓ PMG 顶点色字节序是 AARRGGBB 还是 RRGGBBAA 未确认（`04 §4.6`），接网格前用 `FF000000`/`FFFFFFFF` 样本比对一次。
- 注意 Godot shader 的 `COLOR` 被限制在 [0,1]、不需要 sRGB 转换（`04 §2.2`）。

### 3.6 环境反射：Godot 探针 vs 原版立方

| 模式 | 做法 | 适用 | 精度 |
|---|---|---|---|
| A-Modern | 不采样原版立方；靠 `METALLIC/SPECULAR/ROUGHNESS` + `ReflectionProbe`/天空/SSR 自动反射 | 默认现代观感；`add.env` 材质把 roughness 降低一档（−0.1）模拟反射感 | 🟡 反射内容/强度与原版不同 |
| A+ / Tier C | 自建 `Cubemap`（`environment` 三件套：`vehicle_reflection`/`generic_reflection`/`water_reflection`，6 面 `.tobj`，`01 §8`），片元：`EMISSION += env_color × texture(cube, R).rgb × mask`；`env_color = sun.environment/255 × mat.env_factor` | 需要保留原版反射观感（车身、玻璃、建筑）时 | 🟡 面序/手性需标定 ❓；Fresnel 用 Schlick 代理 |
| B | 同 A+，但 shader 为 `unshaded` 且 `R` 在顶点算（`03 §4.4`） | 参考渲染器 | 🟡 公式接近，立方朝向仍需标定 |

mask：`dif_spec.add.env` 用 Fresnel（`f=sat((1−N·R)·w+z)`，`03 §6.1`，w/z 未知 ❓ → Schlick）；车漆/建筑用 gloss 图 α（`03 §6.2`）。**EMISSION 是加法项、不参与 2×、在雾之前**，与"先加 env 再套雾"的原版顺序一致，这是最干净的挂载点；若改用 Godot 探针，则**不要**再开 legacy 立方（双计反射），用全局开关 `legacy_env_mode = {Off, Cube, ProbeOnly}` 二选一。

### 3.7 雾：精确 exp² 与 Godot 环境雾

原版 `fog_vis = exp(−(density·d)²)`，`d=−z_view`（`02 §2.3`、`03 §5.2`），与 Godot `FOG_MODE_EXPONENTIAL` 的 `1−exp(−density·d)` 形状不同（❓ Godot 雾公式以实测为准），不能只调密度。Tier C 的精确做法（`04 §2.2`：`FOG` 是片元可写内建）：

```glsl
// fragment；Godot 的 FOG 语义是"雾浓度 0..1"，最终 mix(color, fog_color, FOG)
float d = -VERTEX.z;                                  // 视空间前向深度
float fv = exp2(-pow(d * fog_density, 2.0) * 1.442695);
FOG = 1.0 - clamp(fv, 0.0, 1.0);                      // 符号需用 MaterialProbe 标定 ❓
```

- 雾色/密度取 `SkyDef`（`sky00: 140 133 154, 0.0015` … `bad: 249 249 249, 0.0140`，`01 §10.2`）。
- **只对 `.fog` 变体启用**：`dry*` 族只有 fog 后缀才套雾（`02 §3.3`），非 fog 材质必须 `render_mode fog_disabled`，否则招牌/UI 会被雾污染。`bus.*` 几乎所有族都套雾。
- Tier A 最小版可先用 `Environment.fog_*` 近似（密度按 `density≈1.44×skyDensity²` 量级拟合 ❓），A+/B 用上面的覆写。

### 3.8 其余逐项换算

| 项 | 换算 | 证据/备注 |
|---|---|---|
| `dif_lum` 贴图 α = 亮度掩码 | `ALBEDO = tex.rgb·(1−lum)`，`EMISSION = tex.rgb·lum·2.0`；可再乘 `COLOR` 归一化 | 现 `shaders/world_dif_lum.gdshader:19-20` 已如此，但缺 `S` 项与雾覆写，且原式是 `mix(lit, tex, tex.a)`，把"受光部分"也整体缩了 (1−lum)，属 🟡 近似（`03 §7`） |
| 纹理 α 三类语义 | ①透明（`dif/dif_spec`，α=COLOR.a·tex.a）；②夜间亮度（`dif_lum`）；③gloss/反射遮罩（`paint/mask` 的 spec 图 α） | `03 §12-7`；**不能一律当透明度**，否则夜景窗户/车漆反射全错 |
| `normalmap[0]` | 2 个材质（`bus.dif_spec.nm_offs`，无对应效果 ❓），PMG 无 TANGENT | Tier A：`4.7` 路线，`mesh.RegenNormalMaps()`；优先级 P2（`04 §4.7`） |
| `queue_bias` | `render_priority = clamp(round(queue_bias×k), −128, 127)`，k 标定 | 18 个材质（decal/投影），`04 §3` 第 28 行 |
| `alpha_ref` / `.a` / `asmooth` | 0.05 → `ALPHA_SCISSOR_THRESHOLD`；`asmooth` 的 0.9/0.05 两 pass → `alpha_to_coverage` 或 `next_pass` | `03 §10` |
| `texture_name[i]` | 解析后按语义名覆盖槽绑定（23 个材质） | `01 §6.1`、`01 §11.1` |
| `tint` / `tint_opacity` | 玻璃/opac：`ALBEDO=tint.rgb`、`ALPHA=tint_opacity`；其它族 tint 作 albedo 乘子；tintadd 见 §5 | 112 个 tint_opacity 材质，99 个为 `none_spec…tintadd`（`01 §6.2`） |
| `paint_color` | 车身涂装 `uniform vec3 paint_color`；`car_colors.def` 39 色，运行时选择逻辑不在 `base` 内 ❓ | `03 §3.2/§13-3` |

### 3.9 逐族映射表（按"模型实际引用次数"排序，覆盖 94.4%）

排序依据：本次实测扫描 `base/**/*.pmd|pmg|pmc` 的 `.mat` 引用（2543 次、879 个不同材质、仅 2 个找不到）。P0/P1/P2 见 §7。排名说明：若按 `.mat` 库引用量排序（`01 §6.2`），前几名会含 405 个 paint、66 个 tintadd、177 个 `wos.*` 等**无模型引用**的遗留材质；本表取"模型引用量"作为实际渲染优先级，并在末行标注不移植族。模型引用只覆盖模型使用的材质，道路/地形材质也可能由地图/预制件引用（`material/road`、`material/terrain`），其效果族已在下表内，结论不受影响。

| # | 效果族 | 模型引用 / 引用材质（纹理齐全） | Tier A 目标 shader 变体 | 关键参数 | 不可精确项 / 风险 |
|---:|---|---|---|---|---|
| 1 | `bus.dif_spec.weight` | 418 / 11（11） | `pbr_dif_spec` | shininess=1→r≈0.85；SPECULAR 由 specular；vcolor 归一 | 该族顶点程序把 spec 再乘 `COLOR·D` 的历史怪癖（`03 §5.1`）❓ |
| 2 | `bus.dif` | 319 / 78（78） | `pbr_dif` | 92% specular=0 → r=0.9、SPECULAR=0；2× 折入 vcolor | 无（最稳的一族） |
| 3 | `bus.dif.a.decal.over` | 251 / 12（12） | `pbr_dif` + decal 变体 | scissor 0.05、`depth_draw_never`、depth_bias、over | polygon offset 无斜率因子；同深度排序 |
| 4 | `bus.dif_spec` | 223 / 114（114） | `pbr_dif_spec` | 33% specular 非零；r 由 shininess | 逐顶点高光形状 |
| 5 | `bus.dif_lum` | 219 / 119（118） | `pbr_dif_lum` | α=lum 拆 ALBEDO/EMISSION；夜间建筑 | `mix` 近似；亮窗过亮需 clamp |
| 6 | `bus.dif_spec.add.env` | 178 / 112（111） | `pbr_dif_spec_env` | r 由 shininess；`EMISSION += f·env·cube`；f 用 Schlick | Fresnel w/z 未知 ❓；立方朝向 |
| 7 | `bus.building.add.env.day` | 169 / 114（114） | `pbr_building_env` | 同 6；specular 99% 非零、shininess 4/16 | 昼夜切换由 `sun_data.night`/flags 决定（`02 §5.1`） |
| 8 | `bus.dif_spec.weight.tg0` | 158 / 9（9） | `pbr_dif_spec_tg` | `aux[0]` 平面 UV（5×5/10×10/20×20）；r=0.85 | texgen 向量语义 ❓；平面接缝 |
| 9 | `bus.none_spec.add.env.tintadd` | 92 / 74（74） | `pbr_glass_tintadd` | `ALBEDO=tint`、`ALPHA=tint_opacity`、`EMISSION=env·cube`（近似 over） | `dst=const_color` 无法硬件等价（§5） |
| 10 | `bus.sign`（别名→`dry.sign`） | 80 / 80（**仅 30**） | `unlit_vcol_tex` | unshaded、`tex×COLOR`、scissor 0.05、depth_bias | 50 个材质纹理全缺 → 占位；排序 |
| 11 | `bus.dif_spec.weight.weight...tg1` | 70 / 40（40） | `pbr_weight2` | `mix(tex0,tex1,COLOR.a)`；tg1 UV | 通道语义 ❓（`03 §13-9`、`04 §7-3`） |
| 12 | `bus.dif.a.asmooth` | 50 / 6（6） | `pbr_dif` + asmooth | 0.9/0.05 两 pass → alpha_to_coverage 或 next_pass | 边缘观感差异 🟡 |
| 13 | `bus.paint.dif_spec.add.env` | 30 / 15（15） | `pbr_dif_spec_env` + paint | `paint_color` 涂装乘子 | paint 选择逻辑在引擎侧 ❓；无漆面 mask |
| 14 | `bus.dif_lum.a` | 29 / 9（9） | `pbr_dif_lum` + scissor | 同 5 | 同 5 |
| 15 | `bus.flat.dif.a` | 29 / 7（7） | `pbr_flat_dif` | 法线退化为常数（原版 N=(0,1,0)，`03 §4.3`） | PBR 逐像素法线无法退化；可强制 `NORMAL=vec3(0,1,0)` |
| 16 | `bus.dif.a` | 26 / 18（18） | `pbr_dif` + scissor | 0.05 α 裁剪 | 无 |
| 17 | `bus.flare`（别名→`dry.vcol.tex.fog.add`） | 24 / 2（2） | `unlit_vcol_tex_add` | unshaded、blend_add、`tex×COLOR`、fog | 加色在 HDR/tonemap 下会变色 🟡 |
| 18 | `bus.dif.decal.over` | 18 / 2（2） | `pbr_dif` + decal | 同 3 | 同 3 |
| 19 | `dry.vcol.tex.fog.decal.sub` | 18 / 1（1） | `unlit_vcol_tex`（sub 模式） | **黑色 albedo + `ALPHA=源亮度` + `blend_mix`**：`out = dst·(1−A)`，灰度源下精确等价 `sub` | 彩色源只能取亮度近似 🟡 |
| — | 其余（`bus.dif.add` 17、`dif_lum.add` 14、`dif_opac.add.env` 14、`dif.a.over` 12、`flat.dif.over` 8、`bus.none` 7 …） | ≈142 / ≈56 | 上述变体 + add 混合开关 | — | 5.6% 长尾 |
| — | 特殊族（`water` 2 / `sky` 2 / `light.mult` 1 / `projection.zeq` 3，≈0 模型引用）；**不移植**：`bus.paint.dif_mask.add.spec.add.env` 405、`bus.dif_spec.add.env.tintadd` 66、`wos.*` 177+（均 0 引用，前两者 base/gloss 槽全缺） | — | 专用 shader / 兜底材质 | 见 `03 §9`（水面/投影语义） | `ui` 272 个走 2D/CanvasItem；遗留族仅当 mod 提供纹理时启用 |

## 4. Tier B：legacy-faithful（`unshaded` + 手写公式）

### 4.1 管线与 uniform

Shader 结构：`shader_type spatial; render_mode unshaded, cull_back;` → `vertex()` 内完成 03 §4.3 全部光照与反射向量，`fragment()` 只做纹理组合 + 雾覆写。所有"每帧/每场景"参数走 **global uniforms**（`04 §2.2`，`RenderingServer.GlobalShaderParameterSet`），每材质参数走普通 uniform。

| 组 | uniform（global） | 来源 | 更新时机 |
|---|---|---|---|
| 太阳 | `u_sun_dir_world`、`u_sun_ambient`、`u_sun_diffuse`、`u_sun_specular` | `SunDef`（`sun_data.def`） | 任务/天气切换 |
| 车辆灯 | `u_truck_pos_world`、`u_truck_dir_world`、`u_truck_spot_exp`、`u_truck_atten`、`u_truck_ambient/diffuse/specular` | 车辆状态（常量未知 ❓） | 每帧 |
| 环境/雾 | `u_environment`、`u_fog_color`、`u_fog_density` | `SunDef.environment`、`SkyDef` | 任务/天气切换 |
| 涂装/相机 | `u_paint_color`、`u_fresnel`、`u_eye_world` | `car_colors.def`/标定 | 每车/每帧 |
| 每材质 | `albedo/over/mask/reflection` 贴图、`tint`、`env_factor`、`shininess`、`specular`、`aux`、`vcolor_mode`、`blend` 状态、`env_matrix`（默认单位阵）、(投影) `u_proj_matrix` | `.mat`/`.rfx` | 加载时 |

### 4.2 顶点阶段骨架（精确对位 `03 §4.3`）

```glsl
varying vec3 v_diffuse;   // D
varying vec3 v_spec;      // S
varying float v_fog;      // -z_view
varying vec3 v_envR;      // 世界空间反射方向（供 Cubemap）
varying float v_fresnel;  // 有 Fresnel 的 add.env 族
varying vec4 v_color;

uniform mat4 u_env_matrix;   // 原版 texgen 4×4，默认单位阵（❓ 数值来源）
uniform vec4 u_fresnel;      // .w=scale, .z=bias（数值未知 ❓）

void vertex() {
    vec4 p_es = MODELVIEW_MATRIX * vec4(VERTEX, 1.0);
    // 原版：N = (dot(n,row0), dot(n,row1), dot(n,row2))，未归一化、无逆转置
    vec3 N = (MODELVIEW_MATRIX * vec4(NORMAL, 0.0)).xyz;
    vec3 sun_es   = normalize((VIEW_MATRIX * vec4(u_sun_dir_world, 0.0)).xyz);   // 光传播方向
    vec3 truck_es = normalize((VIEW_MATRIX * vec4(u_truck_dir_world, 0.0)).xyz);
    vec3 Ls = -sun_es;
    vec3 Hs = normalize(vec3(0.0, 0.0, 1.0) - sun_es);
    vec3 Lt = (VIEW_MATRIX * vec4(u_truck_pos_world, 1.0)).xyz - p_es.xyz;
    float d = length(Lt); Lt /= max(d, 1e-4);
    vec3 Ht = normalize(Lt + vec3(0.0, 0.0, 1.0));
    float spot = pow(max(dot(-Lt, truck_es), 0.0), u_truck_spot_exp);
    float att  = u_truck_atten.x + u_truck_atten.y * d + u_truck_atten.z * d * d;
    float NLs = dot(N, Ls), NLt = dot(N, Lt);
    float sunSpec = (NLs > 0.0) ? pow(max(dot(N, Hs), 0.0), clamp(shininess, -128.0, 128.0)) : 0.0;
    float trkSpec = (NLt > 0.0) ? pow(max(dot(N, Ht), 0.0), clamp(shininess, -128.0, 128.0)) : 0.0;
    vec3 trk = (spot / max(att, 1e-4)) * (u_truck_ambient + u_truck_diffuse * max(NLt, 0.0));
    v_diffuse = COLOR.rgb * (u_sun_ambient + u_sun_diffuse * max(NLs, 0.0) + trk);
    v_spec    = u_sun_specular * sunSpec + (spot / max(att, 1e-4)) * u_truck_specular * trkSpec;
    v_fog     = -p_es.z;
    v_color   = COLOR;
    // add.env 族追加（03 §4.4）：env_matrix 作用在眼空间，再转世界空间供 Cubemap 采样
    vec3 V = normalize(-p_es.xyz);
    vec3 R = 2.0 * N * dot(N, V) - V;                        // 眼空间反射向量
    vec3 N_env = (u_env_matrix * vec4(N, 0.0)).xyz;
    vec3 R_env = (u_env_matrix * vec4(R, 0.0)).xyz;
    v_fresnel = clamp((1.0 - dot(normalize(N_env), normalize(R_env))) * u_fresnel.w + u_fresnel.z, 0.0, 1.0);
    v_envR    = normalize((INV_VIEW_MATRIX * vec4(R_env, 0.0)).xyz);   // 世界空间方向
}
```

片元：按 §3.9 的族公式组合 `2·v_diffuse·tex + [tex.a]·v_spec + envTerm`，再写 `FOG`（§3.7）。`asmooth`/`tintadd` 用 `next_pass`（`04 §4.3/§4.8`）。

### 4.3 与 Godot 特性的互斥清单

| Godot 特性 | Tier B 中是否可用 | 说明 |
|---|---|---|
| 实时阴影（含接收/投射） | ❌ | `unshaded` 不参与光照；车辆自身阴影需另建 unshaded 阴影贴花（`projection` 族思路） |
| `light()` / 逐像素光照 | ❌ | 全部在手写顶点阶段 |
| 反射探针 / SSR / 天空 IBL | ❌ | 自行采样 legacy Cubemap |
| SDFGI / SSIL / SSAO | ❌ | 依赖光照/法线通道，unshaded 不受影响；打开只会浪费 |
| 天空盒/环境雾色 | ✅（部分） | `FOG` 覆写后仍用 `Environment.fog_light_color` 混合 |
| tonemap / Glow / MSAA / FXAA / TAA | ✅ | 后处理对全场景生效 |
| 材质编辑器预览 | 🟡 | 自定义 shader 预览可见，但依赖 global uniform 默认值 |

### 4.4 工作量估计

| 项 | 人日 |
|---|---|
| `.gdshaderinc` 公共函数（光照/雾/立方/顶点色）+ 3 个 base 变体 | 2–3 |
| 10 个族 shader（dif/dif_spec/add_env/dif_lum/weight/paint/glass/flat/unlit/decal-sub） | 3–4 |
| uniform 管线（SunSkyProfile/MaterialGlobals/每帧车辆灯） | 1–2 |
| `next_pass` 双 pass（tintadd/asmooth）+ 排序标定 | 2 |
| 与 Tier A 的 A/B 标定 & 截图回归 | 1–2 |
| **合计** | **9–13** |

## 5. Tier C：混合方案（A 的可选增强集合）

| # | 增强项 | 实现 | 保留程度 | 依赖 |
|---|---|---|---|---|
| C1 | 顶点色归一化乘子 | `ALBEDO *= clamp(2·COLOR.rgb,0,1)`；`COLOR.a` 按族语义 | ✅ 保留（亮度/细节） | 网格输出 Color |
| C2 | exp² 雾覆写 | `FOG = 1 − exp2(−(density·d)²·1.4427)` | ✅ 精确 | global fog uniforms |
| C3 | legacy 立方加法反射 | `EMISSION += env_color·cube·mask`（Fresnel/Schlick 或 gloss α） | 🟡 近似（Fresnel 常数未知） | CubemapLibrary |
| C4 | dif_lum 自发光拆分 | `ALBEDO=tex·(1−lum)`、`EMISSION=tex·lum·2` | 🟡 近似（原公式是 mix） | — |
| C5 | decal 深度/排序 | `depth_draw_never` + NDC `POSITION` 偏移 + `render_priority`；`sub` 用黑 albedo+alpha 技巧 | 🟡 近似（无 slope-scale offset） | — |
| C6 | tintadd 玻璃双 pass | pass1 `blend_mul`(ALBEDO=tint) + pass2 `blend_add`(env)，`render_priority` 固定 | 🟡 近似（`next_pass` 不保证紧跟，`04 §4.8`） | EffectLibrary |
| C7 | asmooth 两 pass | pass1 scissor 0.9 写深度 + pass2 scissor 0.05 over | 🟡 近似（可改 `alpha_to_coverage`） | — |
| C8 | 2× 亮度折入校准 | 顶点色 ×2 抵消 + `TierA-Parity` 曝光/tonemap 标定 | 🟡 近似 | 全局校准 |
| — | 逐顶点高光 | 不保留（PBR 逐像素） | ❌ | 仅 Tier B |
| — | `dst=const_color`/颜色写掩码/depth greater/equal | 不保留 | ❌ | 仅近似 |

边界：C 只能"加法式"叠加到 PBR 结果上；任何需要读取 **dst** 或修改 **混合因子/深度函数** 的原版项（tintadd 精确式、zfill、zgreater、zeq 投影）都无法通过 shader 参数表达，只能走 `next_pass`/屏幕纹理/Decal 节点等替代，且各自有排序或语义代价（`04 §4.3/§4.4`）。

不可精确项清单（原版固定功能语义 → Godot 最佳近似）：

| 项 | 原版语义（证据） | 最佳近似 | 判定 |
|---|---|---|---|
| `tintadd` | `Cs·As + Cd·K`，K=tint（`02 §3.2`、`03 §8`） | C6 双 pass 或 over 近似 | 🟡（不能精确） |
| `zfill` / `zgreater` / `zeq` | 颜色写关；depth greater / equal（`02 §2.4`、`03 §9.3`） | `depth_prepass_alpha` 拼接 / `depth_test_inverted` / Decal 节点+偏移 | ❌ / 🟡 |
| `sub` | `Cd·(1−Cs)`（`02 §3.2`） | 黑 albedo + `ALPHA=灰度源` + `blend_mix`：灰度源下**精确**；彩色取亮度 | ✅灰度 / 🟡彩色 |
| `mult2` | `2·Cs·Cd`（`02 §3.2`） | `blend_mul` + HDR 输出预乘 2（ALBEDO>1） | 🟡（仅 HDR 目标） |
| 逐顶点高光/光照 | `.vp` 计算后插值（`03 §4`） | roughness 下限 + specular 减弱 | ❌（仅 Tier B） |
| polygon offset | `offset:true` 斜率缩放（`01 §4`） | NDC 深度偏移 / depth bias | 🟡 |

## 6. 可行性裁决表（需求 → 判定）

判定：✅ 完全可行｜🟡 有条件可行（近似，给出精度损失）｜❌ 不可精确。

| 需求 | 判定 | 原因 | 精度损失 / 代价 |
|---|---|---|---|
| Godot 方向光 + 实时阴影 | ✅（Tier A） | 标准 PBR 路径 | 阴影形状/软硬由 Godot 决定；与原版烘焙观感不同 |
| 37 个太阳预设切换 | ✅ | `sun_data.def` 逐列映射（§3.1） | 过亮 >255 的 diffuse 被 energy 吸收，clamp 行为不同 |
| 车辆聚光灯（truck） | 🟡 | `SpotLight3D` 可表达位置/角度/范围；`truck.*` 常量不在数据内 ❓ | 衰减曲线需标定；Tier B 手写可更接近 |
| 反射探针 / SSR | ✅（Tier A） | 标准 PBR 反射 | 反射内容=场景实拍，与原版"常量色×预烘焙立方"不同 |
| 原版立方加法反射 | 🟡（C3） | 自建 Cubemap + EMISSION | 面序/手性/Fresnel 参数需标定 |
| 天空盒 / 天空环境光 | ✅（Tier A） | `shader_type sky` + Environment | 原版天空是 side/top 双贴图，映射方式 ❓ |
| PBR 参数（albedo/roughness/metallic/specular） | ✅ | `.mat`→PBR 换算（§3.2/3.3） | 电介质 F0（默认≈0.04）低于原版可叠加的高光强度 |
| 后处理（tonemap/glow/SSAO） | ✅（Tier A） | 引擎原生 | 与原版一致性下降；A-Parity 关闭后用于标定 |
| 雾（exp²） | 🟡 / ✅（C2） | Environment 雾形状不同；写 `FOG` 可精确 | `FOG` 语义符号需实测 ❓ |
| 顶点色烘焙光照 | 🟡（C1） | 归一化乘子/AO 二选一 | 原版是逐顶点光照乘子，PBR 中语义改变 |
| 双纹理 `weight` / 三纹理 `paint` | ✅（自定义 shader） | 单 shader 内多 sampler 混合 | 通道语义/aux UV 生成 ❓ |
| `dif_lum` 自发光 | 🟡（C4） | 拆 ALBEDO+EMISSION | 原式 `mix` 不可精确 |
| decal / 投影贴花 | 🟡（C5） | depth bias + priority；投影用 Decal 节点 | 无 polygon offset 斜率因子；`equal` 深度无等价 |
| tintadd 玻璃 | 🟡（C6） | 双 pass 或近似 over | 无 `dst=const_color` 硬件混合；排序脆弱 |
| `zfill` / `zgreater` | ❌ | 无颜色写掩码/深度函数等价 | 仅 2 个 showroom 材质使用，可不移植 |
| `asmooth` 平滑边缘 | 🟡（C7） | alpha_to_coverage / 两 pass | 边缘质感差异 |
| 2× 过亮合成 | 🟡（C8） | 折入顶点色归一化 + 曝光标定 | 无法逐像素保留"过亮后 clamp"曲线 |
| 材质风格一致性（与原版比） | 🟡 | 只有 Tier B 能逐项对应公式 | Tier A 是"同一数据、同一观感方向"，非像素一致 |
| 与原版逐像素一致 | ❌ | §1.2 四道鸿沟 | 任何档位都做不到 |
| 性能 | ✅ | 材质数/实例数不变；变体 shader 缓存 | Tier B 双 pass 材质排序开销；Tier C 立方采样开销 |

## 7. 实现路线（P0/P1/P2）

### 7.1 C# 组件（新增/扩展）

| 类 | 层 | 职责 | 依赖 |
|---|---|---|---|
| `MaterialSpec` | `src/core/fs/`（无 Godot） | `.mat` 全字段 + 族枚举 + 状态（blend/depth/alpha/queue_bias）+ 纹理槽（含 normalmap/aux/texture_name）；`shininess` 用 `float` | `MatFile`、`TobjFile` 扩展、`FxEffect` |
| `EffectFamily` / `EffectLibrary` | core / `src/materials/` | 效果名→族/变体（`bus.dif_spec.weight`→`{dif_spec, weight}`；`wos.`→`bus.` 前缀回退；别名表 `01 §7`）；core 只做纯规则，Godot 侧加载 shader | `01 §7` 规则表 |
| `MaterialConverter` | `src/materials/` | `MaterialSpec + Profile → Material`：roughness/specular/vcolor mode/env mode/tint/alpha/decal/priority；`tintadd`/`asmooth` 生成 `next_pass` | `EffectLibrary` |
| `MaterialCache` | `src/materials/` | 键 `matPath + profile + paintColorHash`，LRU 上限；避免逐网格新建 | — |
| `CubemapLibrary` | `src/textures/` | 6 面 `.tobj`→`Cubemap`（面序可配置），缓存 | `TobjFile`（6 面）、`DdsTextureFactory` |
| `SunSkyProfile` / `MaterialGlobals` | `src/materials/` | `sun_data/sky_data`→灯光/环境/global uniforms；每帧车辆灯 | `SunDef`/`SkyDef`/`SkyDef` 解析器 |
| `PmgMeshBuilder`（扩展） | `src/loaders/` | 输出 `ArrayType.Color`（`src/loaders/PmgMeshBuilder.cs:597-650` 的 `arrays` 增加 Color 通道） | `PmgFile.color`（`src/core/fs/PmgFile.cs:351-354`） |
| `MatFile`（扩展） | `src/core/fs/` | `normalmap[i]`、`aux[i]`、`queue_bias`、`alpha_ref`、`texture_name[i]`、`matter`；`shininess` 改 `float.Parse` | `01 §11.1` 缺口清单 |

族解析优先级（建议，`EffectFamily.Resolve`）：①去 `.fx` 原名精确匹配 → ②`effect_alias.txt` → ③`wos./eut.`→`bus.` 前缀回退 → ④按 token 归类（`paint/mask/weight/add/env/tintadd/decal/a/asmooth/flat/tg0/tg1/opac/lum`）→ ⑤未知兜底 `pbr_dif`（不透明受光）。`01 §7` 实测 3550 个材质可解析 3540。

### 7.2 gdshader 变体清单

```
shaders/
  include/common.gdshaderinc        # 雾/顶点色归一化/sRGB/常量
  include/pbr_env.gdshaderinc       # legacy 立方采样 + Fresnel(Schlick)
  include/legacy_light.gdshaderinc  # Tier B 手写光照（sun/truck/ambient/spec）
  families/pbr_dif.gdshader         # dif/dif.a/flat.decal/over/add 开关
  families/pbr_dif_spec.gdshader    # + SPECULAR/ROUGHNESS
  families/pbr_dif_spec_env.gdshader# + EMISSION cube（add.env）
  families/pbr_building_env.gdshader# 建筑昼夜（day/night 由 uniform 切换）
  families/pbr_dif_lum.gdshader     # 亮度掩码拆 ALBEDO/EMISSION
  families/pbr_weight2.gdshader     # COLOR.a 双纹理 + tg0/tg1 UV
  families/pbr_glass_tintadd.gdshader # 玻璃近似（+ next_pass 精确版 P2）
  families/unlit_vcol_tex.gdshader  # dry_tex/dry_vcol_tex/sign（±add/sub/blend）
  families/water.gdshader + sky.gdshader  # 水面（法线扰动+立方+近远色）/ 天空（side+top 双贴图）
  legacy/*.gdshader                 # Tier B：可与 families 同名 + _legacy 后缀
```

总变体 ≈ 14 个；用 `.gdshaderinc` 抽公共逻辑，`EffectLibrary` 只按族选资源 + 设 uniform（`04 §4.9`）。

### 7.3 阶段、覆盖率与风险

| 阶段 | 范围 | 模型引用覆盖 | 关键交付 | 风险 |
|---|---|---|---|---|
| **P0** | 数据层（MaterialSpec/EffectFamily/MatFile/Tobj 缺口/PmgMeshBuilder 顶点色）+ `pbr_dif`/`pbr_dif_spec`/`pbr_dif_lum`/`pbr_dif_spec_env`/`pbr_building_env` + `SunSkyProfile` + 雾覆写 + `MaterialProbe.tscn` | 1526/2543 = **60.0%**（6 族） | 白天/夜晚两张 A/B 截图；shader 零编译错误 | 色彩管线标定（最大）；sRGB 未实测 |
| **P1** | 其余 13 族（decal/over、weight/tg、glass 近似、sign/unlit、asmooth、paint、flat、flare、sub 阴影）+ `MaterialCache` + 缺失纹理占位 | +875 → **94.4%** | 每族一张 1024×576 截图 + 材质覆盖率报表 | `next_pass` 排序；tg/weight 语义 ❓；sign 纹理全缺 |
| **P2** | legacy 立方（C3）、tintadd 精确双 pass（C6）、asmooth 双 pass（C7）、water/sky/projection/light、normalmap 2 材质、`wos.*` 兼容映射、Tier B | 剩余 5.6% + 观感精修 | 六方向立方标定图；Tier B A/B 对比 | 立方朝向 ❓；`FOG` 符号 ❓；工作量 |
| — | **总工作量** | — | P0 4–6 + P1 5–8 + P2 5–8 人日；Tier B +9–13 人日 | — |

### 7.4 验收标准

1. **覆盖率**：`MaterialsApplied / (Applied+Missing+Errors) ≥ 99.5%`；top-19 族 100% 应用；2 个缺失材质单独白名单。
2. **编译**：非 headless 运行 `MaterialProbe.tscn`（每族一行网格 + 所有变体），stderr 零 `SHADER ERROR`（`04 §6`：headless 不渲染，不能用来验 shader）。
3. **截图 A/B**：`WorldLoadTest` 同机位（`BUS_DRIVER_DEBUG_CAPTURE`）白天/黄昏/夜晚/雨 4 张 + 车内/车外 2 张；A-Parity 与 Tier B 各跑一遍，与参考帧并排人工评审。
4. **雾三点标定**：50 m/200 m/800 m 的雾混合比与公式误差 < 1%（灰度卡片探针）。
5. **色彩标定**：18% 中灰卡片在 `sun0`（白昼）与 `sun12`（过亮）下线性输出误差 < 5%；发白/发暗问题必须定位到 sRGB 或 tonemap。
6. **性能**：同机位 GPU 帧 ≤ 16.6 ms；材质不再逐网格重复建（缓存命中率 > 99%）；透明材质 `next_pass` 占比 < 5%。
7. **回归**：`dotnet run --project tools/BusDriver.Smoke` 通过（core 层无 Godot 依赖，`MaterialSpec` 必须可被无头测试覆盖）。

### 7.5 风险清单

| # | 风险 | 影响 | 缓解 |
|---|---|---|---|
| 1 | sRGB/tonemap 不一致 | 全局发白/发灰，所有色彩换算失效 | CPU 侧统一 sRGB→linear；MaterialProbe 加灰度卡；锁定两套 tonemap |
| 2 | 2×/顶点色双重调制 | 整车亮度差 2× | 先实现方案 B（归一化）+ A-Parity 截图校准，再开现代风格 |
| 3 | legacy 立方与探针/SSR 双计 | 车身反射过亮/错位 | 全局 `legacy_env_mode` 三值开关，默认 Cube（add.env 族） |
| 4 | 立方面序/手性未知 ❓ | 反射上下/左右颠倒 | 六方向标定图（`normcube` 六面）；参数化翻转 |
| 5 | 纹理缺失 34.4%（1954/5677） | 占位纹理破坏观感 | 缺失率高于 50% 的族/材质降级为纯色；`sign` 50 个材质单独清单 |
| 6 | `next_pass` 排序不保证紧跟 | 玻璃/树叶重叠闪烁 | 统一 `render_priority`；能合并则合并进单 shader |
| 7 | 逐顶点→逐像素高光变锐 | 车体高光"塑料感" | `r_min=0.15`、specular 强度 ×0.7、A/B 校准 |
| 8 | tg/weight 语义与 `FOG` 符号未定 ❓ | 路面 UV/双纹理错乱；雾反向 | 用 `aux[0]` 5×5 等已知材质反推 + 手工覆盖表；`FOG` 用探针场景确认一次，兜底用 Environment 雾 |

## 8. 未解问题（❓，需专项实测）

1. 运行期 `ImageTexture`/`Cubemap` 在 `source_color` 下是否做 sRGB→linear（`04 §7-1`）——决定 §3.1 的色彩管线方案。
2. `FOG` 内建的语义方向（写 1 是"全雾"还是"无雾"）与 `Environment.fog_light_color` 的合成方式（`04 §2.2`）。
3. 六面立方 `s,s,t,b,s,s` 与 Godot `X+,X−,Y+,Y−,Z+,Z−` 的对应/手性（`01 §8`、`04 §4.2`）。
4. `fresnel`（w/z）与 `blend`/`opacity` 常量来源（`03 §13-1/2`）。
5. `truck.*` 车灯常量（range/angle/attenuation/颜色）不在 `base/` 内（`03 §13-4`）；需车辆/效果专项。
6. `weather/aux` 的 texgen gen 向量精确定义（`03 §13-8`）与 `weight` 族双纹理通道语义（`04 §7-3`）。
7. 顶点色字节序 AARRGGBB/RRGGBBAA（`04 §4.6`）。
8. `.tobj` filter/address 枚举（`01 §8`）对 UV wrap 的影响（tg0 路面平铺）。
9. Tier B 的 `2×` 与 HDR 输出交互（`unshaded` 输出 >1 时与 tonemap），以及 `bus.paint.dif_spec.add.env` 的 `paint_color` 是否真的作用于该 shader（数据推断可能仅 flags 生效，`03 §6.2`）。

## 9. 结论建议

1. **默认走 Tier A+**：它回答用户"兼容 Godot 光照/反射/PBR"的需求，且用 C1–C7 保住了原版可辨识的材质特征（顶点色明暗、车身反射、夜窗自发光、雾、贴花、玻璃 tint）。P0 即可拿到 60% 引用覆盖的可见成果，P1 到 94.4%。
2. **Tier B 作为可切换参考渲染器**：只在两种场景需要：①要"原版观感验收/A-B 截图"；②用户显式选择"经典模式"。它是公式正确性的唯一裁判，但不应成为默认（失去阴影/探针/SSAO，2-pass 排序更脆弱）。
3. **最大风险与第一优先级**：不是材质公式，而是**色彩管线**（sRGB/tonemap/曝光）。建议 P0 的第一步就把 MaterialProbe + 灰卡 + `sun0/sun12` 两个预设的线性标定做完，再写族 shader；否则后面所有换算都会被"发白/发暗"淹没。
4. **两个子问题一句话结论**：`.mat` 的 ambient/diffuse/specular/shininess 在 PBR 中只作材质参数（Tier A）/光照乘子（Tier B），`ambient` 尤其不能当环境光；顶点色默认作为归一化 albedo 乘子（`clamp(2·COLOR)`），weight 族用 `COLOR.a` 作混合权重，AO 模式与丢弃都不作为默认。
5. 与 `04 §0` 的一句话结论合并：**"经典/原版观感"必须走 Tier B；"接入 Godot 光照/反射/PBR"走 Tier A+；两者共用同一份 `MaterialSpec`，只在 shader 选择与少量 uniform 上分叉。**
