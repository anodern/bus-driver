# 03 巴士 / 车辆效果族着色数学重建（`base/effect/bus`）

> 范围：`base/effect/bus/`（车辆、建筑、天空、水面、投影、灯光、无纹理）。方法：静态读取效果定义 `.rfx`、渲染状态 `.rs`、纹理槽 `.ts`、着色程序文本 `.vp/.fp/.nvfp/.nvrc/.atifs/.fgl/.vgl`，并与材质 `.mat`、全局 `.def/.sii` 交叉验证常量来源。
> 证据分级：**✅ 实测**＝文件中可直接读到的指令/数据行；**🔶 强推断**＝数据强关联、但引擎绑定代码不在数据内；**❓ 未证实**。

## 0. 速查结论（TL;DR）

- 车辆光照 = **1 盏方向光 sun + 1 盏车辆聚光灯 truck**，逐顶点计算（`arb2/nv*` 路径）；`arb/arb1` 由固定功能硬件完成同一件事。
- 最终颜色 = `fog( 2 × diffuseOut × baseTexture + specularOut + envTerm )`。`2×` 是过亮合成系数：`.fgl` 写作 `result = 2 * primary * tex[0]`，`.nvrc` 写作 `scale_by_two()`，`.fp` 写作乘以常数 2。
- 雾 = `sat(exp(-(fogDensity·d)²))`，`d = -z_es`；程序里的 `1.4423828 ≈ log₂(e)` 把 `exp` 改写成 `exp2`。
- 环境反射两种：有 Fresnel（`dif_spec.add.env`：`f = sat((1-N·R)·fresnel.w + fresnel.z)`）；无 Fresnel、只用 gloss 图 α（`dif_mask.add.spec.add.env`，车漆主体）。
- 车漆主体 = `bus.paint.dif_mask.add.spec.add.env`（405 个材质引用，全库最多）：`painted = base·paint_color`，`mix = lerp(base, painted, base.a)`，最终 `2·(D·mix + gloss.a·S) + gloss.a·environment·cube`（注意 `2×` 同时作用于漫反射与镜面，**不**作用于环境项）。
- 材质 `ambient/diffuse/specular/shininess/tint/tint_opacity/env_factor` 不出现在程序里，由引擎调制进常量；`specular.w` 在 `LIT` 里被当作高光指数 = `shininess`（🔶）。
- 现代路径只有 4 个效果 2 pass（`dif_opac.add.env`、`none_spec.add.env.tintadd`、`dif.a.asmooth`、`flat.dif.a.asmooth`）；其余族在旧路径的 2 pass 已合并——**移植按现代单 pass 语义实现**。

## 1. 数据清单与统计

### 1.1 文件构成（`base/effect/bus` 递归，共 2107 个文件/1388 个效果）

| 扩展名 | 数量 | 作用 |
|---|---:|---|
| `.rfx` | 1388 | 效果定义：class/flags/technique/pass/state/texture/程序引用 |
| `.vp` / `.fp` | 215 / 44 | ARBvp1.0 / ARBfp1.0 **文本**汇编 |
| `.nvfp` / `.nvrc` / `.atifs` | 22 / 47 / 22 | NV fp30/fp40、NV 寄存器组合器（带作者注释）、ATI 片元汇编，均为**文本** |
| `.fgl` / `.vgl` | 47 / 138 | SCS 片元/顶点语言源码（固定功能路径，含 combine 伪代码） |
| `.vso` / `.pso` | 86 / 44 | D3D9 SM2/SM3 二进制程序（不可读） |
| `.rs` / `.ts` | 38 / 14 | 渲染状态（depth/cull/alpha/blend）/ 纹理槽绑定 |
| `.sii` / `.txt` | 2 | `defaults.sii` 参数包、`effect_alias.txt` 别名 |

### 1.2 十个渲染 path（每个 `.rfx` 固定 10 个 technique）

| path | 顶点 | 片元 | 性质 |
|---|---|---|---|
| `arb` / `arb1` | GL1.x 固定功能（`.vgl` 仅声明 POSITION/NORMAL/COLOR0/TEXCOORD+矩阵） | 固定功能纹理 combine（`.fgl`） | 无手工光照 |
| `arb2` | ARBvp1.0 手写 | ARBfp1.0 手写 | **现代参考路径，文本最全** |
| `nv1x` | 固定功能顶点 + NV1x RC | `.nvrc` | 半固定功能 |
| `nv2x` | ARBvp1.0 | `.nvrc` | 现代 |
| `nv3x` / `nv4x` | ARBvp1.0 / vp40 | `.nvfp`(fp30) / fp40 | 现代 |
| `r2xx` / `sm2x` / `sm3x` | ARBvp1.0 / SM 二进制 | `.atifs` / `.pso` | 现代（ATI / D3D9） |

`arb2` 与 `nv3x/nv4x/r2xx` 在光照/雾/反射数学上一致（下文逐族互证；个别族的 α 细节有 path 差异，见 §5.1 注），移植以 `arb2` 为准即可（✅）。

### 1.3 效果族规模（`.rfx` 数，按目录）

| 目录 | rfx | 语义 | 目录 | rfx | 语义 |
|---|---:|---|---|---:|---|
| `dif` | 322 | 单纹理漫反射（全后缀变体） | `dif_lum` | 130 | 漫反射 + 贴图 α 作亮度 |
| `dif_spec` / `dif_spec_add_env` | 65 / 65 | 镜面 / 镜面+反射（Fresnel） | `dif_over_dif_opac`、`dif_spec_over_dif_opac`、`dif_opac_over_dif_opac` | 256 / 128 / 40 | 双纹理 α 覆写 |
| `dif_weight_dif` | 256 | 双纹理按**顶点色 α** 混合 | `dif_spec_weight` | 64 | 单纹理 + 镜面 |
| `dif_spec_weight_weight_dif_spec_weight` | 8 | 双纹理（顶点 α）+ 镜面 | `dif_spec_weight_mask_dif_spec_weight`、`dif_spec_mask_dif_spec` | 4 / 4 | 三纹理（mask.α）+ 镜面 |
| `dif_mask_add_spec_add_env` | 2 | 车漆/漆面主体 | `dif_opac_add_env`、`none_spec_add_env` | 1 / 1 | 玻璃（两 pass） |
| `water` / `sky` / `projection` / `light` / `untextured` | 1 / 2 / 6 / 1 / 32 | 特殊族 | 合计 | 1388 | — |

### 1.4 材质引用统计（`base/**/*.mat` 首行 `material : "..."`）

材质共 **3550** 个、仅 **90** 个不同的效果名；以 `bus.` 开头 **3063**。名字带 `.fx` 后缀 **3248**（引擎按去 `.fx` 后的名字查效果）。核对全部 material 名与 `base/effect` 效果名后：`bus.*` 中有 5 个材质引用的 3 个名字无同名效果（`bus.dif_spec.env`×2、`bus.dif_spec.nm_offs`×2、`bus.dif_spec.add.env_nofresnel`×1，❓）；其余未解析材质属于 `ui`(272)、`wos.*`(177)、`road`(4)、`vegetation`(1)、`eut.*`(2)——它们的效果文件不在 `base/effect` 树（本报告不覆盖）。`bus.none/bus.flare/bus.sign` 是别名（`effect_alias.txt:1-3`）。

| 材质名（去 `.fx`） | 引用 | 说明 | 材质名 | 引用 | 说明 |
|---|---:|---|---|---:|---|
| `bus.dif_spec.add.env` | 522 | 车体/场景：漫反+镜面+反射 | `bus.dif_spec` | 441 | 车体/零件 |
| `bus.paint.dif_mask.add.spec.add.env` | 405 | **可喷漆车体主体** | `bus.dif` | 303 | 单纹理漫反 |
| `bus.dif_lum` | 267 | 夜间自发光（窗/灯箱） | `bus.building.add.env.day` | 228 | 白天建筑+反射 |
| `bus.none_spec.add.env.tintadd` | 100 | 玻璃（tint+反射） | `bus.dif.weight.dif.tg1` | 87 | 路面双纹理（顶点 α） |
| `bus.dif_spec.add.env.tintadd` | 66 | 彩色玻璃 | `bus.dif.a` | 53 | α 测试植被/贴片 |
| `bus.dif_spec.weight.tg0` | 42 | 单纹理 + 平面 UV | `bus.dif_spec.weight.weight...tg1` | 40 | 双纹理 + 顶点 α |
| `bus.paint.dif_spec.add.env` | 33 | 可喷漆+反射 | `bus.building.day` / `...add.env.night` | 27 / 24 | 建筑昼/夜 |
| `bus.dif_opac.add.env` | 9 | 车窗（半透明） | `bus.water`/`bus.sky`/`bus.light.mult`/`bus.projection.zeq.*` | 2/2/1/3 | 特殊材质 |

`.mat` 属性出现次数：`specular` 2955、`shininess` 2955、`ambient`/`diffuse` 2880、`tint` 2427、`aux[1]` 136、`tint_opacity` 112、`matter` 66、`aux[0]` 50、`env_factor` 39、`queue_bias` 18；纹理槽共 5677 个（1 槽 1485、2 槽 1223、3 槽 455）。

## 2. 效果结构：`.rfx` / `.rs` / `.ts` 三层

```
effect "bus.dif_spec" { render {
  class: "bus_single_textured"  flags: 134217728  technique_count: 10
  technique { predicate { path: arb2 }  pass_count: 1  pass {
    state_setup:   "/effect/bus/rs/x_xxxxx_none.rs"      # depth/cull/alpha/blend
    texture_setup: "/effect/bus/ts/single_textured.ts"   # 槽位 → material.texture[i]
    vertex_setup:  "/effect/bus/dif_spec/arb2.vp"
    fragment_setup:"/effect/bus/dif_spec/arb2.fp" } } } }
```
（✅ `dif_spec/bus.dif_spec.rfx:1-55`）

- `.ts` 只做槽位映射：`single_textured`(base)、`single_textured_env`(reflection)、`double_textured`(base+over)、`double_textured_env`(base+reflection)、`triple_textured`(base+mask+over)、`triple_textured_env`(base+spec+reflection)、`triple_textured_env_1/2`（旧路径两 pass 拆分）、`untextured`。✅ `ts/*.ts`
- `.rs` 只做状态：`depth{func,write,offset}` / `cull{face}` / `alpha{func,ref}` / `blend{src,dst}`。✅ `rs/*.rs`
- **同一效果不同 path 的 pass 数可以不同**（移植最容易踩的坑）：

| 效果 | 1 pass 的 path | 2 pass 的 path | 证据 |
|---|---|---|---|
| `dif_mask.add.spec.add.env`（含 paint） | arb、arb2、nv2x+、r2xx、sm* | **arb1、nv1x**（`triple_textured_env_1/2.ts`） | `.../bus.dif_mask.add.spec.add.env.rfx:13(arb),29(arb1),53(arb2),69(nv1x)` |
| `dif_spec.add.env`（含 paint/building） | 除 arb1 外全部 | **仅 arb1**（第二 pass 加 `*_none_2_add.rs`） | `.../bus.dif_spec.add.env.rfx:13,29,53` |
| `dif_spec.mask.dif_spec` / `weight.mask` | 其余 path | **arb1、nv1x** | 同型（目录内 `arb1_1/arb1_2`） |
| `dif.a.asmooth` / `flat.dif.a.asmooth` | — | **全部 10 个 path** | `dif/bus.dif.a.asmooth.rfx:14,38,62,...` |
| `dif_opac.add.env` / `none_spec.add.env.tintadd` | 仅 `arb`（1 pass） | **其余全部** | `dif_opac_add_env/...rfx:30,54,78`、`none_spec_add_env/...rfx:30,54,78` |

补充：`bus.dif.over.dif_opac` / `bus.dif_spec.over.dif_opac` / `bus.dif_opac.over.dif_opac` 全部 path 都是 **1 pass**（`x_xxxxx_none.rs` + `double_textured.ts`，仅 arb 旧路径用 `single_textured.ts`），区别只在片元公式与混合状态（§8）；`dif_opac.over.dif_opac` 另有 `tm0.tm1` 纹理矩阵变体（flags 12288，✅ `dif_opac_over_dif_opac/bus.dif_opac.over.dif_opac.tm0.tm1.rfx:6`）。

## 3. 常量的来源分层（“常量从哪来”）

### 3.1 参数包（效果级全局，`defaults.sii`）

`base/effect/bus/defaults.sii:6-16` 定义 7 个默认参数包：`.camera`、`.model`、`.fog`、`.scene_light`、`.truck_light`、`.paint`、`.texcoord`；同名包类型见 `:21-65`（`pp_fog`、`buspp_scene_light`、`buspp_truck_light`、`buspp_paint`、`buspp_texcoordinate`）。这解释了常量语义命名空间：`sun.*`←scene_light、`truck.*`←truck_light、`paint_color`←paint、`fog_color`←fog。

### 3.2 全局光照 / 天空数据

| 常量 | 来源 | 证据 |
|---|---|---|
| `sun.es_direction` | `sun_data.def` 每行 sun direction 列（如 `0.00 -0.95 -1.00`） | ✅ `def/sun_data.def:7,9` |
| `sun.ambient/diffuse/specular` | `sun_data.def` 三列（0–255；>255 即过亮，如 406） | ✅ `sun_data.def:9,32,47,94` |
| `environment`（反射环境色） | `sun_data.def` environment 列（如 `64 163 255`） | ✅ `sun_data.def:7,32` |
| `fog_color.rgb` / `.a` | `sky_data.def` fog color / fog density 列（如 `140 133 154` / `0.001500`） | ✅ `def/sky_data.def:7,9-22` |
| `paint_color` | 39 色车身色表（`color0..38`） | ✅ `def/car_colors.def:1-48` |
| `truck.*`（车头聚光灯） | 数据内无配置，推断引擎/载具逐帧填入 | 🔶 `defaults.sii:49-52` |

`sun_data.def` 列头：`ambient | diffuse | specular | environment | skybox clr | sun direction | lamps | night | sun model`（`:7`）；共 37 个太阳预设（`sun_count:37`，`sun0..sun36`，`:5`）；`lamps`/`night` 的作用未展开（❓）。

### 3.3 材质级参数（`.mat`）

`.mat` 形如 `material : "<effect>.fx" { texture[i] / ambient / diffuse / specular / shininess / tint / tint_opacity / env_factor / aux[i] / matter / queue_bias }`（✅ `automat/00/4e799d.mat:1-3`、`automat/00/0dfa98.mat:1-8`、`automat/2f/f50917.mat:1-13`）。

| `.mat` 字段 | 去向 | 依据 |
|---|---|---|
| `ambient/diffuse/specular` | 乘进 `sun.ambient/sun.diffuse/sun.specular`（及 truck 对应项）RGB | 🔶 程序无别的材质光常量；数值多 ≤1（specular 少数 >1 作增强） |
| `shininess` | `sun.specular.w` / `truck.specular.w` = `LIT` 高光指数 | 🔶 值 1/4/16/50/100 与 `LIT.w` 语义吻合（100 出现 1747 次） |
| `env_factor` | `environment = sun_data.environment/255 × env_factor` | 🔶 只出现在 `*.add.env` 材质（39 个） |
| `tint` + `tint_opacity` | `tint = (tint.rgb, tint_opacity)`：着色器常量（`dif_opac`/`none_spec` 族）或 `glBlendColor`（单 pass `*tintadd` 族） | 🔶 `tint_opacity` 只见于 tintadd/opac 材质（112 个），值 0.1/0.55/1 = 玻璃透明度 |
| `aux[0]` / `aux[1]` | `tg0/tg1` 的平面 UV 生成尺度 | 🔶 `*.tg0` 用 `aux[0]`、`*.tg1` 用 `aux[1]`，值为 {2,3,5,7,10,17,20} 类平铺数 |
| `matter` | 物理/音效材质分类（`material.db` 是 `road/grass/...` 枚举） | ✅ `base/material/material.db` |
| `queue_bias` | 渲染排序/深度偏移提示（具体值未知） | ❓ |

注意 `ambient` 几乎总为 1（2698/2880）、`diffuse` 也几乎总为 1（2671/2880），真正决定外观的是 `specular/shininess/tint/env_factor` 与贴图。

## 4. 顶点光照精确公式（`arb2`，`dif/arb2.vp`）

### 4.1 空间与输入约定

- `es` = **eye space（眼空间）**：`mv_matrix` 对象→眼空间，相机看 **-Z**；`sun.es_direction`、`truck.es_position/direction` 都在此空间（✅ `dif/arb2.vp:16-28` 的 `#var` + `DP4 ... c[5..7]`）。
- 法线变换：`N = (dot(n,row0_MV), dot(n,row1_MV), dot(n,row2_MV))`，**无逆转置、无归一化**（`:54-56`），隐含模型均匀缩放。
- `COLOR0`（顶点色）乘进最终 diffuse（`:86`），α 原样传给像素 α（`:94`）。

### 4.2 指令级展开（`dif/arb2.vp:41-94`）

| 行 | 指令 | 数学含义 |
|---:|---|---|
| 41-45 | `DP4 R0.xw,c[7]` → `MOV R0.z` → `DP4 R0.x,c[5]` → `DP4 R0.y,c[6]` | `P_es = MV·p`；`z_es` 同时留在 `R0.w` |
| 46 | `ADD R0.xyz, -R0, c[13]` | `L_t = truck.es_position - P_es`（顶点→车灯） |
| 47-49 | `DP3`+`RSQ`+`MUL` | `d = |L_t|`，`L̂_t = L_t/d`（`R1.w = 1/d`） |
| 50-53 | `L̂_t+(0,0,1)` + `RSQ/MUL` | `H_t = normalize(L̂_t + (0,0,1))`（固定视线 +Z 近似） |
| 54-58 | `DP3 normal,c[7]/c[5]/c[6]` → `DP3 R3.x/y` | `N`；`NL_t = N·L̂_t`，`NH_t = N·H_t` |
| 59-63 | `DP3 -L̂_t,truck_dir` → `MAX` → `POW` → `LIT` → `MUL` | `spot = max(dot(-L̂_t,truck_dir),0)^truck.spot_exponent`；`TruckLIT = LIT(NL_t,NH_t,truck.specular.w)·spot` |
| 64-76 | `RCP`、`DP3 (1,d,d²),c[16]`、`RCP`、`(0,0,1)-sun_dir` 归一化 | `att = k0+k1d+k2d²`（truck.attenuation），存 `1/att`；`H_s = normalize((0,0,1)-sun.es_direction)` |
| 77 | `DP3 R0.x, R1, -c[9]` | `NL_s = N·(-sun.es_direction)` |
| 78-79 | `MUL` / `MAD`（truck 项） | `truckDiff = (spot/att)·(truck.ambient + truck.diffuse·max(NL_t,0))` |
| 80-83 | `MOV R0.z,c[12].w` / `LIT` / `MUL` / `MAD` | `sunDiff = sun.ambient + sun.diffuse·max(NL_s,0)`（`LIT.x=1` 供 ambient 项） |
| 84-87 | `ADD` / `MUL R2.z,c[19]` / `MUL·COLOR0` / `MAD` | 总 diffuse；`truckSpec = (spot/att)·truck.specular·TruckLIT.z`；输出 diffuse=`COLOR0·总漫反`，spec=`sun.specular·sunLIT.z + truckSpec` |
| 89 / 94 | `MOV fogcoord,-R0.w` / `MOV texcoord[1].w,color` | **`fog_coord = -z_es`**；α=COLOR0.a |

### 4.3 公式汇总

```
P_es = (MV·p).xyz ; z_es = (MV·p).z
N    = (dot(n,row0), dot(n,row1), dot(n,row2))          // MV 上 3×3，未归一化
L_s  = -sun.es_direction ; H_s = normalize((0,0,1)-sun.es_direction)
L_t  = truck.es_position - P_es ; d = |L_t| ; L̂_t = L_t/d ; H_t = normalize(L̂_t+(0,0,1))
NL_s = N·L_s ; NH_s = N·H_s ; NL_t = N·L̂_t ; NH_t = N·H_t
spot = max(dot(-L̂_t, truck.es_direction),0)^truck.spot_exponent
att  = truck.attenuation.x + truck.attenuation.y·d + truck.attenuation.z·d²
LIT(NL,NH,e) = ( 1, max(NL,0), (NL>0 ? max(NH,0)^clamp(e,-128,128) : 0), 1 )

diffuseOut  = COLOR0.rgb · ( sun.ambient.rgb + sun.diffuse.rgb·max(NL_s,0)
              + (spot/att)·( truck.ambient.rgb + truck.diffuse.rgb·max(NL_t,0) ) )
specularOut = sun.specular.rgb·LIT(NL_s,NH_s,sun.specular.w).z
              + (spot/att)·truck.specular.rgb·LIT(NL_t,NH_t,truck.specular.w).z
```
（✅ 逐指令对应上表；`LIT` 语义按 ARBvp1.0：`x=1, y=max(arg0,0), z=(arg0>0)?pow(max(arg1,0),clamp(arg2,-128,128)):0`）

要点：① sun 无衰减/无聚光；② truck 是车辆聚光灯，`spot` 与 `1/(k0+k1d+k2d²)` **同时**乘到 ambient/diffuse/specular 三项（连 truck.ambient 都被门控，`:78-79`）；③ 视线方向一律近似 +Z（`:50-53,66`），高光是“类正交近似”的 Blinn；④ `flat` 变体删 NORMAL 输入、用常数 `N=(0,1,0)`（`dif/nv3x_flat.vp:48-57,74-75`）：`NL_t=L̂_t.y`、`NL_s=-sun_dir.y`；⑤ `dif/dif_spec/dif_lum/untextured/sky` 的顶点程序**共用同一段光照代码**（✅ 逐行 diff 仅源码注释/texcoord 编号差异）。

### 4.4 `dif_spec.add.env` 额外计算的反射向量（`dif_spec_add_env/arb2.vp`）

| 行 | 数学 |
|---:|---|
| 83-86 | `V = normalize(-P_es)`（表面→眼） |
| 95-96 | `R = -2·N·(N·(-V)) - V = 2N(N·V) - V`（镜面反射，✅） |
| 99-105 | `texcoord[1] = env_matrix·R`，`texcoord[2] = env_matrix·N`（`env_matrix = texgen_1.env_matrix`, `:30`） |
| 106 | `fog_coord = -z_es` |

`env_matrix`、water 的 `texgen_0.gen_x/gen_y`、tg/tm 族的 `texmatrix_n` 都是**引擎提供的 4×4 常量**（✅ 程序 `#var`），用于立方体坐标/UV 生成。

## 5. 逐顶点 vs 逐像素：最终像素方程

| 项 | 位置 | 证据 |
|---|---|---|
| NL/NH/spot/att、反射向量 R | 顶点 | `arb2.vp:41-94` |
| cubemap 采样、Fresnel、纹理采样、α、雾 | 片元 | `arb2.fp` 全文 |
| 法线贴图扰动（仅 water） | 片元 | `water/arb2.fp:26-32` |

### 5.1 各族片元方程（`base = tex2D(texture_base,uv)`，`D = diffuseOut`，`S = specularOut`）

| 效果族 | 颜色（雾前） | α | 证据 |
|---|---|---|---|
| `dif` | `2·D·base.rgb + S` | `COLOR0.a·base.a` | `dif/arb2.fp:24-33` |
| `dif_spec` | `2·D·base.rgb + base.a·S` | `COLOR0.a·base.a` | `dif_spec/arb2.fp:24-34` |
| `dif_lum` | `mix( 2·D·base.rgb + S , base.rgb , base.a )` | `COLOR0.a·base.a` | `dif_lum/arb2.fp:25-36` |
| `dif_over_dif_opac` | `2·D·m + S`；`m = lerp(base,over,over.a)` | `COLOR0.a·base.a` | `dif_over_dif_opac/arb2.fp:27-39` |
| `dif_spec_over_dif_opac` | `2·D·m + base.a·S` | `COLOR0.a·base.a` | `dif_spec_over_dif_opac/arb2.fp:27-40` |
| `dif_opac_over_dif_opac` | `2·D·m + S`；`m = lerp(base,over,blend.w)`（RGB/α 都 lerp） | `COLOR0.a·m.a` | `dif_opac_over_dif_opac/arb2.fp:29-41`；`nv2x.nvrc:17-42` |
| `dif_spec_mask_dif_spec` | `2·D·m + m.a·S`；`m = lerp(base,over,mask.a)` | `COLOR0.a` | `dif_spec_mask_dif_spec/arb2.fp:31-45` |
| `dif_mask_add.spec.add.env` | `2·(D·mix + gloss.a·S) + gloss.a·environment·cube`；`painted=base·paint_color`，`mix=lerp(base,painted,base.a)` | `COLOR0.a` | `dif_mask_add_spec_add_env/arb2.fp:35-51` |
| `dif_spec.add.env` | `2·D·base + base.a·S + f·base.a·environment·cube`，`f = sat((1-N̂·R̂)·fresnel.w+fresnel.z)`；`2×` 只作用于漫反射项 | `COLOR0.a·base.a` | `dif_spec_add_env/arb2.fp:33-57` |
| `dif_spec_weight` | `2·D·base + base.a·S` | `COLOR0.a·base.a` | `dif_spec_weight/arb2.fp:24-34` |
| `dif_weight_dif` | `2·D·m + S`；`m = lerp(base,over,COLOR0.a)` | `base.a` | `dif_weight_dif/arb2.fp:27-39` |
| `dif_spec_weight_weight...` | `2·D·m + m.a·S`（m 的 RGB 按 `COLOR0.a` lerp） | ARB2/nv3x：`base.a`（ATI/`.nvrc` 注释写 `mix.a`，**path 间不一致** ❓） | `.../arb2.fp:27-40`；`nv2x.nvrc:16-42`；`r2xx.atifs:35-37` |
| `untextured` / `light` | `2·D + S` / `COLOR0.rgb`（无纹理） | `COLOR0.a` | `untextured/arb2.fp:20-28`、`light/arb2.fp:21-27` |

> `dif` 与 `dif_spec` 的**顶点程序完全相同**（仅 Cg 源注释不同），差别只在片元程序是否把 `S` 乘 `base.a`。多数 `bus.dif` 材质 `specular=0`，所以视觉上“无高光”。
> 另有一处实测差异：`dif_spec_weight` 族的顶点程序把 specular 输出再乘 `COLOR0·diffuseOut`（`dif_spec_weight/arb2.vp:86-89`），与 `dif_spec` 不同；原因不明，疑似原数据的历史遗留（❓）。

### 5.2 雾混合（所有族共用）

```
d       = -z_es                                   // 眼空间前向深度
x       = (d · fog_color.a)² · 1.4423828
fog     = sat( exp2(-x) ) = exp( -(d·fog_color.a)² )     // ∈ (0,1]
out.rgb = mix(fog_color.rgb, color, fog)
```
（✅ `dif/arb2.fp:26-32`：`MUL(fogcoord,fog_color.w)`→`MUL(-x,x)`→`MUL(1.4423828)`→`ADD(-fog_color)`→`EX2_SAT`→`MAD(fog,color,fog_color)`）

- `1.4423828 ≈ log₂e`（精确 1.4426950，fastprecision 截断；`2^(log2e·y)=e^y`）。✅
- `fog_color.a` = 雾密度（`sky_data.def` fog density 0.0010–0.0140）；`fog_color.rgb` = 雾色/255（`140 133 154` 等）。✅
- `EX2_SAT` 把结果 clamp 到 [0,1]：近处 fog→1（原色），远处 fog→0（纯雾色）。✅
- 旧路径由 GL 固定功能雾实现同一物理模型；现代路径的 `.nvrc` 中同一处注释写作 `fog_exp2(sum, fog_color, ...)`（`dif_spec/nv2x.nvrc:33-35`），天空/水面同样套用（`sky/arb2.fp:33-40`、`water/arb2.fp:35-42`）。✅

## 6. 环境反射（`add.env` 族）

### 6.1 有 Fresnel：`dif_spec.add.env`

```
R_es = 2N(N·V) - V ; V = normalize(-P_es)          // 眼空间
R' = env_matrix·R_es ; N' = env_matrix·N
f  = sat( (1 - normalize(N')·normalize(R'))·fresnel.w + fresnel.z )
envTerm = f · base.a · environment.rgb · texCUBE(texture_reflection, R').rgb
color   = 2·D·base.rgb + base.a·S + envTerm        // 再套雾
α       = COLOR0.a·base.a
```
（✅ `dif_spec_add_env/arb2.fp:33-57`；`fresnel` 是 float4：`.w` 缩放、`.z` 偏置）

**`nofresnel` 变体**：材质 `bus.dif_spec.add.env_nofresnel.fx`（`automat/kk/cinzax.mat`）在 `base/effect` 下无同名效果；推断为“反射不乘 Fresnel（取 1）”，实现未随数据提供（❓）。

### 6.2 无 Fresnel、gloss 图加权：`dif_mask.add.spec.add.env`（车漆主体）

```
painted = base.rgb · paint_color.rgb
mixRGB  = lerp(base.rgb, painted, base.a)          // base.a 作“漆面遮罩”
gloss   = tex2D(texture_spec, uv0).a               // 光泽图只用 α
color   = 2·(D·mixRGB + gloss·S) + gloss·environment.rgb·cube
α       = COLOR0.a
```
（✅ `dif_mask_add_spec_add_env/arb2.fp:35-51`：`MAD 2×` 的 `2` 在整条 `D·mix + gloss·S` 之外，环境项不乘；`nv2x.nvrc:22-56` 的注释逐句对应：`env_reflection = environment * texture_reflection`、`painted = baseTex.rgb * paint_color.rgb`、`mix = lerp(baseTex.rgb, painted, baseTex.a)`、`sum = expand_rgb(diffuse)*mix + expand_rgb(specular)*spec_map`）

- 反射向量来自 `texgen_2.env_matrix`（`arb2.vp:30,99-105`）；`texture_spec` 与 base **共用 uv0**（`arb2.vp:103`）。
- 该族无 `fresnel` 常量（`arb2.fp:10-15`）：反射强度 = `environment(×env_factor)` × gloss.a。
- `bus.paint.*` 与非 paint 版本**共用同一套 shader**，差异只有 `.rfx` flags（paint 版 2048）与引擎是否绑定 `paint_color`（`bus.paint.dif_mask.add.spec.add.env.rfx:6`）：非 paint 版 `paint_color` 只能取白/1（🔶）。

### 6.3 两 pass 变体（`none_spec.add.env.tintadd` / `dif_opac.add.env`）

pass1 只负责漫反射/透明度，pass2 只负责 `S + f·environment·cube`：

```
dif_opac.add.env     pass1: color = fog(2·D·base·tint.rgb) ; α = base.a·tint.a   → over
none_spec.add.env    pass1: color = fog(2·D·tint.rgb)      ; α = tint.a          → over
两者                 pass2: color = fog(S + f·environment·cube)
dif_opac pass2 α = COLOR0.a；none_spec pass2 α = COLOR0.a·base.a                 → add
合成：dst' = α1·color1 + (1-α1)·dst ; dst'' = α2·color2 + dst'
```
（✅ `none_spec_add_env/arb2_1.fp:22-30`、`arb2_2.fp:29-52`、`dif_opac_add_env/arb2_1.fp:26-36`、`arb2_2.fp:29-48`；`none_spec_add_env/nv2x_2.nvrc:26-61` 注释 `sum = v.specular + fresnel*env_part`、`opacity = diffuse.a*baseTex.a`）

## 7. `dif_lum`：贴图 α = 亮度（自发光）掩码

```
lum = mix( 2·D·base.rgb + S , base.rgb , base.a )
```
- `base.a=1` 的像素直接用贴图原色（不受光 = 自发光）；`base.a=0` 正常受光。✅ `dif_lum/arb2.fp:25-36`；`nv2x.nvrc:27-38` 注释 `luminous = lerp(sum, baseTex.rgb, baseTex.a)`。
- α = `COLOR0.a·base.a`（`:36`）。变体：`.a`=α 测试，`.add/.over`=混合模式。
- `bus.building.night` 用 `dif_lum`；`bus.building.add.env.night` 名字带 env，但 `.rfx` 全 10 path 都引用 `dif_lum/*` + `single_textured.ts`（✅），材质的 `texture[1]`（反射图）在该效果中**未被使用**。
- 移植注意：这类贴图 α 不是“透明”，是“夜间亮窗遮罩”，不能当透明通道处理。

## 8. 多纹理 / 多 pass / paint / weight / opac 语义

| 族名片段 | 数学语义 | 证据 |
|---|---|---|
| `over` | `m = lerp(A,B,B.a)`：B 的 α 作覆写权重 | `dif_over_dif_opac/nv2x.nvrc:16-22` |
| `mask` | `m = lerp(A,B,mask.a)`：第三张图 α 作遮罩 | `dif_spec_mask_dif_spec/nv2x.nvrc:20-30` |
| `weight` | `m = lerp(A,B,COLOR0.a)`：**顶点色 α** 作双纹理权重（路面/草地过渡） | `dif_weight_dif/nv2x.nvrc:16-22`、`arb2.fp:29-30` |
| `paint` | `painted = base·paint_color`，按 `base.a` lerp | §6.2 |
| `opac` | 半透明两 pass（pass1 over 写颜色，pass2 add 加 spec/env，均先过雾） | §6.3 |
| `tintadd` | 材质 tint 参与合成：单 pass 族用 `blend(dst=const_color)`（glBlendColor=tint），多 pass 族用着色器 `tint` 常量 | `rs/x_xxxxx_tintadd.rs:12-16`；`dif_spec_add_env/arb2.fp`（无 tint）vs `none_spec_add_env/arb2_1.fp:16,23-30`（有 tint） |
| `dif_opac_over_dif_opac` | 两纹理按 `blend` uniform 的 `.w` 混合（与 sky 的 blend 同型） | `dif_opac_over_dif_opac/arb2.fp:32`、`nv2x.nvrc:18-28` |

`tintadd` 示例：`bus.dif_spec.add.env.tintadd` 单 pass、状态 `x_xxxxx_tintadd.rs`，`dst' = α·src + tint·dst`（✅ `rs/x_xxxxx_tintadd.rs`；材质玻璃 `automat/03/bfd841.mat`，tint≈`0.76,0.91,1.0`）。`bus.none_spec.add.env.tintadd` 两 pass，tint 走着色器常量（`arb2_1.fp:23`），`tint_opacity→tint.a` 控透明度。

## 9. 特殊族

### 9.1 `water`（水面）

- 槽位（`water/water.ts:1-2`）：`texture_normal = material.texture[1]`、`texture_reflection = material.texture[2]`；材质 `aux[0..3]` 对应 4 组常量（✅ `base/material/terrain/water/water_ocean.mat`）：

| aux | 对应程序常量 | 例 |
|---|---|---|
| `aux[0]` | 平面 UV 尺度（`texgen_0.gen_x/gen_y`，c[20]/c[21]） | `{100,100}` |
| `aux[1]` | `water.water_fog_distances`（c[23]=near,far） | `{100,1700}` |
| `aux[2]` | `water.water_color`（c[24]） | `{0.2,0.4,0.3}` |
| `aux[3]` | `water.horizon_color`（c[25]） | `{0.8,1.0,1.0}` |

- 顶点（`water/arb2.vp:93-107`）：`D = COLOR0·lit`；`nearCol = D·water_color`；`horizonCol = D·horizon_color`；`V_world = normalize(P_world - ws_eye_position)`（`:101-104`，由眼指向表面）；`waterFactor = clamp((z_es + far)/(far - near),0,1)`（`:94-98,105`；z_es≤0，故近处=1、far 处=0）。
- 片元（`water/arb2.fp:26-43`）：
  ```
  N    = tex2D(texture_normal, uvGen).rgb·2 - 1          // x2-1 解码（未再归一化）
  R    = V_world - 2·N·(N·V_world)                       // 世界空间镜面方向
  cube = texCUBE(texture_reflection, R).rgb
  mix  = lerp( horizonCol, nearCol + cube, waterFactor )
  out  = fog(mix) ; α = 1
  ```
  （✅ `water/arb2.fp:26-43`，`water/nv3x.nvfp:22-39` 完全一致）
- 状态：`depth write=true`、无混合（不透明）✅ `water/water.rs:1-10`。

### 9.2 `sky`（天空穹顶）

- 两张纹理（`ts/double_textured.ts`）：`texture_base`（侧壁）+ `texture_over`（顶），`blend` uniform 为混合权重。
- 片元（`sky/arb2.fp:29-42`）：`m = lerp(base, over, blend.w)`；`color = fog(2·D·m)`；α=`COLOR0.a`。（✅ `sky/nv2x.nvrc:15-39`：`mix = lerp(baseTex,overTex,blend.a)`、`colored = expand_rgb(diffuse)·mix`、`scale_by_two()`）
- 顶点与 `dif` 同一套光照（`sky/arb2.vp:88-98`），额外原样透传 `TEXCOORD1`。
- 状态：`sky.rs:1-9` 只有 `depth{func:less}`+背面剔除；`sky.over.rs:11-15` 加 `blend(src_alpha,one_minus_src_alpha)`；`depth.write` 未显式给出（取默认值 ❓）。
- 材质（`automat/07/2059b6.mat`）：`texture[0]/[1]` 都是天空 tobj；`blend` 来源未在数据中找到（❓）。

### 9.3 `projection`（车灯光斑 / 投影贴花）

- 顶点（`projection/arb2.vp:29-48`）：`uv_proj = texgen_projection·(P_es,1)`（c[9..12]，四分量齐次坐标）；`cull = (dot(N_es, es_projection_direction) < 0) ? 1 : 0` 写进 `texcoord[2]` 全部 4 分量（`:36`）；`fog_coord=-z_es`。
- 固定功能路径的声明直接暴露了 texgen 语义：`texgen_projection : texgen[0].eye_linear`、`texgen_attenuation : texgen[1].eye_linear.s`（✅ `projection/arb.vgl:9`、`projection/arb1.vgl:9-10`）——即**眼空间线性投影 texgen + 齐次坐标**。
- 片元（`projection/arb2.fp:26-37`）：`color = tex2D(texture_base, uv_proj.xy)·cull·tex1D(texture_attenuation, uv_proj.z).a`，再套雾；α=1。数据未显式做透视除法（`TEX ... 2D` / `TEX ...,z ... 1D`），是否依赖采样硬件按 q 归一化未证实（❓）；**移植时建议按投影贴图处理，用 `(x/w, y/w, z/w)` 采样**，否则远处光斑尺寸/衰减不正确。
- 1D 衰减纹理：`texture_attenuation : "/system/special/attenuation.tobj"`（✅ `projection/bus.projection.ts:1-2`）；`noattn` 变体不绑 1D 纹理（`bus.projection_noattn.ts`，仅 arb 路径）。
- 状态变体：`add`=加法、`over`=α 混合、`sub`=反向减；`zeq.*` 用 `depth func=equal`（贴地不穿透）✅ `rs/x_decal_add.rs`、`x_decal_over.rs`、`x_decal_sub.rs`、`x_equal_*.rs`、`bus.projection.zeq.*.rfx`。
- 材质：`base/material/decal/beam_hi.mat`、`proj_shadow.mat` 等，含 `queue_bias`（❓具体作用）。

### 9.4 `light`（光锥）与 `untextured`

- `light`：顶点不做光照（`light/arb2.vp:24-31`，`texcoord[1]=COLOR0`，spec=0）；片元 `color = fog(COLOR0.rgb)`（顶点色即光色），α=`COLOR0.a`（✅ `light/arb2.fp:21-27`）。状态 `x_decal_mult2.rs`：`dst' = 2·src·dst`（过亮乘法），无纹理。✅ `light/bus.light.mult.rfx:6,18-20`
- `untextured`：顶点光照同 `dif`（仅 texcoord 编号不同）；片元 `color = fog(2·D + S)`、α=`COLOR0.a`。✅ `untextured/arb2.fp:20-28`

### 9.5 `building.*`

| 效果 | 程序 | 用途 |
|---|---|---|
| `bus.building.day` | `dif_spec/*`（flags 0x18000000） | 白天建筑（漫反+镜面） |
| `bus.building.add.env.day` | `dif_spec_add_env/*` + `double_textured_env.ts`（flags 0x40000000） | 白天建筑+反射（228 材质） |
| `bus.building.night` | `dif_lum/*`（flags 0x20000000） | 夜间建筑：贴图 α=亮窗 |
| `bus.building.add.env.night` | `dif_lum/*`（实际未用 env） | 夜间建筑（名字保留 env） |

## 10. 命名后缀语义总表

（`a`=α 测试开、无 `a`=关；该位**不体现在 flags**，只体现在 `.rs` 选择）

| 后缀 | 状态变化（`.rs`） | 公式变化 | 证据 |
|---|---|---|---|
| `a` / 无 `a` | 加 `alpha{gequal,0.05}` / 无 α 测试 | 无 | `rs/a_xxxxx_none.rs:12-16`、`rs/x_xxxxx_none.rs` |
| `decal` | `depth{write:false, offset:true}` | 无（只影响深度/偏移） | `rs/x_decal_none.rs:1-9` |
| `over` | `blend(src_alpha, one_minus_src_alpha)` | — | `rs/x_xxxxx_over.rs:12-16` |
| `add` | `blend(src_alpha, one)` | — | `rs/x_xxxxx_add.rs:12-16` |
| `mult` / `mult2` | `blend(dst_color, zero)` = `dst·src` / `blend(dst_color,src_color)` = `2·src·dst` | — | `rs/x_xxxxx_mult.rs`、`rs/x_decal_mult2.rs` |
| `sub` | `blend(zero, one_minus_src_color)` | — | `rs/x_decal_sub.rs` |
| `tintadd` | `blend(src_alpha, const_color)`（const=tint） | 使用材质 tint（shader 或 blend 常量） | `rs/x_xxxxx_tintadd.rs:12-16` |
| `asmooth` | 两 pass：pass1 `ref 0.9` 写深度；pass2 `ref 0.05` 不写深度 + α over | 边缘平滑（树叶等） | `rs/a_xxxxx_asmooth_1.rs`、`_2.rs` |
| `zeq` | `depth func=equal` | — | `rs/x_equal_add.rs:1-5` 等 |
| `flat` | — | 顶点程序删 NORMAL，`N=(0,1,0)`（ES） | `dif/nv3x_flat.vp:48-57,74-75`；flags+0x1 |
| `tg0` / `tg1` | — | 该层 UV 由对象空间位置生成：`uv=(dot(p,gen_x),dot(p,gen_y))`，gen 来自 `aux[0]/aux[1]`（🔶） | `dif_spec_weight/nv3x_tg0.vp`（`DP4 ...,c[20]/c[21]`）；flags+0x20/0x40 |
| `tm0` / `tm1` | — | 该层 UV 过 4×4 纹理矩阵：`uv' = M_n·(u,v,0,1)` | `dif/nv3x_tm0.vp`（c[9..12]）；`dif_opac_over_dif_opac/arb2_tm0_tm1.vp`（c[9..12]/c[13..16]）；flags+0x1000/0x2000 |
| `paint` | — | 启用 `paint_color` 常量（shader 相同） | flags+0x2（多数族）/ +0x800（`triple_textured_env` 车漆族） |
| `nm_offs` | — | 材质带 `normalmap[0]` 的变体（2 个材质），无同名效果文件，语义未定 | ❓ `automat/7f/ed0a26.mat`、`automat/95/bf6d30.mat` |
| `mask` / `weight` / `env` | — | 见 §6、§8 | — |
| `none_spec` | — | 主 pass 无纹理、无镜面（`2·D·tint`） | `none_spec_add_env/arb2_1.fp:22-30` |

> 说明：任务清单中的 `zfill`/`zgreater`/`zless`/`nc`/`noz`/`nz` 等后缀**在 `bus` 族的 1388 个效果名中不出现**（对效果名按 `.` 分词统计，出现的修饰 token 只有：`a`、`decal`、`flat`、`tg0`、`tg1`、`tm0`、`tm1`、`paint`、`mask`、`weight`、`dif_opac`、`over`、`add`、`mult`、`sub`、`tintadd`、`asmooth`、`zeq`、`env` 以及族前缀）。它们属于 `generic` 族（如材质名 `dry.void.zfill`、`dry.vcol.tex.over.noz`），不在本文件范围；`nm_offs` 只出现在**材质名** `bus.dif_spec.nm_offs` 中，没有对应效果文件（❓）。

### 10.1 `flags` 位（按 `bus` 族单变量反推 + 全量交叉统计）

> flags 的位定义是**渲染类族私有**的（`bus_*` 与 generic `dry` 系含义不同），本表只对 `bus` 族成立；同一位的置位与效果名 token 命中率 100%（✅ 全量统计）。

| 位 | 值 | `bus` 族含义 | 依据 |
|---|---:|---|---|
| 0 | 0x1 | `flat` | `bus.flat.dif`=1 vs `bus.dif`=0 |
| 1 | 0x2 | `paint` | `bus.paint.dif`=2 |
| 2 | 0x4 | add/tintadd 族前缀位（❓） | `bus.dif.add`/`.tintadd` 均含 |
| 3 | 0x8 | `add` | `bus.dif.add` 含，`.over/.mult` 不含 |
| 4 | 0x10 | `decal` | `bus.dif.decal`=16 |
| 5 / 6 | 0x20 / 0x40 | `tg0` / `tg1` | `bus.dif.tg0`=32、`bus.dif.weight.dif.tg1`=64 |
| 9 | 0x200 | 有 blend 状态 | `none/decal` 不置位；`over/mult/add/tintadd` 全置位 |
| 10 | 0x400 | `tintadd` | `bus.dif.tintadd` 含 |
| 11 | 0x800 | 只见于 `triple_textured_env` 的 paint 族（推断与 paint_color 绑定，❓） | `bus.paint.dif_mask.add.spec.add.env`=2048 |
| 12 / 13 | 0x1000 / 0x2000 | `tm0` / `tm1` | `bus.dif.tm0`=4096、`tm0.tm1`=12288 |
| 16 | 0x10000 | `asmooth` | `bus.dif.a.asmooth`=65536 |
| 20 / 21 / 22 | 0x100000 / 0x200000 / 0x400000 | `over` / `mult` / `add` | `bus.dif.over`=1049088、`.mult`=2097664、`.add`=4194828 |
| 27 | 0x8000000 | `dif_spec` 族 | `bus.dif_spec.rfx:6`=134217728 |
| 28–31 | 0x10000000…0x80000000 | `building.day` / `.night` / `.add.env.day` / `.add.env.night` | `bus.building.day`=0x18000000、`.night`=0x20000000、`.add.env.day`=0x40000000 |

组合示例：`tintadd`=0x604=bit2+9+10；`over`=0x100200=bit9+20；`mult`=0x200200=bit9+21；`add`=0x40020C=bit2+3+9+22；`sub`（projection）=0x300218=bit3+4+9+20+21。例：`bus.paint.dif_mask.add.spec.add.env.rfx:6` flags=2048；`bus.water.rfx:6` flags=32（bit5，但 water 用 `tg0` 语义 → 与“tg0”一致）。

## 11. 关键族伪 GLSL（按现代路径语义）

### 11.1 `dif` / `dif_spec`

```glsl
// vertex
vec3 P=vec3(mv*pos); vec3 N=vec3(dot(nrm,mv[0].xyz),dot(nrm,mv[1].xyz),dot(nrm,mv[2].xyz));
vec3 Ls=-sun_dir, Hs=normalize(vec3(0,0,1)-sun_dir);
vec3 Lt=truck_pos-P; float d=length(Lt); Lt/=d; vec3 Ht=normalize(Lt+vec3(0,0,1));
float spot=pow(max(dot(-Lt,truck_dir),0.0),spot_exp), att=dot(vec3(1,d,d*d),atten);
float NLs=dot(N,Ls), NHs=dot(N,Hs), NLt=dot(N,Lt), NHt=dot(N,Ht);
vec3 sunLIT=vec3(1,max(NLs,0),(NLs>0)?pow(max(NHs,0),sun_shin):0);
vec3 trkLIT=vec3(1,max(NLt,0),(NLt>0)?pow(max(NHt,0),trk_shin):0);
vColor=color0.rgb*(sun_amb+sun_dif*max(NLs,0)+(spot/att)*(trk_amb+trk_dif*max(NLt,0)));
vSpec =sun_spec*sunLIT.z+(spot/att)*trk_spec*trkLIT.z;  vFog=-P.z; vAlpha=color0.a;
// fragment
vec4 base=texture2D(tex_base,uv0);
vec3 col=2.0*vColor*base.rgb + (IS_DIF_SPEC ? base.a : 1.0)*vSpec;
float fog=clamp(exp2(-pow(vFog*fog_color.a,2.0)*1.4423828),0.0,1.0);
outColor=vec4(mix(fog_color.rgb,col,fog), vAlpha*base.a);
```

### 11.2 `dif_spec.add.env`

```glsl
// vertex 追加：V=normalize(-P); R=2.0*N*dot(N,V)-V; vEnv=env_matrix*vec4(R,0); vNrm=env_matrix*vec4(N,0);
// fragment 追加：
float f=clamp((1.0-dot(normalize(vNrm.xyz),normalize(vEnv.xyz)))*fresnel.w+fresnel.z,0.0,1.0);
vec3 cube=textureCube(tex_reflection,vEnv.xyz).rgb;
vec3 env =f*base.a*environment.rgb*cube;
outColor.rgb=mix(fog_color.rgb, 2.0*vColor*base.rgb+base.a*vSpec+env, fog);
outColor.a  =vAlpha*base.a;
```

### 11.3 `dif_mask.add.spec.add.env`（paint 车漆主体）

```glsl
vec4 base=texture2D(tex_base,uv0);
vec3 mixRGB=mix(base.rgb, base.rgb*paint_color.rgb, base.a);
float gloss=texture2D(tex_spec,uv0).a;
vec3 cube=textureCube(tex_reflection,vEnv.xyz).rgb;
vec3 col=2.0*(vColor*mixRGB + gloss*vSpec) + gloss*environment.rgb*cube;  // 再套雾，α=vAlpha
```

### 11.4 `dif_lum` / `water` / `sky` / `projection`

```glsl
// dif_lum
vec4 b=texture2D(tex_base,uv0);
vec3 col=mix(2.0*vColor*b.rgb+vSpec, b.rgb, b.a);                    // 雾同上，α=vAlpha*b.a
// water（细节见 §9.1）
vec3 N=texture2D(tex_normal,uvGen).rgb*2.0-1.0;        // 未归一化，作扰动
vec3 R=vWorldDir-2.0*N*dot(N,vWorldDir);
vec3 mixc=mix(vHorizon, vNear+textureCube(tex_reflection,R).rgb, vFactor);
outColor=vec4(mix(fog_color.rgb,mixc,fog),1.0);
// sky
vec3 m=mix(texture2D(tex_base,uv0).rgb, texture2D(tex_over,uv1).rgb, blend.w);
outColor=vec4(mix(fog_color.rgb,2.0*vColor*m,fog), vAlpha);
// projection（车灯地面光斑/阴影）
vec4 uv=texgen_projection*vec4(P,1.0);
float cull=(dot(N,es_projection_direction)<0.0)?1.0:0.0;
float attn=texture1D(tex_attenuation,uv.z/uv.w).a;
outColor=vec4(mix(fog_color.rgb,texture2D(tex_base,uv.xy/uv.w).rgb*cull*attn,fog),1.0);
```

## 12. 移植到 Godot 的直接含义（10 条）

1. 车辆主体只需两套效果：`bus.paint.dif_mask.add.spec.add.env`（可喷漆）与 `bus.dif_spec.add.env`（固定色/零件）；其余 `dif/dif_spec/dif_lum` 覆盖内饰/零件/自发光。
2. 光照极简：方向光 + 车辆聚光灯，逐顶点或逐像素近似即可，不需要 PBR；高光指数直接用 `shininess`，`specular` 乘进光源色。
3. **保留 2× 过亮合成**（`2·D·tex + spec`），否则整车明显偏暗；Godot 侧可用 HDR+色调映射或直接钳制。
4. 反射用 Cubemap：`environment = sun_data.environment/255 × env_factor`；Fresnel 族 `f=sat((1-N·R)·fresnel.w+fresnel.z)`，车漆族用 gloss 图 α 代替 Fresnel。
5. 雾 `exp(-(density·d)²)`、`d`=视图空间深度，密度/雾色逐帧取 `sky_data.def`。
6. **必须保留顶点色 COLOR0**：它乘进 diffuse；`weight` 族用其 α 混合双纹理，玻璃/树叶用其 α 做透明度。
7. 贴图 α 语义分三类：`dif/dif_spec` 的 α=透明；`dif_lum` 的 α=夜间亮度掩码；gloss 图的 α=反射/高光遮罩。不能一律当透明。
8. α 测试阈值 = 0.05；`asmooth` 用 2 pass（0.9 实心 + 0.05 半透明）做树叶边，Godot 可用 alpha scissor + 双材质近似。
9. 多 pass 只需实现 4 个（§2）；其余族按单 pass 合并语义实现。
10. water=法线扰动+世界空间反射+近远颜色混合（α=1 不透明）；sky=双纹理混合+雾；projection=投影纹理×1D 衰减×背面剔除（车灯地面光斑/阴影）；light=顶点色 `2·src·dst` 光锥。

## 13. 未解问题（❓）

1. `fresnel`（float4）数值来源：`.mat` 与数据中均无该属性，推断为引擎全局常量。
2. `blend` 常量（sky、dif_opac_over_dif_opac）来源：`.mat` 无字段、`sky_data.def` 也没有。
3. `paint_color` 运行时来源：`car_colors.def` 只是 39 色候选，车辆如何选色/存色不在 `base` 内。
4. 材质→光源常量的精确注入公式（`sun.* = sun_data.*/255 × material.*` 为强推断）；`truck.*` 的车灯默认值未知。
5. `flags` 位语义还有少数未定：bit2（add/tintadd 前缀）的具体含义、bit11（`triple_textured_env` paint 族）是否就是“绑定 paint_color”的标记；另 flags 位定义是渲染类族私有的，跨族（`bus_*`/`dry`/`wos`）不能混用。
6. 无同名效果的 `bus.*` 名字：`bus.dif_spec.env`（2 材质，带 `texture[1]`=反射图 + `env_factor`）、`bus.dif_spec.nm_offs`（2 材质，带 `normalmap[0]`）、`bus.dif_spec.add.env_nofresnel`（1 材质）；推断引擎做了近似回退（如 `.env`→`add.env`、`nofresnel` 去 Fresnel），未证实。
7. `wos.*`（177 材质）、`eut.building.add.env.day`（2）、`ui`（272）、`road`/`vegetation`（5）的效果文件不在 `base/effect` 树中，属其它 superfamily/类别，本报告未覆盖。
8. `aux[n]` 精确语义：`tg0/tg1` 与 `aux[0]/aux[1]` 强相关，但 gen 向量/texmatrix 的构造在引擎侧；另有 `bus.dif_spec.fx` 材质带 `aux[0]` 却无 tg 后缀。
9. `queue_bias` 与 `decal` 的 `offset:true` 具体深度偏移数值。
10. `sky.rs` 的 `depth.write` 默认值、sky 的 `blend` 权重默认值。
11. `sun_data.def` 的 `lamps`/`night` 列如何影响渲染（路灯/夜间公交灯）。
12. `.mat` 未声明属性的默认值（ambient/diffuse=1？specular=0？shininess=？）。
13. `tm1` 仅出现在 `dif_opac_over_dif_opac` 的 `tm0.tm1` 变体（20 个效果），用途不明。
14. `dif_spec_weight` 顶点程序把 specular 再乘 `COLOR0·diffuseOut`（`arb2.vp:86-89`）的意图，及其与 `dif_spec` 不一致的原因。
15. `projection` 的四分量 texgen 坐标是否由采样硬件按 q 归一化（§9.3）；`dif_spec_weight_weight` 族的 α 在 ARB2/nv3x 与 ATI/`.nvrc` 注释间不一致（§5.1）。

## 14. 证据索引

| 内容 | 文件 |
|---|---|
| 单纹理漫反射+雾、镜面 | `base/effect/bus/dif/arb2.vp,arb2.fp,nv2x.nvrc,arb1.fgl`；`dif_spec/arb2.fp` |
| 环境反射（Fresnel / gloss 无 Fresnel） | `dif_spec_add_env/arb2.vp,arb2.fp,r2xx.atifs`；`dif_mask_add_spec_add_env/arb2.fp,nv2x.nvrc` |
| 自发光 / 双纹理 / weight | `dif_lum/arb2.fp,nv2x.nvrc`；`dif_over_dif_opac/nv2x.nvrc`；`dif_weight_dif/nv2x.nvrc` |
| 玻璃两 pass | `none_spec_add_env/arb2_1.fp,arb2_2.fp`；`dif_opac_add_env/arb2_1.fp,arb2_2.fp` |
| 水面/天空/投影/灯光 | `water/arb2.vp,fp,water.ts`；`sky/arb2.vp,fp,nv2x.nvrc`；`projection/arb2.vp,fp,bus.projection.ts`；`light/arb2.fp` |
| 状态/槽位 | `rs/*.rs`、`ts/*.ts` |
| 全局常量 | `def/sun_data.def`、`def/sky_data.def`、`def/car_colors.def`、`effect/bus/defaults.sii` |
