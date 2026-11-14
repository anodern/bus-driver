# Scania TDS（2012）eut2 着色器移植与 bus 族对照

> 目标：把 Scania TDS 2012 数据包里 `automat/**/*.mat` 的 `eut2.*` 受光材质按原版参数模型
> 移植到本项目，并给出与既有 Bus Driver (2007) `bus.*` 移植族的逐项对照。
> 数据来源：`I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator`（`base.scs` / `def.scs`，
> 通过 `GamePaths.Vfs` 读取，见 [docs/scs-scania-formats.md](scs-scania-formats.md)）。

## 1. 两代材质模型的差异

| | Bus Driver (2007) | Scania TDS (2012) / ETS2 早期 |
|---|---|---|
| `.mat` 格式 | text SII（同样是文本，不是二进制） | text SII |
| 效果名 | `bus.dif_spec`、`bus.dif_spec.add.env`、`bus.none_spec…` | `eut2.dif.spec`、`eut2.dif.spec.add.env[.paint\|.nofresnel]`、`eut2.glass`、`eut2.dif.lum`、`eut2.dif.spec.decal.over`、`eut2.shadowonly` … |
| 光照模型 | 固定色族：`color = 2·D·tex + tex.a·S + f·tex.a·environment·cube(R)` | 逐材质参数：`color = tex·diffuse·AO + tex.a·specular·LIT(N·H, shininess) + f·env_factor·cube(R)` |
| 材质参数 | 参数少、常量写死在 shader 里 | `diffuse` / `specular` / `shininess` / `add_ambient` / `env_factor` / `tint` / `tint_opacity` 逐材质给出 |
| 顶点色 | 无（引擎常量 2 吸收在公式里） | PMG 里烘焙的灰度 AO（0..128，`gain=2` 还原到 0..1） |
| 反射 | 依赖 Sky/ReflectionProbe/SSR（`bus` 移植默认如此） | 材质自带 `vehicle_reflection.tobj` 6 面立方图，`env_factor` 控制强度 |
| 车漆 | `car_colors.def` 运行时选择，`tex.a` 作遮罩 | `paint_job/*.sii` 的 `base_color`，`.paint` 变体里 `tex.a` 是漆面遮罩 |

两代都遵循同一条关键约定：**base 贴图的 alpha 通道不是透明度，而是"可上漆/可反光"遮罩**。
`eut2.dif.spec` 的 `tex.a` 同时进入高光项（`tex.a·S`），而 `.paint` 变体的 `tex.a` 用来混合车漆色。
Scania 的 `color.tobj` 正是这样一张"白色 + 漆面 alpha 遮罩"的贴图：格栅、塑料件 alpha≈0，
所以它们在原版里没有高光、也不会上漆——本项目既有 `bus` 族早就用 `use_specular_mask` 复刻了
`tex.a·S`，这正是本次移植后两者观感高度一致的原因（见 §5）。

## 2. 原版 eut2 公式（移植依据）

```
AO      = clamp(POLY.rgb × 2, 0, 1)                  // PMG 顶点色，烘焙 AO
base    = tex.rgb × diffuse × AO
painted = mix(base, base × paint_color, paint_mask)  // paint_mask = tex.a（.paint 变体）
spec    = tex.a × specular × LIT(N·H, shininess)     // dif_spec：tex.a 是镜面遮罩
env     = f × env_factor × cube(R)                    // add.env 族
          f = 1（nofresnel）或 sat((1-N·V)·fresnel_scale + fresnel_bias)
ambient = add_ambient ? sun.ambient × 小系数 : 0     // 背光面补光，防止死黑
```

`shininess → roughness` 用与既有移植一致的换算：`clamp(sqrt(2/(shininess+2)), 0.15, 0.95)`；
立方图按 roughness 选 mip（`env_lod = roughness × 6`），高光越散反射越模糊。

## 3. 实现

| 文件 | 作用 |
|---|---|
| `shaders/materials/scs_eut2_surface.gdshader` | eut2 受光表面族（dif.spec / dif.spec.shadow / weight / add.env[.paint\|.nofresnel]） |
| `src/materials/ScaniaMaterialFactory.cs` | `eut2.*` 材质分流：受光表面走新 shader；玻璃/贴花/自发光/阴影面复用已移植 bus 族 |
| `src/core/fs/MatFile.cs` | 新增解析 `add_ambient` / `reflection` 两个 eut2 字段 |
| `src/materials/MatMaterialFactory.cs` | Modern profile 先尝试 `ScaniaMaterialFactory.TryCreate`，否则回落原 `MaterialConverter` |
| `src/tests/ScaniaTruckTestScene.cs` | 自检断言材质链计数（`surface≥8`、`glass≥1`、`fallback=0`）并打印 `materials eut2 …` |

分流规则：

| 效果族 | 处理 |
|---|---|
| `Surface` / `SurfaceCutout` / `SurfaceDiffuse`（`eut2.dif.spec*`、`*.weight`） | `scs_eut2_surface` |
| `SurfaceEnv`（`*.add.env`、`*.add.env.paint`、`*.add.env.nofresnel`） | `scs_eut2_surface` + 立方图环境项 + 车漆遮罩 |
| `Glass`（`eut2.glass`） | 复用 `glass_tint.gdshader`（含 `vehicle_reflection` 加法反射 pass） |
| `DecalOver`（`eut2.dif.spec.decal.over`） | 复用 `pbr_decal_over.gdshader` |
| `Emissive`（`eut2.dif.lum`） | 复用 `pbr_emissive.gdshader` |
| `ShadowPass`（`eut2.shadowonly` / `eut2.fakeshadow`） | 完全透明（见 [阴影投影网格](scs-scania-formats.md#阴影投影网格eut2shadowonly--eut2fakeshadow)） |

`ScaniaMaterialFactory` 计数（无头自检输出）：
`eut2 surface=20 glass=2 decal=0 emissive=0 shadow=5 fallback=0 enabled=True`（`truck.pmd` 27 个可见实例）。
A/B 开关：`BUSDRIVER_SCANIA_EUT2=0` 可关闭整条 eut2 链，退回 bus 族（用于对照与回归）。

## 4. 与 bus 族的逐项对照

| 维度 | bus 移植族（`bus.*`） | eut2 移植族（Scania 2012） |
|---|---|---|
| 效果名语义 | 由反推的原版 shader 名硬编码分支（`dif_spec`、`add.env`、`paint`…） | 由 `eut2.*` 名称 token 驱动（`dif/spec/env/paint/nofresnel/decal/lum/shadow`），参数全部来自 `.mat` |
| 漫反射 | `2·D·tex`，`2` 由 `vertex_color_gain=2` 吸收 | `tex·diffuse·AO`，`diffuse` 逐材质；顶点色是真实 AO |
| 高光 | `tex.a·S`，`use_specular_mask` 控制 | `tex.a·specular`，镜面颜色逐材质（0…1.5） |
| 粗糙度 | 由 `dif_spec` 名称给固定档 | 逐材质 `shininess` 换算 |
| 环境反射 | 默认交给 Godot Sky/SSR；3 段式 `vehicle_reflection` 默认不挂，`BUSDRIVER_LEGACY_ENV=1` 才采样重建后的立方图 | 采样材质自带 `vehicle_reflection`（3 段式柱面已重建为 cube，见 [材质契约 §4.8](material-shader-contract.md#48-环境立方图3-段式柱面环境的识别与重建2026-11-14)），`env_factor` 逐材质 |
| 车漆 | `car_colors.def` + `tex.a` 遮罩 | `paint_job` 的 `base_color` + `.paint` 变体的 `tex.a` 遮罩 |
| 顶点色 | 参与漫反射 | 参与漫反射（烘焙 AO） |
| 阴影网格 | 无对应族（bus 数据无 shadowonly） | `eut2.shadowonly/fakeshadow` 透明化，避免白色投影面 |
| 玻璃/贴花/自发光 | 已有族 | 直接复用（同一 shader，不再写第二套） |

结论：两代模型在"高光遮罩 + 车漆遮罩 + 环境项"上是同一套思路，bus 移植族是对 2007 版
`bus.*` 常量公式的反推近似，eut2 移植族则把 2012 版的逐材质参数完整暴露出来；因此同一辆
Scania 卡车在两条链下的静态外观非常接近（§5），差异集中在环境反射的实现方式与逐材质高光强度上。

## 5. A/B 验证

```powershell
# 新 eut2 链（默认）
$env:BUS_DRIVER_BASE='I:/SteamLibrary/steamapps/common/Scania Truck Driving Simulator'
$env:BUSDRIVER_SCANIA_CAPTURE='D:/tmp/scania_eut2.png'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --fixed-fps 60 scenes/dev/ScaniaTruckTest.tscn

# 对照：关闭 eut2 链，走既有 bus 族
$env:BUSDRIVER_SCANIA_EUT2='0'
$env:BUSDRIVER_SCANIA_CAPTURE='D:/tmp/scania_bus.png'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --fixed-fps 60 scenes/dev/ScaniaTruckTest.tscn
```

| 项 | 结果 |
|---|---|
| 无头自检 | `ScaniaTruckTest PASS`（27 实例，`surface=20 glass=2 shadow=5 fallback=0`） |
| 同机位像素差（未加 `tex.a` 镜面遮罩时） | 2.17% 像素差，主要表现在格栅/塑料件偏亮（丢掉了 `tex.a·S`） |
| 同机位像素差（补上 `tex.a` 遮罩后） | **0.25%** 像素差（5,187 px，集中在玻璃/车漆边缘的反射细节） |
| 关闭 eut2 链的对照图 | 与移植前逐字节一致（`scania_variants_front.png` 同 sha256） |

截图（`recon/scania-truck/`，本地证据目录不入库）：`eut2-front.png`、`bus-front.png`、`eut2-vs-bus.png`。

## 6. 限制与后续

- `SurfaceEnvAlpha`（`tintadd` 等半透明环境变体）仍走 bus 族；玻璃的内部反射 pass 也仍是 bus 实现。
- 立方图面序未逐面校验（`DdsTextureFactory.CreateCubemap` 按存储顺序），若个别角度反射上下颠倒，优先检查这里。
- 未移植法线贴图（Scania TDS 数据里车辆材质基本没有 normalmap），未做 HDR/Bloom 标定；`env_strength=0.45` 是 LDR 场景下的观感标定，不是原版数值。
- LOD 切换、更多配件组合、仪表/内饰 `.pma` 驱动仍是既有缺口（见 scs-scania-formats.md §已知缺口）。
- `BUSDRIVER_MATERIAL_DEBUG=1` 可打印逐材质分流日志（`[eut2] surface …` / `[bus] …`），用于排查未覆盖的 effect。

## 7. 实验：让 Bus Driver 车辆改用 eut2 受光表面着色器

`BUSDRIVER_SCANIA_EUT2_FOR_ALL=1`（默认关闭）会把所有受光表面族材质（含 `bus.*`）都交给
`scs_eut2_surface.gdshader`，用于回答"bus 车辆改用 Scania 着色器能否正常渲染"。实测（`scenes/dev/VehicleLoadTest.tscn`，
`BUSDRIVER_VEHICLE_SII` 选车，默认轨道相机）：

| 车辆 | 分流材质 | 与 bus 族的像素差 | 现象 |
|---|---|---|---|
| `remark`（默认） | 14×`bus.dif_spec.add.env` + 5×`bus.dif` | **0.00%**（maxdiff 8） | 外观一致 |
| `avenue1` | 10×`bus.dif_spec.add.env` + 9×`bus.dif_spec` + 4×`bus.dif_opac.add.env` | 1.05%（21,731 px，集中在车窗） | **挡风玻璃变不透明纯黑**，车内不可见 |

原因：`bus.dif_opac.add.env` 是两 pass 的半透明环境族（pass1 over 混合 + pass2 加法环境项，见
`MaterialConverter` 的 `IsDifOpacEnv` 分支），而 `scs_eut2_surface` 是单 pass 不透明着色器，没有
`ALPHA`/混合语义；另外 bus 材质的环境反射走场景/legacy env，而 eut2 着色器的 `env_cube` 需要材质自带
`ReflectionTobj`，bus 材质在分流日志里是 `env=False`。

结论：**不透明受光表面可以直接复用该着色器（外观基本一致），但透明/半透明族（`dif_opac`、`tintadd`、
`*.a`）不能**；玻璃、贴花、自发光、阴影面本来就转发给 bus 族，因此该开关只适合做实验/对照，不建议作为
bus 车辆的默认路径。若要统一，需要给 `scs_eut2_surface` 增加 alpha-blend 变体并补全局环境反射兜底。
