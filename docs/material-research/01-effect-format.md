# 01 效果与材质数据格式分析（.rfx / .rs / .ts / .mat / .tobj / sun/sky）

> 范围：`base/effect/`、`base/material/`、`base/def/{sun_data,sky_data}.def`、`base/effect/bus/defaults.sii`，以及与 `src/core/fs/{MatFile,TobjFile}.cs` 的对照。
> 方法：PowerShell/Python 对全部文件批量统计（非抽样）+ 代表性文件逐行精读；文中 `base/...` 路径相对仓库根，行号为实测。
> 约定：**实测**＝数据中可直接验证；**❓**＝推断或未能从数据唯一确定。本文只分析随游戏发布的数据格式。

## 0. 数据总览（实测）

| 目录 | 文件数 | 构成 |
|---|---|---|
| `base/effect` | 3076 | `.rfx` 2029、`.vp` 293、`.vgl` 177、`.rs` 138、`.vso` 118、`.fgl` 61、`.nvrc` 61、`.fp` 60、`.pso` 60、`.nvfp` 30、`.atifs` 29、`.ts` 17、`.txt` 2（alias）、`.sii` 1（defaults） |
| `base/material` | 1016 | `.tobj` 350、`.dds` 333、`.mat` 326、`.bmp` 3、`.db` 1、`.esc` 1、`.sii` 1、`.txt` 1 |
| 全库 `.mat` | 3550 | `automat/` 3043、`material/` 326、`vehicle/` 101、`font/` 24、`script/` 24、`model/` 19、`uilab/` 8、`system/` 5 |
| `base/def` | 3 | `sun_data.def`（37 个 sun）、`sky_data.def`（14 个 sky）、`car_colors.def` |

两类 `.mat`：`base/material/` 是人工材质库；`base/automat/xx/xxxxx.mat` 是模型转换缓存生成的材质实例。实测模型二进制中两种路径都出现（`.pmd/.pmg` 内共 1703 处 `/automat/*.mat`、840 处 `/material/*.mat`，如 `base/model/building/container.pmd` 引用 `/automat/70/1138bb.mat`）。二者格式相同。

## 1. 总体数据模型

```
.mat (effect 名 + 纹理槽 + 颜色/参数)
 └> .rfx  effect 定义 ─ render.class(决定渲染实现) / flags(类私有位掩码)
      └> technique{predicate.path} ─ pass{n}
           ├ .rs  state_setup   → depth/cull/blend/alpha 状态
           ├ .ts  texture_setup → 材质纹理槽 → sampler 语义绑定
           ├ vertex_setup   → .vgl/.vp/.vso …
           └ fragment_setup → .fgl/.fp/.pso/.nvrc/.nvfp/.atifs …
.sun_data.def(太阳/环境光) + .sky_data.def(天空盒/雾/雨雪) + defaults.sii(7 个参数包)
```

（推断 ❓）引擎启动时扫描 `.rfx` 建立"效果名→文件"索引；`base/effect/` 下没有索引文件，只有两份 `effect_alias.txt`。

## 2. `.rfx` 效果定义

### 2.1 语法（实测，`base/effect/bus/dif/bus.dif.rfx:1-30`）

```
effect "<名>" {
  render {
    class : "<渲染类名>"        flags : <uint32>   # flags 可缺省（24/2029 个文件无）
    technique_count : 10
    technique {
      predicate { path : <arb|arb1|arb2|nv1x|nv2x|nv3x|nv4x|r2xx|sm2x|sm3x> }
      pass_count : <n>
      pass {
        class : "default"|"pass_1"|"arb1_1"|...   # class 在 render 与 pass 中各出现一次
        state_setup<.rs>  texture_setup<.ts>  vertex_setup<.vgl/.vp/.vso>  fragment_setup<.fgl/.fp/.pso/...>
      }
    } ...
  }
}
```

解析要点：必须按花括号层级解析（同一键名会重复出现）；`effect` 名 **全局唯一**（2029 个文件、2029 个不同名，无重复）。

### 2.2 批量统计（实测）

| 维度 | 分布 |
|---|---|
| `technique_count` | 恒为 10（2029 个文件 → 20290 个 technique） |
| `predicate.path` | 10 种，每种恰好 2029 次（arb、arb1、arb2、nv1x、nv2x、nv3x、nv4x、r2xx、sm2x、sm3x） |
| `pass_count` | 1：20217；2：63；0：10（即 `dry.none.rfx` 的 10 条 technique，`base/effect/generic/dry_void/dry.none.rfx:13`） |
| pass.class | `default` 20255、`pass_1` 18、`pass_2` 18、`arb1_1` 15、`arb1_2` 15、`nv1x_1` 10、`nv1x_2` 10、`arb` 2 |
| `render.class` | 见下表（15 种） |
| `flags` | 2005 个文件有、24 个无；**816 个不同取值** |

| render.class | 数量 | arb2 单 pass 的 ts（实测） |
|---|---|---|
| bus_double_textured | 648 | `double_textured.ts` |
| dry | 640 | `textured.ts` 541 / `untextured.ts` 98 |
| bus_single_textured | 581 | `single_textured.ts` |
| bus_double_textured_env | 65 | `double_textured_env.ts` |
| bus_double_textured_blend | 40 | `double_textured.ts` |
| bus_untextured | 32 | `untextured.ts` |
| bus_triple_textured | 8 | `triple_textured.ts` |
| bus_projection | 6 | `bus.projection.ts` |
| bus_triple_textured_env | 2 | `triple_textured_env.ts` |
| bus_sky | 2 | `double_textured.ts` |
| bus_dif_opac_add_env / bus_light / bus_none_spec_add_env / bus_water / yuv2rgb | 各 1 | 专用 ts |

效果族目录（人类可读分组，解析不需要）：`bus/dif` 322、`bus/dif_lum` 130、`bus/dif_over_dif_opac` 256、`bus/dif_opac_over_dif_opac` 40、`bus/dif_spec` 65、`bus/dif_spec_add_env` 65、`bus/dif_spec_over_dif_opac` 128、`bus/dif_spec_weight` 64、`bus/dif_weight_dif` 256、`bus/untextured` 32、`bus/projection` 6、`bus/sky` 2、`bus/water` 1；`generic/dry_tex` 315、`generic/dry_vcol_tex` 221、`generic/dry_vcol` 90、`generic/dry_void` 9、`generic/ui` 5、`generic/yuv2rgb` 1。

### 2.3 `flags` 位语义（交叉统计推断）

统计口径：每个位在 2005 个带 flags 的 `.rfx` 中的置位数，以及"置位集合内 token 命中率 100%"的效果名 token。**实测结论：flags 的位定义是 render.class 私有的**——同样的位在 `bus_*` 与 `dry` 两个类族含义不同（例如 `decal` 在 bus 系是 bit4，在 dry 系是 bit8；`fog` 在 dry 系是 bit4）。证据：Cg 编译头里两条 include 路径分别指向 `bus_effect` 与 `shaderlib/effect` 两套作者工具链（`base/effect/bus/dif/arb2.vp:3` 与 `base/effect/bus/dif/arb2.fp:4`），即两套独立的 flags 枚举。

位表（出现次数为全部 2005 个文件口径）：

| 位 | 值 | 次数 | bus 系含义（证据） | dry 系含义（证据） |
|---|---|---|---|---|
| 0 | 1 | 813 | `flat` 100%（`bus.flat.*`，无光照） | `vcol` 100%（`dry.vcol.*`） |
| 1 | 2 | 1201 | `paint` 100%（`bus.paint.*`） | `tex` 100% |
| 2 | 4 | 642 | `add`/`tintadd` 族（❓ 拟"加性混合族"） | 未用 |
| 3 | 8 | 324 | `add` 100% | 未用 |
| 4 | 16 | 959 | `decal` 100% | `fog` 100% |
| 5 | 32 | 815 | `tg0` 100%（纹理坐标生成） | ❓（add/tintadd/sub 组合） |
| 6 | 64 | 495 | `tg1` 100% | ❓ |
| 8 | 256 | 197 | 未用 | `decal` 100% |
| 9 | 512 | 1042 | ❓ 有 blend 状态（add/over/mult/tintadd 全置位，none/decal 不置位） | 未用 |
| 10 | 1024 | 320 | `tintadd` 100% | 未用 |
| 12 | 4096 | 356 | `tg0`/`tm0`（纹理矩阵） | `tg0` 100% |
| 13 | 8192 | 111 | `tm1` | `proj0` 100% |
| 14 | 16384 | 88 | — | `tm0` 100% |
| 16 | 65536 | 520 | `asmooth`（2 个文件全置位） | 有 blend（❓ 拟 blend 使能） |
| 17 | 131072 | 85 | — | `tintadd` 100% |
| 20 | 1048576 | 502 | `over` 100% | `over`（sub 也含此位） |
| 21 | 2097152 | 318 | `mult` 100% | `mult`/`mult2`/`sub` |
| 22 | 4194304 | 409 | `add` 100% | `add` 100% |
| 24 | 16777216 | 312 | — | `nc` 100%（无剔除，见 §4） |
| 25 | 33554432 | 30 | — | `zfill` 100% |
| 26 | 67108864 | 196 | — | `noz` 100% |
| 27 | 134217728 | 139 | `dif_spec`（128 个）+ `bus.building.day` | `zgreater`（2 个文件） |
| 28~31 | 2^28..2^31 | 各 1 | 建筑照明专用：`bus.building.day`(bit28, `base/effect/bus/dif_spec/bus.building.day.rfx`)、`bus.building.night`(bit29, `.../dif_lum/`)、`bus.building.add.env.day`(bit30, `.../dif_spec_add_env/`)、`bus.building.add.env.night`(bit31, `.../dif_lum/`) | 未用 |

典型值解释（实测）：
- `bus.dif`：无 flags；`bus.dif.decal` = 16；`bus.dif.add` = 4194828 = bit2+3+9+22；`bus.dif.mult` = 2097664 = bit9+21；`bus.dif.over` = 1049088 = bit9+20；`bus.dif.tintadd` = 1540 = bit2+9+10；`bus.dif.a.asmooth` = 65536。见 `base/effect/bus/dif/bus.dif.a.add.rfx:6`。
- dry 基值：`dry.tex` = 2（bit1）；`dry.vcol` = 1（bit0）；+fog(16)+decal(256)+add(bit22)+over(bit20)+mult(bit21)。

**移植结论**：flags 不参与渲染状态推导（状态由 `.rs`、纹理由 `.ts`、程序由 path 决定），建议解析后原样保存并在调试面板显示，不要用它分支渲染逻辑。

### 2.4 path 层次与 pass 数差异（实测 + 移植策略）

| path | 顶点/片元程序 | 能力层次 |
|---|---|---|
| `arb` | `.vgl` + `.fgl`（SCS 文本源码） | 固定功能管线（FFP），仅一个纹理阶段，光照/雾由硬件固定功能完成 |
| `arb1` | `.vgl` + `.fgl` | FFP 但支持多 pass 叠加（env/遮罩拆 2 pass） |
| `arb2` | `.vp` + `.fp`（ARB 汇编，Cg 编译） | 可编程，单 pass 多纹理 |
| `nv1x` | `.vgl` + `.nvrc`（NV 寄存器组合器） | 半可编程；多纹理能力有限，需要时拆 2 pass |
| `nv2x` | `.vp` + `.nvrc` | 顶点可编程 + 组合器片元 |
| `nv3x` | `.vp` + `.nvfp` | NV fp30 片元程序 |
| `nv4x` | `.vp` + `.fp`（fp40） | 完整可编程 |
| `r2xx` | `.vp` + `.atifs` | ATI 片元着色文本 |
| `sm2x` | `.vso` + `.pso` | DX9 字节码 |
| `sm3x` | `.vso` + `.pso` | DX9 字节码（最新） |

多 pass 差异（实测）：
- 现代路径（arb2/nv2x+/r2xx/sm2x/sm3x）pass 数：1 pass 2024、2 pass 4（`bus.dif.a.asmooth`、`bus.flat.dif.a.asmooth`、`bus.dif_opac.add.env`、`bus.none_spec.add.env.tintadd`）、0 pass 1。旧路径 `arb1` 另有 19 个 2-pass 效果（`base/effect/bus/dif_spec_add_env/bus.dif_spec.add.env.rfx:27-49`：arb1=基础光照 pass + env 加法 pass；arb2 合成单 pass，ts 改 `double_textured_env.ts`），`nv1x` 上 14 个 2-pass。
- `bus.dif.a.asmooth` 的 2 pass 是同一几何画两遍：pass1 `a_xxxxx_asmooth_1.rs`（alpha≥0.9，写深度），pass2 `a_xxxxx_asmooth_2.rs`（alpha≥0.05，over 混合）。**该效果必须保留 2 pass 才能复现**。
- 注意 `arb` 路径对 env 类效果只有 1 pass 且 ts 仅 `single_textured.ts`（`bus.dif_spec.add.env` arb 分支），即 FFP 下环境反射不生效——旧路径语义不完整，**移植只应取现代路径（建议 arb2/sm3x）**。

## 3. 着色程序扩展名与 path 对应（实测）

| 扩展名 | 类型/格式 | 可读性 | bus / generic | 对应路径与语义 |
|---|---|---|---|---|
| `.vgl` | SCS 顶点语言源码，头 `!!SCSvf1.0`，`#var 类型 名字 : 语义` | 文本 | 138 / 39 | arb、arb1、nv1x、nv2x 的顶点程序（`base/effect/bus/dif/arb.vgl:3`） |
| `.fgl` | SCS 片元语言源码，头 `!!SCSff1.0`，`ffix { modulate {} }` 等固定功能伪代码 | 文本 | 47 / 14 | arb、arb1 的片元程序（`base/effect/bus/dif/arb.fgl:5-9`） |
| `.nvrc` | NV 寄存器组合器源码，头 `!!RC1.0`/`!!TS1.0`，含作者注释 | 文本 | 47 / 14 | nv1x、nv2x 的片元程序（`base/effect/bus/dif/nv1x.nvrc:5`） |
| `.vp` | ARB 顶点汇编，头 `!!ARBvp1.0` + Cg 编译注释（`# source file:`、`#profile`、`#command line args`） | 文本汇编 | 215 / 78 | arb2、nv2x、nv3x、nv4x、r2xx 的顶点程序（`base/effect/bus/dif/arb2.vp:1-30`） |
| `.fp` | ARB 片元汇编，头 `!!ARBfp1.0` | 文本汇编 | 44 / 16 | arb2、nv4x 的片元程序（`base/effect/bus/dif/arb2.fp:1-21`） |
| `.nvfp` | NV fp30 片元文本汇编，头 `!!FP1.0` | 文本汇编 | 22 / 8 | nv3x 片元程序 |
| `.atifs` | ATI 片元着色文本，头 `!!ATIfs1.0` | 文本汇编 | 22 / 7 | r2xx 片元程序 |
| `.vso` / `.pso` | DirectX 顶点/像素着色字节码，文件头 ASCII `SHDO` | 二进制 | 86/32、44/16 | sm2x、sm3x 的顶点/片元程序 |
| `.rs` / `.ts` | 渲染状态 / 纹理阶段绑定文本 | 文本 | 38/100、14/3 | 所有 pass 的状态与纹理槽 |

编译产物头部给出的原始 Cg 源文件名（实测，例如 `# source file: dif/bus.dif.cg`）共 25 个：`dif/bus.dif.cg`、`dif_lum/bus.dif_lum.cg`、`dif_spec/bus.dif_spec.cg`、`dif_spec_add_env/bus.dif_spec_add_env.cg`、`dif_weight_dif/...`、`dif_spec_weight/...`、`effect/dry_tex/dry.tex.cg`、`effect/dry_vcol/dry.vcol.cg`、`effect/dry_void/dry.void.cg`、`effect/yuv2rgb/yuv2rgb.cg` 等；编译期宏包括 `PATH_ARB2/NV2X/NV3X/NV4X/R2XX`、`BUS_TEXGEN_0/1`、`BUS_TEXMATRIX_0/1`、`BUS_FLAT`、`DRY_FOG`、`DRY_TEXGEN_0`、`DRY_TEXPROJ_0`、`DRY_TEXMATRIX_0`、`PASS_1/PASS_2`（`# command line args` 行统计）。编译 profile：`arbvp1` 234、`vp40` 59、`arbfp1` 30、`fp30` 30、`fp40` 30。

## 4. `.rs` 渲染状态

138 个文件、**101 种不同状态组合**；5 个节（出现文件数）：`depth` 110、`blend` 106、`cull` 90、`alpha` 57、`color` 9。全部键值实测枚举：

| 节.键 | 取值 | 次数 |
|---|---|---|
| `depth.func` | `less` 94、`equal` 9、`always` 4、`greater` 3 | 110 |
| `depth.write` | `false` 88、`true` 20（缺省视为 true） | — |
| `depth.offset` | `true` 44（缺省 false） | — |
| `cull.face` | `back` 90（唯一取值） | 90 |
| `blend.src` | `src_alpha` 58、`dst_color` 30、`zero` 18 | 106 |
| `blend.dst` | `one_minus_src_alpha` 23、`one` 19、`one_minus_src_color` 18、`zero` 16、`const_color` 16、`src_color` 14 | 106 |
| `alpha.func` | `gequal` 57（唯一） | 57 |
| `alpha.ref` | `0.05` 56、`0.9` 1（asmooth pass1） | 57 |
| `color.write` | `false false false false` 8（只写深度/z-fill） | 8 |
| `color.mask` | `false false false false` 1（`nc_xx_a_offset_none_cf.rs`，只做偏移不写色） | 1 |

D3D 风格混合方程（实测，按状态文件后缀）：

| 效果后缀 | state 文件（bus / generic） | src, dst | 方程 |
|---|---|---|---|
| 无（none） | `x_xxxxx_none.rs` / `xx_xx_x_xxxxx_none.rs` | 无 blend | 不透明直写 |
| `decal` | `x_decal_none.rs` / `xx_xx_x_decal_none.rs` | 无 blend + `depth.offset=true` | 只做深度偏移叠加 |
| `over` | `x_xxxxx_over.rs` / `xx_xx_x_xxxxx_over.rs` | `src_alpha, one_minus_src_alpha` | `C = Cs·As + Cd·(1−As)` |
| `add` | `x_xxxxx_add.rs` / `xx_xx_x_xxxxx_add.rs` | `src_alpha, one` | `C = Cs·As + Cd` |
| `mult` | `x_xxxxx_mult.rs` / `xx_xx_x_xxxxx_mult.rs` | `dst_color, zero` | `C = Cd·Cs` |
| `mult2` | `x_decal_mult2.rs` / `xx_xx_x_decal_mult2.rs` | `dst_color, src_color` | `C = 2·Cs·Cd`（与 mult 状态文件不同，仅此一种） |
| `sub` | `x_decal_sub.rs` / `xx_xx_x_decal_sub.rs` | `zero, one_minus_src_color` | `C = Cd·(1−Cs)` |
| `tintadd` | `x_xxxxx_tintadd.rs` / `xx_xx_x_xxxxx_tintadd.rs` | `src_alpha, const_color` | `C = Cs·As + Cd·Ctint`（Ctint 常量） |
| `asmooth` pass1 | `a_xxxxx_asmooth_1.rs` | 无 blend | 写深度，alpha 测试 ≥0.9 |
| `asmooth` pass2 | `a_xxxxx_asmooth_2.rs` | `src_alpha, one_minus_src_alpha` | over，alpha 测试 ≥0.05 |
| `zfill` | `xx_zf_x_xxxxx_none.rs` / `nc_zf_no_color.rs` | — | `depth.func=always, write=true`（颜色写可选关） |
| `zgreater` | `xx_zg_x_xxxxx_over.rs` | over | `depth.func=greater` |
| `zless` | `nc_zl_no_color.rs` / `xx_zl_no_color.rs` | — | `depth.func=less` 显式 |
| `zeq` | `zeq_add/over/sub/mult2.rs` | 同 add/over/sub | `depth.func=equal, write=false`（仅通道等深） |
| `nc` | `nc_*.rs` | 无 `cull` 节（不剔除） | ❓ 文件名 `nc`＝no cull（与状态内容一致） |
| void/无颜色 | `*_no_color.rs`、`xx_xx_no_color.rs` | `color.write=false×4` | 只写深度 |

`alpha` 测试（`gequal`）在 57 个文件中出现，默认 ref=0.05；`asmooth_1` 用 0.9。深度偏移 `offset=true` 出现在全部 decal 状态，对应 D3D 深度偏置（避免与地面 z-fighting）。`color.mask` 仅 1 例。

状态文件命名语法（❓ 部分未解）：形如 `xx_xx_x_xxxxx_<blend>`、`nc_nz_x_xxxxx_<blend>`、`a_decal_<blend>`。可确定：`a_`＝带 alpha 测试（`a_*.rs` 均含 `alpha{gequal}`）；第一段 `nc`＝无 cull；第二段 `nz`＝无 depth 节；`zf/zg/zl`＝depth func always/greater/less；最后一段＝blend 模式。其余占位符（`x`、`xx`、`xxxxx`）为通配写法，解析器**不应依赖文件名**，应直接读内容。

## 5. `.ts` 纹理阶段

17 个文件，全部绑定表（实测，`:` 左为片元着色器 sampler 语义，右为材质来源）：

| .ts 文件 | 绑定 |
|---|---|
| `bus/ts/single_textured.ts` | `texture_base = material.texture[0]` |
| `bus/ts/double_textured.ts` | `texture_base = [0]`、`texture_over = [1]` |
| `bus/ts/double_textured_env.ts` | `texture_base = [0]`、`texture_reflection = [1]` |
| `bus/ts/triple_textured.ts` | `texture_base=[0]`、`texture_mask=[1]`、`texture_over=[2]` |
| `bus/ts/triple_textured_1.ts` / `_2.ts` | 拆 2 pass：pass1 `base=[0]`；pass2 `mask=[1]`、`over=[2]` |
| `bus/ts/single_textured_env.ts` | 仅 `texture_reflection = [1]`（配合第二 pass 的 env 加法） |
| `bus/ts/triple_textured_env.ts` | `texture_base=[0]`、`texture_spec=[1]`、`texture_reflection=[2]` |
| `bus/ts/triple_textured_env_1.ts` / `_2.ts` | 拆 2 pass：`base=[0]` / `spec=[1]`+`reflection=[2]` |
| `bus/ts/untextured.ts`、`generic/dry/untextured.ts` | 空（无纹理状态） |
| `bus/projection/bus.projection.ts` | `texture_base=[0]`、`texture_attenuation="/system/special/attenuation.tobj"`（投影衰减） |
| `bus/projection/bus.projection_noattn.ts` | `texture_base=[0]` |
| `bus/water/water.ts` | `texture_normal=[1]`、`texture_reflection=[2]`（[0] 由别的 pass 用） |
| `generic/dry/textured.ts` | `texture = material.texture[0]` |
| `generic/yuv2rgb/yuv2rgb.ts` | `y_plane=[0]`、`u_plane=[1]`、`v_plane=[2]`（视频 YUV） |

slot 顺序规则：`material.texture[i]` 的 i 即 `.mat` 中 `texture[i]` 的下标；多 pass 时每 pass 只绑定自己用到的槽（例如 pass2 只绑 `[1]`/`[2]`）。材质可用 `texture_name[i]` 覆盖语义名（23 个 `.mat`，见 §6）。环境反射 `texture_reflection` 总是指向 `material/environment/*.tobj`（立方体，见 §8）。

## 6. `.mat` 材质

### 6.1 schema（实测字段全集 + 频率）

| 字段 | 次数 | 类型 | 含义 |
|---|---|---|---|
| `material` | 3550 | string | 效果名（含或不含 `.fx` 后缀；可紧跟 `{`） |
| `texture[0..2]` | 3163 / 1678 / 455 | string(.tobj) | 纹理槽，绝对或相对当前目录 |
| `texture` | 381 | string(.tobj) | 单槽简写（等价 `texture[0]`） |
| `ambient`、`diffuse` | 2880 / 2880 | vec3 | 材质环境色/漫反射色 |
| `specular` | 2955 | vec3 | 高光色 |
| `shininess` | 2955 | 数值 | 高光指数（可以是小数，见下） |
| `tint` | 2427 | vec3 | 着色乘子（进 `tint` 着色器常量） |
| `tint_opacity` | 112 | float | 透明度/混合系数（进 `tint.a`/`opacity` 常量） |
| `env_factor` | 39 | vec3 | 环境反射强度因子 |
| `normalmap[0]` | 2 | string(.tobj) | 法线贴图（仅 `bus.dif_spec.nm_offs` 材质使用） |
| `texture_name[0..1]` | 16 / 7 | string | 显式覆盖纹理语义名（`texture_base`/`texture_reflection` 等） |
| `matter` | 66 | string | 地表材质类型（见 §6.3） |
| `aux[0..3]` | 50 / 136 / 3 / 2 | float2/3/4 | 纹理坐标缩放/额外参数（见下） |
| `queue_bias` | 18 | int | 渲染队列偏移（decal 用 3/5，1 例 1） |
| `alpha_ref` | 1 | float | alpha 裁剪阈值（`model/vegetation/spruce.mat`，0.5） |

纹理槽数分布：0 槽 6 个、1 槽 1866、2 槽 1223、3 槽 455。`texture[i]` 连续出现，无空洞。纹理值全部带引号（5677/5677）；引用 5677 个 `.tobj`（5275 绝对路径、402 相对路径；其中 **1954 个引用在 `base/` 中找不到文件**，占 34.4%，多为未随包发布的车辆/标志模型，见 §13）。相对路径按 `.mat` 所在目录解析（`material/...` 下 322 处、`vehicle/` 40 处等）。

### 6.2 统计

**按 shader 名的材质数（top 20，实测；共 93 个不同名）**

| 效果名 | 数量 | | 效果名 | 数量 |
|---|---|---|---|---|
| `bus.dif_spec.add.env.fx` | 522 | | `bus.dif.a.fx` | 53 |
| `bus.dif_spec.fx` | 441 | | `wos.paint.dif_mask.add.spec.add.env.fx` | 45 |
| `bus.paint.dif_mask.add.spec.add.env.fx` | 405 | | `wos.dif_spec.add.env.fx` | 43 |
| `bus.dif.fx` | 297 | | `bus.dif_spec.weight.tg0.fx` | 42 |
| `ui`（别名） | 272 | | `bus.dif_spec.weight.weight.dif_spec.weight.tg1.fx` | 40 |
| `bus.dif_lum.fx` | 267 | | `bus.paint.dif_spec.add.env.fx` | 33 |
| `bus.building.add.env.day.fx` | 228 | | `bus.dif.a.over.fx` | 29 |
| `bus.sign.fx`（别名） | 185 | | `bus.building.day.fx` | 27 |
| `bus.none_spec.add.env.tintadd.fx` | 100 | | `bus.dif_spec.weight.fx` | 24 |
| `bus.dif.weight.dif.tg1.fx` | 87 | | `wos.dif_spec.fx` | 21 |

**shininess 直方图**（2955 个有值材质，39 个不同值）：`100`×1747、`4`×663、`16`×136、`1`×97、`50`×71、`10`×65、`90`×22、`64`×21、`8`×13、`20`×13、`60`×13、`5`×12、`15`×8、`40`×7、`6`×7、`35`×6（其余 23 个值各 ≤4）。**注意存在 `4.0001`（`/automat/04/609f84.mat`）**——按整数解析会失败，必须按 float 解析后再映射到 Godot roughness。

**其它统计**：`specular` 非零 1733 / 使用 2955（58.7%，其余 1222 为零）；`diffuse` 全为 (1,1,1) 的 2671/2880（其余为 0.2~0.9 灰度或纯黑）；`ambient` 全为 1 的 2651；`tint` 取值最多为 (1,1,1)·1239、(0.7,0.7,0.7)·869；`tint_opacity` 值域 0~1（0.1 最多 47、0.55 有 15、0.5 有 10）；`env_factor` 16 种值（1、0.7、0.6、0.2 ……）；`queue_bias` = 5×14、3×3、1×1。

**字段与 shader 的相关性（实测）**：`aux[0]` 50 个 → 42 个是 `bus.dif_spec.weight.tg0`（纹理坐标缩放，值多为 5×5/10×10/20×20）；`aux[1]` 136 个 → 82 个 `bus.dif.weight.dif.tg1`、40 个 `bus.dif_spec.weight.weight...tg1`；`matter` 66 个 → 全部是 `bus.dif_spec.weight*`（道路/地形）；`queue_bias` 18 个 → 12 个灯光贴片 + 投影；`tint_opacity` 112 个 → 99 个 `bus.none_spec.add.env.tintadd`（车辆玻璃）；`env_factor` 39 个 → 环境反射类效果；`normalmap[0]` 仅 2 个（灰熊/驼鹿动物模型，效果 `bus.dif_spec.nm_offs` ❓ 该效果不在 base/effect 中）；`alpha_ref` 仅 1 个（植被）。

### 6.3 `material.db`（实测，`base/material/material.db:1-7`）

```
0:static  1:road  2:road_snow  3:dirt  4:snow  5:grass  6:road_dirt
```
与 `.mat` 的 `matter` 字段取值完全对应（`road` 48、`dirt` 8、`grass` 4、`static` 3、`road_snow` 2、`snow` 1）。含义：地表材质分类 ID（道路/土壤/草地/雪等），供物理摩擦、音效、粒子使用；数值即索引。移植建议：映射到 Godot 物理材质/音效表，忽略对渲染无影响。

### 6.4 值格式与解析注意（实测）

- 首行两种写法：`material : "xxx"` 后换行；或 `material : "xxx" {` 同一行（3187/3550 带 `{`，363 不带）。
- 注释：`#` 开始到行尾（`.mat` 中也有，如 `/material/ui/map/arrow_gps.mat` 的 `aux[0] : { 0.5, 0.5, 1, 1 }   # sin parameters - bias, amplitude, frequency, phase`）。
- 空体材质 6 个（如 `/automat/01/f64552.mat` = `bus.none.fx` 无字段）；vec3 一律逗号分隔、3 分量，`aux[0..3]` 可为 2/3/4 分量。
- `shininess` 可带小数（4.0001）；`tint_opacity`/`alpha_ref` 为 float。

## 7. shader 名 → `.rfx` 解析（实测）

`.mat` 首行的效果名需映射到 `base/effect/` 下的 `.rfx`：

1. **直接匹配**：去掉尾部 `.fx`（若存在）→ 在"全部 `.rfx` 的 effect 名"字典中查找。`.mat` 有 302 个名字不带 `.fx`（如 `bus.dif`、`bus.projection.zeq.add`），需先查原名再查加 `.fx`。
2. **别名表**：`base/effect/bus/effect_alias.txt:1-3`：`bus.none→generic/dry_void/dry.none.rfx`、`bus.flare→generic/dry_vcol_tex/dry.vcol.tex.fog.add.rfx`、`bus.sign→generic/dry_vcol_tex/dry.sign.rfx`；`base/effect/generic/effect_alias.txt:1`：`ui→generic/ui/ui.over.rfx`。别名键可能不带 `.fx`，`.mat` 中常带 `.fx`，两级都要试。
3. **前缀映射（移植建议，❓ 原版行为未证实）**：`wos.*`/`eut.*` 在 `base/effect` 中不存在，但把前缀替换为 `bus.` 后 **178+8 个材质全部命中**（wos.paint.dif_mask.add.spec.add.env etc.）。wos/eut 疑为 18 Wheels of Steel / Euro Truck 系列遗留名（❓），bus 效果疑为其超集；映射后再走 1/2 步。
4. 目录不参与解析（name→file 字典即可）；`base/effect` 下无索引文件。

解析结果（3550 个 `.mat`）：直接匹配 2891、别名 463、前缀映射命中 178+8、**未解析 10 个（5 个不同名）**：

| 未解析名 | 材质数 | 位置 | 说明 |
|---|---|---|---|
| `road` | 4 | `/material/prefab/concrete0{1-4}.mat` | 非法线名字，疑似引擎内建材质类 ❓ |
| `vegetation` | 1 | `/model/vegetation/spruce.mat`（带 `alpha_ref` 0.5） | 同上 ❓ |
| `bus.dif_spec.env` | 2 | `/automat/{6b/4cd3b6,ee/82e96a}.mat` | 疑似旧版效果名；对应 `bus.dif_spec.add.env` ❓ |
| `bus.dif_spec.nm_offs` | 2 | `/automat/{7f/ed0a26,95/bf6d30}.mat`（带 `normalmap[0]`） | 法线贴图偏移效果，数据中无同名 `.rfx` ❓ |
| `bus.dif_spec.add.env_nofresnel.fx` | 1 | `/automat/kk/cinzax.mat` | 名为"无菲涅耳"变体，未发布 ❓ |

移植兜底：`road`/`vegetation` → 不透明受光材质（植被用 `alpha_ref` 做 alpha scissor）；`bus.dif_spec.env`/`nm_offs`/`nofresnel` → 回退到 `bus.dif_spec.add.env` 逻辑（丢弃 normalmap）。

## 8. `.tobj` 纹理对象（二进制，实测布局）

350 个 `.tobj` 全部可解析。**实测布局**（偏移为十进制字节；小端）：

| 偏移 | 长度 | 内容 | 实测值 |
|---|---|---|---|
| 0 | 4 | magic | 恒为 `01 0A B1 70`（LE uint32 0x70B10A01），350/350 |
| 4 | 16 | 保留 | 全 0 |
| 20 | 4 | ❓ | 349 个 =1，1 个（`material/ui/brand_/brand.tobj`）=0 |
| 21-23 | 3 | 保留 | 全 0 |
| 24 | 1 | 纹理类型 | 2=2D（347 个）、5=立方体贴图（3 个） |
| 25 | 1 | ❓ | 2D=0、cube=2 |
| 26-28 | 3 | mag/min/mip filter | 3 / 3 / 3（140）或 2（210） |
| 29 | 1 | — | 0 |
| 30 | 1 | address U | 0（153）/2（197） |
| 31 | 1 | address V | 0（155）/2（195） |
| 32 | 1 | address W | 0（347）/2（仅 3 个 cube） |
| 33 | 1 | ❓ | 0（145）/1（205） |
| 34 | 6 | ❓ | 典型 `00 00 00 C4 42 00`（brand.tobj 为 `00 00 00 3D 38 00`）；若按 float 读偏移 35 得 98.0f |
| 40 | 4 | 记录长度 L | 路径字符串字节数 |
| 44 | 4 | 保留 | 0 |
| 48 | L | 路径（ASCII，无 NUL） | 如 `/material/terrain/asphalt.dds` |

记录可重复：`type=2` 只 1 条；`type=5`（cube）**6 条**，每条 = `uint32 长度 + uint32 0 + path`，顺序实测为 `s, s, t, b, s, s`（`s=generic_s.dds` 四个侧面、`t=generic_t.dds` 顶、`b=generic_b.dds` 底）。三个 cube 文件：`/material/environment/{generic_reflection,vehicle_reflection,water_reflection}.tobj`，六面路径完全相同。`.tobj` 引用的 `.dds` 在 `base/` 中 **350/350 存在**。

❓ 未解字节：偏移 20/25/33/34-39 的语义（新版 SCS `.tobj` 在此区域有 anisotropy/compress/colorspace 等字段，但本 2007 版数据无法从内容反证）；filter/address 的枚举编号含义（例如 0/2/3 对应 wrap/clamp/linear 的哪种排列）也未能唯一确定——移植时建议以 mag=min=linear、mip=trilinear、addr 0/2 均按 repeat/clamp 二选一试配（`.tobj` 上除 cube 外 addrW 恒 0）。

## 9. `defaults.sii` 参数包 → 着色器常量（实测 + 推断）

`base/effect/bus/defaults.sii:6-15` 声明 7 个参数包：`camera`、`model`、`fog`、`scene_light`、`truck_light`、`paint`、`texcoord`，各包字段为引擎默认值（注释称"Defaults are perfect"）。与编译着色器头部 `#semantic`/`#var` 对照（实测统计见 §3）得到常量语义表：

| 常量（着色器语义） | 出现次数 | 来源 | 说明 |
|---|---|---|---|
| `transform.mvp_matrix` / `mv_matrix` / `p_matrix` | 293 顶点程序 | `camera` 包 | 相机/投影矩阵，光照在视图空间计算 |
| `sun.es_direction` / `sun.ambient` / `sun.diffuse` / `sun.specular` | 205 | `scene_light` 包 ← `sun_data.def` 对应列 | `es_`=eye space，`ws_`=world space |
| `truck.es_position`、`truck.es_direction`、`truck.spot_exponent`、`truck.attenuation`、`truck.ambient/diffuse/specular` | 205 | `truck_light` 包（运行时车辆灯光） | 近车灯光 |
| `fog_color` | 75（.fp+.nvfp 合计） | `fog` 包 ← `sky_data.def` 的 fog color | `.a` 分量实测 = 雾密度（见公式） |
| `texgen_0/1/2.gen_x/gen_y/gen_matrix`、`texmatrix_0/1`、`texgen_projection`、`texgen_attenuation` | 95/40/5 顶点程序 | `texcoord` 包 ← 材质 `aux[]` | 纹理坐标生成/缩放 |
| `environment` | 12（.fp+.nvfp） | `scene_light`/`sun_data.environment` | 环境反射颜色乘子 |
| `tint`、`tint.a` | 6 | 材质 `tint` / `tint_opacity` | 见 §6 |
| `blend`、`opacity` | 6 / 3 | 材质 `tint_opacity` ❓ | 混合因子 |
| `paint_color` | 3 | `paint` 包（车辆涂装） | 车漆颜色 |
| `fresnel` | 9 | ❓ 未在 `.mat`/sun/sky 中找到对应字段 | 玻璃菲涅耳 scale/bias（着色器注释 `fresnel = saturate(vd_edge_factor * scale + bias)`） |
| `texture_*`（base/over/mask/spec/reflection/attenuation/normal）、`y/u/v_plane` | 片元 sampler | `.ts` 纹理阶段 + `.mat` 纹理槽 | 见 §5 |
| `water.ws_eye_position`、`water_color`、`horizon_color`、`water_fog_distances` | 5 | `base/effect/bus/water/` 专用参数 | 水面专用 |

**雾的确定性公式（实测，由 ARB 汇编读出）**：`base/effect/bus/dif/arb2.fp:19-32` + `base/effect/bus/dif/arb2.vp:41,89`：
- 顶点：`v.fog_coord = −z_view`（视图空间深度，`MOV result.fogcoord.x, -R0.w`）；
- 片元：`c[0] = (fog_color.rgb, density)`，`f = exp2(−1.4423828 · (density·z_view)²) = exp(−(density·z)²)`；
- 输出：`color = lerp(fog_color, lit_color, f)`；`alpha = tex.a · diffuse.a`；`density`/`fog_color` 即 sky_data 的 fog density（0.001~0.014）与 fog color/255，可直接用于 Godot 雾。

**光照公式（实测）**：顶点程序把 `sun.ambient + sun.diffuse·max(N·L,0)` 与 truck 灯项相加后乘顶点色，写入 `diffuse`；`specular` 通道写 `sun.specular·(...)+truck.specular`（`base/effect/bus/dif/arb2.vp:80-87`）；片元 `color = tex_base · v_diffuse + v_specular`，再做雾混合（`arb2.fp:24-32`）。材质 `ambient/diffuse/specular/shininess` 在这些可编程着色器中**没有对应常量**（293 个 `.vp` 的常量语义全集只有 transform/sun/truck/texgen/water）→ 推断 ❓ 它们只服务 `arb/arb1` 固定功能路径（D3D 材质状态）；现代路径主要靠 `tint`、`environment`、`env_factor`/纹理表达。移植取舍：把 `diffuse` 作为 albedo 乘子、`specular` 映射 roughness、`shininess` 映射 glossiness（数据 98% 为默认值，风险低）。

## 10. `sun_data.def` / `sky_data.def`

### 10.1 `sun_data.def`（实测，`base/def/sun_data.def:1-164`）

全局字段：`tunnel_light:"< 229 158 28 >"`（隧道灯光颜色）、`sun_count:37`。每行 `sunN:"名称 | ambient | diffuse | specular | environment | skybox 色 | 太阳方向 | lamps | night | 太阳模型"`，竖线分隔（`parse by '|'`，各列内空格分隔 3 个 0~255+ 整数）；`sunN` 下标 0~36。

列定义（实测范围）：名称＝场景/时段名（可含 `/` 表示多场景共用）；ambient 0~151；diffuse 0~409（14 行 >255，**overbright**）；specular 90~300（15 行 >255）；environment 59~331（6 行 >255）；skybox 色 217~255；太阳方向＝世界空间 float3（11 种取值）；lamps＝路灯开关（true×9）；night＝夜间标记（true×20）；太阳模型＝flare 模型 `/model/flare/sun*.pmd`（19 个有值，空=不显示）。

全部 37 条（名称 / amb / dif / spec / env / 方向 / lamps,night / 模型），便于逐行核对：

| # | 名称 | ambient | diffuse | specular | environment | 方向 | lamps/night | 模型 |
|---|---|---|---|---|---|---|---|---|
| 0 | city_day_clear | 143 143 124 | 255 255 255 | 300 300 300 | 255 255 255 | 0 -0.95 -1 | f/f | sun.pmd |
| 1 | city_day_cloudy | 116 116 116 | 255 255 255 | 300 300 300 | 255 255 255 | 0 -0.55 -1 | f/f | sun.pmd |
| 2 | city_day_bad | 77 77 77 | 238 238 238 | 255 255 255 | 255 255 255 | 0 -0.95 -1 | f/t | — |
| 3 | city_day_rain | 51 51 51 | 168 168 168 | 201 228 252 | 255 255 255 | 0 -0.95 -1 | f/t | — |
| 4 | city_morning_clear | 87 101 119 | 218 224 233 | 300 300 300 | 255 255 255 | 0 -0.55 -1 | f/t | — |
| 5 | city_morning_cloudy | 107 121 148 | 251 252 253 | 300 300 300 | 255 255 255 | 0 -0.55 -1 | f/t | — |
| 6 | city_sunset_clear | 134 122 98 | 241 227 205 | 200 200 200 | 255 255 255 | 0 -0.28 -1 | t/t | sun1.pmd |
| 7 | city_sunset_bad | 93 93 93 | 176 116 87 | 300 300 300 | 255 255 255 | 0 -0.24 -1 | t/t | — |
| 8 | city_night | 81 74 68 | 0 0 0 | 90 90 90 | 255 255 255 | 0 -0.75 -1 | t/t | — |
| 9 | snow_fog | 150 150 150 | 108 102 98 | 300 300 300 | 255 255 255 | 0 -0.95 -1 | f/f | — |
| 10 | snow_clear | 111 141 151 | 237 239 239 | 300 300 300 | 255 255 255 | 0 -0.35 -1 | f/f | sun.pmd |
| 11 | snow_fog_lights | 150 150 150 | 108 102 98 | 300 300 300 | 255 255 255 | 0 -0.95 -1 | f/t | — |
| 12 | schoolbus2 | 70 70 70 | 406 409 397 | 300 300 300 | 64 163 255 | 0 -0.75 -1 | f/f | sun.pmd |
| 13 | airport1 | 70 70 70 | 406 409 397 | 300 300 300 | 64 163 255 | 1 -0.65 1 | f/f | sun.pmd |
| 14 | factory1 | 70 70 70 | 406 409 397 | 300 300 300 | 153 206 255 | 1 -0.75 1 | f/f | sun.pmd |
| 15 | factory6/suburb1 | 70 70 70 | 406 409 397 | 300 300 300 | 153 206 255 | 0 -0.75 -1 | f/f | sun.pmd |
| 16 | city3 | 98 122 140 | 350 350 350 | 255 248 202 | 182 238 250 | -0.6 -0.55 1 | f/f | sun.pmd |
| 17 | factory4 | 98 122 140 | 350 350 350 | 255 248 202 | 182 238 250 | 0 -0.55 -1 | f/f | sun.pmd |
| 18 | history2/long3 | 98 122 140 | 350 350 350 | 255 248 202 | 204 243 233 | 0 -0.55 -1 | f/f | sun.pmd |
| 19 | prison1 | 128 127 118 | 350 350 350 | 255 248 202 | 204 243 233 | 0 -0.55 -1 | f/f | sun.pmd |
| 20 | schoolbus3 | 98 122 140 | 350 350 350 | 255 248 202 | 204 243 233 | 0 -0.55 -1 | f/f | sun.pmd |
| 21 | schoolbus4 | 98 122 140 | 350 350 350 | 255 248 202 | 204 243 233 | 0.7 -0.55 -0.7 | f/f | sun.pmd |
| 22 | factory5 | 61 55 43 | 214 214 252 | 185 185 254 | 102 148 204 | 0 -0.95 -1 | f/t | — |
| 23 | airport2/hotel1 | 34 36 38 | 340 297 204 | 233 232 218 | 218 233 232 | 0 -0.55 -1 | f/t | — |
| 24 | schoolbus1 | 45 48 51 | 301 280 179 | 233 232 218 | 218 233 232 | 0 -0.55 -1 | f/t | — |
| 25 | factory3/suburb3 | 38 38 38 | 235 237 166 | 233 232 218 | 184 220 255 | 0 -0.55 -1 | f/t | — |
| 26 | city1/hotel3 | 64 47 41 | 312 275 202 | 296 256 256 | 331 120 70 | 0 -0.28 -1 | t/t | sun1.pmd |
| 27 | factory2/history1 | 64 47 41 | 264 193 56 | 251 217 217 | 281 102 59 | 0 -0.28 -1 | t/t | sun1.pmd |
| 28 | long3 | 64 50 0 | 204 204 204 | 251 217 217 | 281 102 59 | 0 -0.28 -1 | t/t | sun1.pmd |
| 29 | city2/prison3 | 63 63 63 | 176 116 87 | 255 201 145 | 128 128 178 | 0 -0.24 -1 | t/t | — |
| 30 | history3 | 38 35 32 | 60 60 0 | 90 90 90 | 160 160 80 | 0 -0.75 -1 | t/t | — |
| 31 | hotel2 | 90 90 90 | 128 121 116 | 200 200 200 | 280 280 280 | 0 -0.95 -1 | f/f | — |
| 32 | airport3 | 80 80 80 | 200 200 200 | 200 200 300 | 225 225 300 | 0 -0.95 -1 | f/t | — |
| 33 | suburb2 | 98 122 140 | 250 250 250 | 255 248 202 | 204 243 233 | 0 -0.55 -1 | f/f | sun.pmd |
| 34 | city4 | 150 150 150 | 235 237 166 | 233 232 218 | 184 220 255 | -0.75 -0.75 -0.15 | f/f | sun.pmd |
| 35 | long4 | 20 20 20 | 140 140 140 | 200 200 300 | 225 225 300 | 0 -0.95 -1 | t/t | — |
| 36 | long5 | 28 28 28 | 185 187 116 | 233 232 218 | 184 220 255 | 0 -0.55 -1 | f/t | — |

解析规则：`sun_count` 必须与行数一致；列数 9~10（最后"太阳模型"可省）；名称可含 `/`（任务/场景按名引用）；RGB 允许 >255（overbright），渲染时不要 clamp 到 1 再用于光照强度，建议 `color = v/255` 保留 HDR（e.g. 406/255≈1.59）；方向向量非单位化（多数 y=-0.55~-0.95, z=-1），使用时 normalize。

### 10.2 `sky_data.def`（实测，`base/def/sky_data.def:1-23`）

全局字段：`sky_count:14`、`skybox_prefix:"/model/skybox/"`。每行 `skyNN:"名称 | 侧面纹理 | 顶面纹理 | 雾色 RGB | 雾密度 | rain | snow"`。

| # | 名称 | 侧面 tobj | 顶面 tobj | 雾色 | 密度 | rain | snow |
|---|---|---|---|---|---|---|---|
| 00 | clear | sky_nocloud.tobj | sky_noclaud_top.tobj | 140 133 154 | 0.0015 | f | f |
| 01 | cloudy | sky0.tobj | sky0_top.tobj | 102 118 142 | 0.0029 | f | f |
| 02 | bad | sky_cloudy.tobj | sky_cloudy.tobj | 249 249 249 | 0.0140 | f | f |
| 03 | rain | sky_rain.tobj | sky_rain.tobj | 78 78 78 | 0.0080 | t | f |
| 04 | dawn_clear | sky_dawn_clear.tobj | sky_dawn_clr_top.tobj | 132 150 164 | 0.0018 | f | f |
| 05 | dawn | sky_dawn.tobj | sky_dawn_top.tobj | 67 40 39 | 0.0042 | f | f |
| 06 | yellow | sky_yellow.tobj | sky_yellow_top.tobj | 106 70 21 | 0.0028 | f | f |
| 07 | red_rain | sky_sunset.tobj | sky_sunset_top.tobj | 101 56 54 | 0.0050 | t | f |
| 08 | night | sky_night.tobj | sky_night_top.tobj | 0 0 0 | 0.0040 | f | f |
| 09 | snow_fog | sky_cloudy.tobj | sky_cloudy.tobj | 255 255 255 | 0.0040 | f | t |
| 10 | snow_clear | sky_nocloud.tobj | sky0_top.tobj | 101 107 152 | 0.0010 | f | f |
| 11 | pure_fog | sky_cloudy.tobj | sky_cloudy.tobj | 200 200 200 | 0.0050 | f | f |
| 12 | white_night | sky_fog.tobj | sky_fog.tobj | 220 220 220 | 0.0140 | f | t |
| 13 | dark_night | sky_cloudy_night.tobj | sky_cloudy_night.tobj | 50 50 50 | 0.0040 | f | f |

纹理名需拼 `skybox_prefix` 得到 `/model/skybox/<tobj>`（由纹理加载层再转 `.dds`）。密度范围 0.001~0.014，直接代入 §9 的 `f = exp(−(density·z)²)`。rain=2 个、snow=2 个（对应天气粒子/路面湿滑切换）。

### 10.3 Godot 移植映射（建议）

- `sun.diffuse` → `DirectionalLight3D.light_color = diffuse/255`、`light_energy ≈ max(diffuse)/255`（保留 overbright）；`direction` → `DirectionalLight3D` 的 `-direction`（注意车辆 +Z 前 vs Godot -Z 前，按 AGENTS.md 换算）；`sun.ambient` → `Environment.ambient_light_color = ambient/255`。
- `sun.environment` → 反射探针的 tint/叠加项（shader 里 `environment * reflection_texel`，`base/effect/bus/dif_spec_add_env/nv1x.nvrc:14-17`）。
- `sun.specular` → 高光强度；`lamps`/`night` → 路灯开关与车灯（lightmap/自发光）切换条件；`太阳模型` → 天空 flare billboard。
- `sky_data`：侧面/顶面 tobj → 天空盒（`PanoramaSkyMaterial` 双层）；`fog color` → `Environment.fog_light_color`，`density` → 自定义指数平方雾 `exp(-(density·d)²)`（Godot 内建雾需调参或自写着色器逼近）；`material.db`/`matter` → 物理摩擦、音效、粒子（与渲染无关）。

## 11. 与现有解析器对照：缺口清单（实测代码）

### 11.1 `src/core/fs/MatFile.cs`（84 行）

已支持：`material`（取引号内 shader，L35）、`texture[i]` 连续槽（L38-42）、`texture` 简写 + 目录补全（L45-53）、`ambient/diffuse/specular/env_factor/tint`（vec3，L55-59）、`shininess`（`long.Parse`，L60）、`tint_opacity`（L61）、tobj 加载（L63-76）。

缺口（按影响排序）：
1. **不解析 `texture_name[i]`**（23 个材质）→ 显式语义名覆盖会丢，导致纹理绑错槽。
2. **不解析 `normalmap[i]`**（2 个材质，`bus.dif_spec.nm_offs`）→ 法线贴图丢失。
3. **不解析 `matter`（66 个）+ `material.db` 映射** → 失去地表分类（物理/音效/粒子）。
4. **不解析 `aux[0..3]`**（50+136+3+2）→ texgen/texcoord 缩放/水面参数丢失；`bus.dif_spec.weight.tg0`（42 个道路材质）的 UV 缩放依赖 `aux[0]`。
5. **不解析 `queue_bias`（18 个）/`alpha_ref`（1 个）** → decal/投影的渲染顺序、植被 alpha 裁剪阈值丢失。
6. `shininess` 用 `long.Parse`（L60）→ `4.0001` 会抛异常（`/automat/04/609f84.mat`），应 `float.Parse`。
7. 不保留原始 `material` 字符串的"有无 `.fx`"信息；不建 shader→`.rfx` 解析（`road/vegetation/wos/eut` 等 10 个未解析材质会直接失败）。
8. 空体材质（6 个）可用；`#` 注释由 `DefReader` 截断（L29-34）处理，但 `keys.Add`（L48）遇重复键会抛异常（实测 0 例）。

### 11.2 `src/core/fs/TobjFile.cs`（80 行）

已支持：magic（L36）、bias/type/filter/addr 字段读取（L38-49）、单路径长度/路径（L53-55）、按 tobj 目录解析相对 dds（L65-71）、加载 DDS（L74）。

缺口：
1. **cube map 只读第一条记录**（L53-55）：type=5 的 6 面路径全丢；`generic_reflection/vehicle_reflection/water_reflection` 三个环境反射 tobj 会退化成单张 `generic_s.dds` → 反射错误。需要 `List<TobjPathRecord>` + `IsCube`。
2. 未保留 `type`（2/5→`ImageTexture`/`Cubemap`）、`bias`/filter/addr 采样器字段，以及未解字节（偏移 20/25/33/34-39）。
3. 路径 → DDS 的解析逻辑假定"tobj 目录 + 相对路径"，对 `/` 绝对路径需先剥前导斜杠（当前 `NormalizeRelativePath` 是否处理需确认）；cube 的 6 个路径需分别处理。
4. 无错误回退策略（缺失 `.tobj` 只 warn 后 `ImageData=null`）；考虑到 1954/5677 处纹理引用缺失（见 §6.1），需要占位纹理机制。

## 12. 解析器实现规格（C# 建议）

```
// 引擎无关层 src/core/fs/
MatFile: ShaderName, TextureSlots[], TextureNames[]?, NormalMaps[]?,
  Ambient/Diffuse/Specular/Tint/EnvFactor(float3?), Shininess(float), TintOpacity(0.5f),
  QueueBias?, AlphaRef?, Matter?, MatterId(-1), Aux[4][]?, Tobjs[]
MatLibrary: Effects{effect名→rfx路径}, Aliases{effect_alias.txt}, TryResolve(shaderName,out FxEffect)
  // 1)原名/去 .fx → 2)alias → 3)wos./eut.→bus. 前缀回退 → 4)默认受光兜底
FxEffect{Name,RenderClass,Flags,Techniques[]}
FxTechnique{Path,PassCount,Passes[]}
FxPass{Class,StateSetup,TextureSetup,VertexSetup,FragmentSetup, RenderState?, TextureStage[]}
RenderState{DepthFunc,DepthWrite,DepthOffset,Cull,BlendSrc,BlendDst,BlendEnabled,AlphaTest,AlphaRef,ColorWrite}
TextureStage{Semantic, Source=MaterialSlot(i)|FixedPath}
TobjFile{Type(2D/Cube), IsCube, Paths[]（1 或 6 条记录）, 采样状态字段}
SunDef{Index,Name,Ambient/Diffuse/Specular/Environment/Skybox(byte3),Direction(float3),Lamps,Night,SunModel?}
SkyDef{Index,Name,SideTobj,TopTobj,FogColor(byte3),FogDensity,Rain,Snow}
```

关键实现约定：
- 只解析 `.rfx` 的 render 级与 pass 级字段（同名 `class` 用花括号层级区分，pass 数按 `pass_count`+`pass` 块双重校验）；效果索引只建一次（2029 条），材质解析失败回退"不透明受光材质"并记录警告（覆盖率 3540/3550）。
- **移植取现代路径**（`arb2` 或 `sm3x` 的 technique）：2024/2029 个效果单 pass；只有 4 个效果需要 2 pass（asmooth ×2、dif_opac.add.env、none_spec.add.env.tintadd）；`dry.none` 为 0 pass（跳过渲染）。
- 渲染状态映射 Godot：`depth.func` → `Material.render_priority`/自定义 shader 深度比较；`depth.write=false + offset=true` → decal 用 `render_priority + polygon offset`；`alpha gequal ref` → `AlphaScissorThreshold`；`blend src_alpha/one` → `BaseMaterial3D.BLEND_MODE_ADD`；`dst_color/zero` → `BLEND_MODE_MUL`。
- 纹理语义绑定：先按 `.ts` 槽序取 `material.texture[i]`，若材质有 `texture_name[i]` 则改为"按语义名匹配"；环境反射槽加载为 Cubemap（6 面）。

## 13. 未解问题（明确标注，不猜测）

1. `flags` 低位的完整定义：bit2（add/tintadd 共有）、bit5/bit6（dry 系的 add/sub 相关）、bit9 vs bit16（bus 系与 dry 系的"有 blend"用不同位）只验证到强相关，未得到枚举定义；bits28-31 仅 building 4 个效果各用一次。
2. `.rs` 文件名 token 语法（`x_`/`xx_`/`nc_`/`nz_`/`zf/zg/zl`）只能从内容解析出部分含义，未见规范或索引；解析必须读文件内容。
3. `.tobj` 偏移 20/25/33/34-39 的字段语义、filter/address 的枚举编号映射未解。
4. `fresnel`/`blend`/`opacity` 常量来源未解（`environment` 对上 sun environment、`tint` 对上 tint 属推断）；现代路径下材质 `ambient/diffuse/specular/shininess` 是否有实际作用也未解（着色器常量表中没有它们，可能只用于 FFP 路径或已烘焙进顶点色）。
5. 10 个未解析材质（`road`、`vegetation`、`bus.dif_spec.env`、`bus.dif_spec.nm_offs`、`bus.dif_spec.add.env_nofresnel`）对应的效果文件不存在于 `base/effect`；`wos.`/`eut.`→`bus.` 前缀替换只是移植期**建议**，原版是否这么做无法从数据判定。
6. `bus.dif_spec.add.env` 的 `arb` 路径只有 1 pass 且不带 env（与 arb1 的 2 pass 不一致）——缺陷还是刻意简化未解；另 `1954/5677` 纹理引用在 `base/` 中缺失（`/vehicle/truck`、`/vehicle/trailer`、`/model/sign` 等目录整体不存在，`base/vehicle/` 只有 ai/driveable/wheel）——是数据裁剪还是原始发行就未附带，未解；移植需占位纹理兜底。
