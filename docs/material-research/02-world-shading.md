# 02 世界 / 通用效果族着色数学重建（`dry*` / `ui` / `yuv2rgb`）

> 范围：`base/effect/generic/` 下 `dry`（共享状态/纹理槽库）、`dry_tex`、`dry_vcol`、`dry_vcol_tex`、`dry_void`、`ui`、`yuv2rgb`；另外定位并说明世界建筑/招牌/光晕真正使用的 `bus.building.*`、`bus.sign`、`bus.flare`，以及它们与通用 `dry*` 族的分界。
> 方法：PowerShell 对 641 个通用族 `.rfx`、3550 个 `.mat` 全量扫描；文本源码 `.fgl/.vgl/.nvrc` 作语义主线，`.vp/.fp/.nvfp/.atifs` 汇编交叉验证；SM2/SM3 二进制只校验容器头与内嵌常量，未逐指令解析。
> 证据分级：**实测** = 可直接在文件行验证；**❓** = 推断或未证实。文中 `base/...` 路径均相对仓库根，行号为实测。
> 交叉文档：数据格式/材质解析见 `01-effect-format.md`；bus 车辆系列数学见 `03-bus-shading.md`。

---

## 0. 速查结论

1. `dry_tex` / `dry_vcol` / `dry_vcol_tex` 三族**完全没有动态光照**：顶点程序不读 `NORMAL`，片元程序的 `#var` 头注释里没有任何 sun/truck/paint 常量（实测，见 §2.1）。
   - `dry_tex` = 纯纹理（`base/effect/generic/dry_tex/arb2.fp:14`）
   - `dry_vcol` = 纯顶点色（`base/effect/generic/dry_vcol/arb2.fp:12`）
   - `dry_vcol_tex` = 纹理 × 顶点色（`base/effect/generic/dry_vcol_tex/arb2.fp:16-17`）
2. 于是这三族里 **COLOR0 就是烘焙光照/AO/预乘颜色**（贴花的光色、阴影色、招牌亮度），不是 albedo 细节。移植物理材质时会"再打一遍光"，必须避免（❓由"无 NORMAL、无光照常量、公式无其它乘项"唯一可行解释推出）。
3. 世界的不透明几何（地形、路面、建筑模型）**并不用 `dry*`**，而是用 `bus.dif_spec*` / `bus.building.*`（动态 sun + truck 光照，§5）。`dry*` 的实际用途是**贴花、招牌、光晕、阴影、UI、地图**（§1.3）。
4. 雾只有一种形式：`f = exp2(-1.4423828 · (density · d)²)`，`d = -z_es`（眼空间前方深度）；`fog_color = (r/255,g/255,b/255, density)`，颜色与密度来自 `base/def/sky_data.def:7-22`、`base/effect/bus/defaults.sii:32`（`pp_fog`）。雾只作用于 RGB，α 不变。
5. 混合共 6 种（`add/mult/mult2/over/sub/tintadd`），加 `decal`、`noz`、`zfill`、`nc`、`zeq` 等状态修饰；完整"后缀 → 状态文件 → 混合方程"对照见 §3。
6. 641 个 `.rfx` = 315 `dry_tex` + 221 `dry_vcol_tex` + 90 `dry_vcol` + 9 `dry_void` + 5 `ui` + 1 `yuv2rgb`，每个固定 10 个 path；通用族每个 path 单 pass（`dry.none` 例外：0 pass）。
7. 十个 path 的**数学一致**，差异只在 ① 雾由谁算 ② 指令数/精度 ③ 个别变体缺程序（`tm0` 缺 arb/arb1/nv1x，`yuv2rgb` 只实现现代 5 条路径）。见 §4。
8. `flags` 不是渲染状态编码：`dry.tex.mask.zfill` 的 flags 与 `dry.tex` 相同（都是 `2`），但状态完全不同；只能当效果生成器的特性标签看（§1.2、§3.5）。

---

## 1. 数据清单与统计

### 1.1 文件构成（实测，`base/effect/generic` 递归）

| 族 | `.rfx` | 顶点程序 | 片元程序 | 状态/纹理槽 | 说明 |
|---|---:|---|---|---|---|
| `dry` | — | — | — | `.rs` 88、`.ts` 2 | 三个 dry 族共享的状态与纹理槽库 |
| `dry_tex` | 315 | `.vp` 35、`.vgl` 18、`.vso` 14 | `.fp` 4、`.fgl` 4、`.nvfp` 2、`.nvrc` 4、`.atifs` 2、`.pso` 4 | 本地 `.rs` 4（`zeq_*`） | 纯纹理族 |
| `dry_vcol` | 90 | `.vp` 10、`.vgl` 6、`.vso` 4 | `.fp` 4、`.fgl` 4、`.nvfp` 2、`.nvrc` 4、`.atifs` 2、`.pso` 4 | 复用 `dry/*.rs` | 纯顶点色族 |
| `dry_vcol_tex` | 221 | `.vp` 25、`.vgl` 12、`.vso` 10 | `.fp` 4、`.fgl` 4、`.nvfp` 2、`.nvrc` 4、`.atifs` 2、`.pso` 4 | 复用 `dry/*.rs` | 纹理 × 顶点色族（含 `dry.sign`） |
| `dry_void` | 9 | `.vp` 5、`.vgl` 3、`.vso` 2 | `.fp` 2、`.fgl` 2、`.nvfp` 1、`.nvrc` 2、`.atifs` 1、`.pso` 2 | 本地 `.rs` 8 | 只写深度/不写颜色 |
| `ui` | 5 | — | — | — | 只含 `.rfx`，复用 `dry_vcol_tex` 的程序与状态 |
| `yuv2rgb` | 1 | `.vp` 3、`.vso` 2 | `.fp` 2、`.nvfp` 1、`.pso` 2 | `.ts` 1 | 三平面 YUV→RGB |

> `dry` 目录本身只有状态与纹理槽（`base/effect/generic/dry/textured.ts:1`、`untextured.ts:1`），没有程序；三个 dry 族的 `.rfx` 通过 `state_setup`/`texture_setup` 引用它们（例 `base/effect/generic/dry_vcol_tex/dry.vcol.tex.decal.rfx:18-19`）。

### 1.2 每族"程序变体 × 状态组合"（实测，按 arb2 path 统计）

| 族 | 程序变体（由 UV/雾决定） | 每变体 rfx 数 | 合计 |
|---|---|---:|---:|
| `dry_tex` | base / +fog / proj0 / proj0+fog / tg0 / tg0+fog / tm0 | 45 / 47 / 44 / 47 / 44 / 44 / 44 | 315 |
| `dry_vcol` | base / +fog | 45 / 45 | 90 |
| `dry_vcol_tex` | base（含 `dry.sign`）/ +fog / tg0 / tg0+fog / tm0 | 45 / 44 / 44 / 44 / 44 | 221 |
| `dry_void` | base / nc / zfill / nc.zfill / zgreat / nc.zgreat / zless / nc.zless（另有 0 pass 的 `dry.none`） | 8 + `dry.none` | 9 |
| `ui` | 复用 `dry_vcol_tex` base；状态改为 `nc_nz`（无剔除/无深度） | 5 种混合 | 5 |
| `yuv2rgb` | 固定单变体 | 1 | 1 |

要点：
- 程序变体只由 4 个编译开关决定：`DRY_FOG`、`DRY_TEXGEN_0`、`DRY_TEXMATRIX_0`、`DRY_TEXPROJ_0`（编译命令行里的 `-D`，例 `base/effect/generic/dry_tex/arb2.vp:3`、`arb2_tg0.vp:3`、`arb2_tm0.vp:3`、`arb2_proj0.vp:3`；雾开关例 `dry_vcol_tex/arb2_fog.vp:3`）。
- `proj0` 只存在于 `dry_tex`；`tg0/tm0` 只存在于 `dry_tex` 与 `dry_vcol_tex`；`zeq_*` 只出现在 `dry_tex` 的 fog/proj0+fog 变体；`zgreater` 只在 `dry_vcol`；`zless` 只在 `dry_void`；`mask.zfill` 只在 `dry_tex`。
- 每个 `.rfx` 的 10 个 technique 引用**同一份** `.rs`/`.ts`，只在 shader 文件上分 path（实测：641 个文件、6400 个 pass 行，状态/纹理槽在所有 path 上唯一）。

### 1.3 `.mat` 引用统计（实测，扫描 `base/**/*.mat` 的 `material : "..."`）

直接引用（效果名本身属于通用族）：

| 族 / 效果 | `.mat` 数 | 位置 | 用途 |
|---|---:|---|---|
| `ui`（别名 → `ui.over.rfx`） | 272 | `material/ui` 212、`font` 24、`script` 24、`uilab` 8、`system` 4 | 全部 UI/字体/任务图 |
| `dry.vcol.tex.fog.decal.add.fx` | 12 | `material/decal/lamp1..lamp12` | 路灯光晕（加色贴花） |
| `dry.vcol.tex.over.noz.fx` | 3 | `material/ui/map/{arrow_gps,map_3d,point_3d}` | 屏幕空间地图标记 |
| `dry.vcol.tex.fog.decal.sub` | 2 | `material/custom/model_shadow`、`material/decal/traffic_shadow` | 阴影（减色贴花） |
| `dry.vcol.decal.mult2.fx` | 1 | `material/road/tunnel_light` | 隧道灯光斑 |
| `dry.vcol.fx` | 1 | `material/ui/map/white` | 纯色 UI |
| `dry.tex` | 3 | `material/editor/{bcgmap,startpos}`、`system/notfound/notfound` | 编辑器/占位图 |
| `dry.void.zfill.fx` | 2 | `automat/0d/b84647`、`automat/db/84647`（showroom 底板） | 只写深度 |
| `yuv2rgb` | 0 | — | 由引擎视频播放调用（❓） |
| **直接合计** | **296** | | |

别名间接引用（`base/effect/bus/effect_alias.txt:1-3`、`base/effect/generic/effect_alias.txt:1`）：

| `.mat` 里的 material | 别名 | 实际 `.rfx` | `.mat` 数 |
|---|---|---|---:|
| `bus.sign.fx` | `bus.sign` | `generic/dry_vcol_tex/dry.sign.rfx` | 185（全部 `automat`，`/model/sign/overlay/*`） |
| `bus.flare.fx` | `bus.flare` | `generic/dry_vcol_tex/dry.vcol.tex.fog.add.rfx` | 4（`/model/flare/flare.tobj`） |
| `bus.none.fx` | `bus.none` | `generic/dry_void/dry.none.rfx`（0 pass） | 2 |
| `ui` | `ui` | `generic/ui/ui.over.rfx` | （272，已计入上表） |
| **间接合计** | | | **191** |

> 结论：通用族真实影响 **296 + 191 = 487 个材质**（占 3550 个 `.mat` 的 13.7%）；其余 3063 个材质走 `bus.*` 动态光照族（`03-bus-shading.md`）。

### 1.4 `flags` 观测（通用族的 `render.flags`，实测）

| 特性 | 位 | 例（effect = 十进制 / hex） |
|---|---:|---|
| 使用 COLOR0 | `0x1` | `dry.vcol` = 1；`dry.vcol.tex` = 3 |
| 使用纹理 | `0x2` | `dry.tex` = 2；`dry.vcol.tex` = 3 |
| 雾变体 | `0x10` | `dry.tex.fog` = 18 = `0x12` |
| decal（深度写关 + 偏移） | `0x100` | `dry.tex.decal` = 258 = `0x102` |
| `tg0` | `0x1000` | `dry.tex.tg0` = 4098 = `0x1002` |
| `proj0` | `0x2000` | `dry.tex.proj0` = 8194 = `0x2002` |
| `tm0` | `0x4000` | `dry.tex.tm0` = 16386 = `0x4002` |
| `nc`（关剔除） | `0x1000000` | `dry.tex.nc` = 16777218 = `0x1000002` |
| `zfill` | `0x2000000` | `dry.tex.zfill` = 33554434 = `0x2000002` |
| `noz`（无深度） | `0x4000000` | `dry.tex.noz` = 67108866 = `0x4000002` |
| `zgreater` | `0x8000000` | `dry.vcol.over.zgreater` = 135331841 = `0x8110001` |
| 混合码 `over` | `0x00110000` | `dry.tex.over` = `0x110002`；`dry.vcol.over` = `0x110001` |
| 混合码 `mult` | `0x00210000` | `dry.tex.mult` = `0x210002` |
| 混合码 `mult2` | 通常 `0x00210000` | `dry.tex.mult2` = `0x210002`；**异常**：`dry.vcol.mult2` = `0x10001`、`dry.vcol.decal.mult2` = `0x10101` |
| 混合码 `sub` | `0x00310040` | `dry.tex.sub` = `0x310042` |
| 混合码 `add` | `0x00410060` | `dry.tex.add` = `0x410062`；`dry.vcol.tex.fog.add` = `0x410073` |
| 混合码 `tintadd` | `0x00030020` | `dry.vcol.tintadd` = `0x30021` |

反例（说明 flags 不能当状态用）：
- `dry.tex.mask.zfill`（状态 = 无剔除 + 深度写 + polygon offset + α 测试 + 颜色写关）的 flags 仍是 `2`，与 `dry.tex` 完全相同（实测 `base/effect/generic/dry_tex/dry.tex.mask.zfill.rfx:6`）。
- `ui.over` 的 flags（1114115 = `0x110003`）与 `dry.vcol.tex.over` 完全相同，但 `ui` 用的是无剔除/无深度状态（`ui.over.rfx:6` 对照 `:18`）。

---

## 2. 通用族着色数学

### 2.1 顶点阶段（以 `arb2` 路径为参考，其余 path 同义）

| 顶点输入 | `dry_tex` | `dry_vcol` | `dry_vcol_tex` | `dry_void` | 证据 |
|---|:--:|:--:|:--:|:--:|---|
| `POSITION` | ✓ | ✓ | ✓ | ✓ | 各 `arb2.vp` 的 `#var` 段 |
| `COLOR0` | ✗ | ✓ | ✓ | ✗ | `dry_vcol/arb2.vp:11`、`dry_vcol_tex/arb2.vp:11` |
| `NORMAL` | ✗ | ✗ | ✗ | ✗ | 全族 `.vgl/.vp` 扫描无 `NORMAL` |
| `TEXCOORD0` | ✓ | ✗ | ✓ | ✗ | `dry_tex/arb2.vp:11`、`dry_vcol_tex/arb2.vp:12` |
| sun/truck/paint 常量 | ✗ | ✗ | ✗ | ✗ | 全族文本程序扫描无 `sun./truck./scene_light`（仅 r2xx 有 `result.color.secondary` 清零） |
| `TEXCOORD1/2` | ✗ | ✗ | ✗ | ✗ | 通用族程序不声明/不写这两个槽；只有 bus 建筑族用 `TEXCOORD1`=漫反射和、`TEXCOORD2`=镜面（§5.2） |

顶点输出（`arb2` 语义；寄存器号随 path 平移）：

```
out.position = mvp_matrix · p                      # dry_tex/arb2.vp:18-21
out.TEXCOORD0 = uv0                                # 纹理族（dry_tex/arb2.vp:17）
out.TEXCOORD3 = COLOR0                             # 顶点色族（dry_vcol_tex/arb2.vp:19、dry_vcol/arb2.vp:17）
out.FOGC = -dot(p, MV_row2) = -z_es                # 仅 fog 变体（dry_vcol_tex/arb2_fog.vp:26）
```

- 顶点色在 `arb2/nv3x/nv4x/yuv2rgb` 等程序路径里被搬到 `TEXCOORD3` 供片元读取（`dry_vcol_tex/arb2.vp:16,19`；`nv3x` 见 `dry_vcol_tex/nv3x.nvfp:10`、`nv4x.fp:13`）。
- `r2xx` 路径除外：为配合 ATI 片元汇编，顶点程序额外把 `COLOR0` 写入 `result.color`（主色）并清零 `result.color.secondary`（`dry_vcol/r2xx.vp:21-23`、`dry_vcol_tex/r2xx.vp:23-26`）。
- `arb/arb1/nv1x` 是**固定功能顶点**：`.vgl` 只声明输入与 `mv_matrix/p_matrix`（例 `dry_vcol_tex/arb.vgl:3-9`），硬件完成变换；无光照计算，自然也没有 NORMAL。
- `dry_void` 顶点只做变换（`dry_void/arb2.vp:14-18`），无任何属性输出。

### 2.2 像素阶段（核心公式）

设 `T = tex2D(tex, uv)`、`V = COLOR0`（来自 TEXCOORD3）。三种基础组合：

```
dry_tex       : color = T                                # dry_tex/arb2.fp:14
dry_vcol      : color = V                                # dry_vcol/arb2.fp:12
dry_vcol_tex  : color = T * V                            # dry_vcol_tex/arb2.fp:16-17
```

伪 GLSL（与 ARB 指令一一对应，以 `dry_vcol_tex` + fog 为例）：

```glsl
// ==== vertex (dry_vcol_tex/arb2_fog.vp) ====
out.pos   = mvp * vec4(in.pos, 1.0);        // DP4 result.position.*, c[1..4]
out.uv    = in.uv;                          // MOV result.texcoord[0], vertex.texcoord[0]
out.col   = in.color;                       // MOV result.texcoord[3], vertex.color
out.fog   = -dot(vec4(in.pos,1.0), mv[2]);  // DP4 result.fogcoord.x, -v.position, c[7]
// mv[2] = 观察矩阵第三行（z 系数），故 out.fog = -z_es

// ==== fragment (dry_vcol_tex/arb2_fog.fp) ====
vec4 t   = texture(tex, in.uv);             // TEX R0, fragment.texcoord[0], texture[0], 2D
vec4 c   = t * in.col;                      // MUL R0, R0, fragment.texcoord[3]
float d  = in.fog * fogColor.w;             // MUL R1.x, fragment.fogcoord, c[0].w  (w=密度)
float f  = clamp(exp2(-(d*d) * 1.4423828), 0.0, 1.0); // EX2_SAT
out.rgb  = mix(fogColor.rgb, c.rgb, f);     // ADD/MAD: f*(c-fog)+fog
out.a    = c.a;                             // MOV result.color.w（α 不参与雾）
```

公式汇总（三种基础族 × fog）：

| 族 | `color.rgb`（无雾） | `color.a` | 有雾时 |
|---|---|---|---|
| `dry_tex` | `T.rgb` | `T.a` | `mix(fog.rgb, T.rgb, f)` |
| `dry_vcol` | `V.rgb` | `V.a` | `mix(fog.rgb, V.rgb, f)` |
| `dry_vcol_tex` | `T.rgb·V.rgb` | `T.a·V.a` | `mix(fog.rgb, T.rgb·V.rgb, f)` |

各基础族的最小伪 GLSL（与上表一一对应，无雾；含雾版本见上面的完整例子）：

```glsl
// dry_tex/arb2.fp:14
vec4 dry_tex()             { return texture(tex, uv); }
// dry_vcol/arb2.fp:12
vec4 dry_vcol()            { return COLOR0; }                 // COLOR0 来自 TEXCOORD3
// dry_vcol_tex/arb2.fp:16-17
vec4 dry_vcol_tex()        { return texture(tex, uv) * COLOR0; }
// 雾（fog 变体，dry_tex/arb2_fog.fp:22-30）
vec3 applyFog(vec3 c, float fogCoord) {
    float d = fogCoord * fogColor.w;                          // w = density
    float f = clamp(exp2(-(d*d) * 1.4423828), 0.0, 1.0);      // EX2_SAT
    return mix(fogColor.rgb, c, f);                           // f*c + (1-f)*fog
}
```

证据补充：`nv1x/nv2x` 寄存器组合器的作者注释直接给出语义（`base/effect/generic/dry_vcol_tex/nv1x.nvrc:7-24`：`col0.rgb = col0.rgb * tex0.rgb`、`col0.a = col0.a * tex0.a`；雾注释 `nv1x_fog.nvrc:18-24`：`out.rgb = lerp(fog.a, col0.rgb, fog)`）。`r2xx` 的文字汇编同样可读（`dry_vcol_tex/r2xx.atifs:8-15`：`SampleMap` → `PassTexCoord r3,t3` → `MUL r0.rgb,r0,r3`、`MUL r0.a,r0.a,color0.a`）。

**顶点色的角色**：由于 `dry*` 的像素公式没有任何光照项/法线/光照常量，`COLOR0` 只能是**离线烘焙好的最终光照**（或 AO/颜色调制）。对加色贴花（路灯）它是光色×强度，对阴影贴花（`sub`）它是"被减去的亮度"，对招牌（`dry.sign`）它是与纹理相乘的亮度。移植时不能把它当"顶点颜色细节"丢掉，也不能再叠加引擎光照。

### 2.3 雾的精确推导（实测）

以 `base/effect/generic/dry_tex/arb2_fog.fp:18-29` 与 `dry_vcol_tex/arb2_fog.fp:18-31` 为准：

```
c[1].x = 1.4423828                        # 近似 log2(e)
d      = fog_coord · fog_color.w          # fog_color.w = 雾密度
f      = saturate( exp2( -(d·d) · c[1].x ) )
       = saturate( exp2( -1.4423828·(density·d)² ) )
       ≈ exp( -(density·d)² )             # 与 GL_EXP2 雾一致
out.rgb = f·color.rgb + (1-f)·fog_color.rgb
out.a   = color.a                          # α 不受雾影响
```

- `fog_coord = -z_es`（`dry_tex/arb2_fog.vp:23`；`dry_vcol_tex/arb2_fog.vp:26`；nv2x/r2xx/nv4x 同式，寄存器号因 path 而异：`nv2x_fog.vp` 尾部 `DP4 result.fogcoord.x, -v.position, c[7]`，`nv4x_fog.vp` 为 `c[6]`）。
- 常量来源：`fog_color` 的 `.w` 在片元程序里与 `fogcoord` 相乘（`arb2_fog.fp:23`），即 `w = density`；`base/def/sky_data.def:7-22` 为每个天空给出 "fog color r g b | fog density" 两列（例 `sky00` = 140 133 154 / 0.001500），`base/effect/bus/defaults.sii:32` 的 `pp_fog` 是效果参数包入口。rgb 归一化到 0–1 由引擎完成（❓ 数据侧无显式 /255）。
- 精度差异：`dry_vcol` 族用 `1.442695`（精确 log2 e），其余族与 bus 族用 `1.4423828`（`dry_vcol/arb2_fog.fp:15` vs `dry_tex/arb2_fog.fp:18`）；数学等价，仅是 half 精度下的可表示值。
- 只有"程序路径"在片元内算雾；`arb/arb1/nv1x/nv2x/r2xx` 的 fog 变体片元程序与无雾版完全相同（例 `dry_tex/r2xx_fog.atifs:7-10` 与 `dry_tex/r2xx.atifs:7-10` 逐字相同），说明这些 path 的雾由**固定功能雾阶段**完成（❓ 引擎设置，状态文件里没有 fog 字段）。

### 2.4 `dry_void`：只写深度，不写颜色

- 顶点：仅变换（`dry_void/arb2.vp:14-18`）；片元：`MOV result.color, 0`（`dry_void/arb2.fp:11-13`，`.fgl` 为空 `ffix{}`：`arb.fgl:5-6`）。

```glsl
// dry_void/arb2.fp:13 —— 颜色恒 0，配合 .rs 的颜色写关，实际只影响深度
out.color = vec4(0.0);
```

- 状态全部带 `color { write: false false false false }`（例 `dry_void/xx_xx_no_color.rs:7-10`、`nc_xx_no_color.rs:7-10`）。
- 8 个变体 = 2（剔除/不剔除）× 4（深度 `less` / `always` / `greater` / `less` 重复）：
  - `dry.void` = `xx_xx_no_color.rs`（cull back、depth less、写深度）
  - `dry.void.zfill` = `xx_zf_no_color.rs`（depth always + 写深度）
  - `dry.void.zgreat` = `xx_zg_no_color.rs`（depth greater + 写深度）
  - `dry.void.zless` = `xx_zl_no_color.rs`（与 `dry.void` 状态等价，只是文件名区分）
  - `nc.*` = 对应状态去掉剔除（`nc_*.rs`）
- 用途：深度预填/遮挡体（`.mat` 里仅 showroom 底板用 `dry.void.zfill`，2 个）；`dry.none`（0 pass，`dry_void/dry.none.rfx:13` 起）作为"不渲染"占位（`bus.none` 别名，2 个材质）。

### 2.5 `ui` 与 `yuv2rgb`

**`ui`（5 个 `.rfx`，无自有程序）**
- 全部复用 `dry_vcol_tex` 的基础程序（arb/arb1/arb2/nv1x/nv2x/nv3x/nv4x/r2xx/sm2x/sm3x），状态统一为 `dry/nc_nz_*.rs`（无剔除、无深度），只换混合：
  `ui.over`（默认，别名解析目标）、`ui.add`、`ui.mult`、`ui.mult2`、`ui.sub`。证据：`base/effect/generic/ui/ui.over.rfx:5-6`（class/flags）、`:18-21`（arb pass）、`:50-53`（arb2 pass）。
- 公式 = `dry_vcol_tex` 无雾：`color = T × V`，α = `T.a·V.a`，再按混合模式写入屏幕。
- 别名 `ui` 指向 `ui.over`（`base/effect/generic/effect_alias.txt:1`），故 272 个 UI/字体材质实际全是 over 混合。

**`yuv2rgb`（1 个 `.rfx`）**
- 三张平面：`y_plane = material.texture[0]`、`u_plane = material.texture[1]`、`v_plane = material.texture[2]`（`base/effect/generic/yuv2rgb/yuv2rgb.ts:1-3`）。
- 片元（`yuv2rgb/arb2.fp:20-38`，BT.601 定点系数）：

```glsl
y = 1.1640625 * (Y - 0.0625);
u = U - 0.5;
v = V - 0.5;
rgb = vec3( y + 1.5957031*v,
            y - 0.3918457*u - 0.81298828*v,
            y + 2.0175781*u );
a   = opacity;                     // c[0].x（常量，来自 material/效果参数；❓ 具体来源）
```

- 无顶点色、无雾、无光照；α 为常量 `opacity`。用途为视频播放（❓ 数据侧只有效果定义，无 `.mat` 引用；标题/过场视频场景由引擎直接指定）。
- 只实现 arb2/nv3x/nv4x/sm2x/sm3x 五条 path（见 §4.3）。

---

## 3. 变体后缀语义（通用族）

### 3.1 `.rs` 原语与状态文件命名

`base/effect/generic/dry/*.rs` 的文件名是 5 段式：`{剔除}_{深度}_{α测试}_{贴花/偏移}_{混合}.rs`。字段语义（实测，逐文件解析 100 个 `.rs`）：

| 段 | 取值 | 含义 | 证据 |
|---|---|---|---|
| 剔除 | `xx` / `nc` | `cull{face:back}` / 无 cull 块（双面） | `dry/xx_xx_x_xxxxx_none.rs:7-10`、`dry/nc_xx_x_xxxxx_none.rs:1-5` |
| 深度 | `xx` / `nz` / `zf` / `zg` / `zeq` | `less+write:true` / 无 depth 块 / `always+write:true` / `greater+write:false` / `equal+write:false` | `xx_xx_x_xxxxx_none.rs:1-5`、`xx_nz_x_xxxxx_none.rs:1-4`、`xx_zf_x_xxxxx_none.rs:1-5`、`xx_zg_x_xxxxx_over.rs:1-6`、`dry_tex/zeq_over.rs:1-5` |
| α 测试 | `a` / `x` | `alpha{func:gequal, ref:0.05}` / 无 | `xx_xx_a_decal_over.rs:19-23` |
| 贴花 | `decal` / `offset` / `xxxxx` | `write:false + offset:true` / `offset:true`（仍写深度）/ 无 | `xx_xx_x_decal_none.rs:1-6`、`nc_xx_a_offset_none_cf.rs:1-6` |
| 混合 | `none/add/mult/mult2/over/sub/tintadd` | 见 §3.2 | 对应 `.rs` 的 `blend{}` 块 |

> 状态文件语义解读：`nz` 的"无 depth 块"推断为**深度测试/写入关闭**（用于 UI/全屏叠加；同族其它状态都显式写 depth，且 `.noz` 材质均为屏幕空间/覆盖用途，❓ 结论为强推断）。`offset` = 多边形深度偏移（`offset : true`）。

### 3.2 混合方程（`blend{src,dst}`，Cs=源色，As=源 α，Cd=目标色）

| 后缀 | `.rs` 中 `src` / `dst` | 结果（RGB） | 证据 |
|---|---|---|---|
| `none` | —（不混合） | `Cs` | `xx_xx_x_xxxxx_none.rs` |
| `add` | `src_alpha` / `one` | `Cs·As + Cd`（加色） | `xx_xx_x_xxxxx_add.rs:12-16` |
| `mult` | `dst_color` / `zero` | `Cs·Cd`（乘） | `xx_xx_x_xxxxx_mult.rs:12-16` |
| `mult2` | `dst_color` / `src_color` | `2·Cs·Cd`（过亮乘） | `xx_xx_x_xxxxx_mult2.rs:12-16` |
| `over` | `src_alpha` / `one_minus_src_alpha` | `Cs·As + Cd·(1-As)`（标准 α 混合） | `xx_xx_x_xxxxx_over.rs:12-16` |
| `sub` | `zero` / `one_minus_src_color` | `Cd·(1-Cs)`（减色/压暗） | `xx_xx_x_xxxxx_sub.rs:12-16` |
| `tintadd` | `src_alpha` / `const_color` | `Cs·As + Cd·K`（K = 混合常量色） | `xx_xx_x_xxxxx_tintadd.rs:12-16` |

- `tintadd` 的 `K` 在通用族里没有材质设置 tint（通用族 `.mat` 只有 `texture`/`queue_bias`/`aux`），通用族也**没有材质引用 tintadd 效果**；K 的来源 ❓（bus 族的同名后缀材质带 `tint` 字段，可作对照：`base/effect/bus/rs/x_xxxxx_tintadd.rs`）。
- `.rs` 只写一组 `src/dst`，按 GL `glBlendFunc` 语义应同时作用于 RGB 与 α（❓ 数据侧未分开写 alpha 因子）。
- α 测试固定为 `gequal 0.05`（`alpha{func:gequal; ref:0.05}`），即最终 α < 0.05 的像素被丢弃；`dry` 族只有 `dry.sign` 与 `dry.tex.mask.zfill` 使用（见 §3.4）。

### 3.3 状态修饰 × 程序变体的完整对照

| 后缀 | 状态文件（`dry/` 或族内） | 深度/剔除/偏移 | 混合 | 程序是否变化 |
|---|---|---|---|---|
| （无） | `xx_xx_x_xxxxx_none.rs` | less/write、cull back | — | 基准 |
| `.fog` | 同上 | 同上 | — | **变**：顶点加 `FOGC`，片元加雾（§2.3） |
| `.nc` | `nc_xx_x_*.rs` | 不剔除 | 同后缀 | 不变（同程序文件） |
| `.noz` | `xx_nz_x_*.rs` | 无 depth 块（❓ 关闭深度） | 同后缀 | 不变 |
| `.zfill` | `xx_zf_x_xxxxx_none.rs` / `nc_zf_*` | always + write | — | 不变 |
| `.zgreater` | `xx_zg_x_xxxxx_over.rs` | greater + 不写深度 | over | 不变（仅 `dry.vcol.over.zgreater`、`dry.vcol.fog.over.zgreater`） |
| `.zeq` | `dry_tex/zeq_{add,mult2,over,sub}.rs` | equal + 不写深度 | 对应混合 | 不变（仅 `dry.tex[.proj0].fog.zeq.*`） |
| `.decal` | `xx_xx_x_decal_*.rs` | 不写深度 + polygon offset | 对应混合 | 不变 |
| `.decal` + α 测试 | `xx_xx_a_decal_over.rs` | 同上 + α 测试 | over | 不变（`dry.sign`） |
| `.mask.zfill` | `nc_xx_a_offset_none_cf.rs` | 不剔除、less+write、offset、α 测试、**颜色写关** | — | 不变（仅 `dry.tex.mask.zfill`） |
| `.tg0` | 同 base | — | 同后缀 | **变**：UV 由对象空间生成 |
| `.tm0` | 同 base | — | 同后缀 | **变**：UV 过 4×4 矩阵 |
| `.proj0` | 同 base | — | 同后缀 | **变**：眼空间投影 UV（仅 `dry_tex`） |

### 3.4 纹理坐标生成（`tg0` / `tm0` / `proj0`）

| 变体 | 公式 | 顶点程序证据 | 固定功能路径的声明 |
|---|---|---|---|
| `tg0` | `uv.xy = (dot(p, c[5]), dot(p, c[6]))`，`uv.zw = (0,1)` | `dry_vcol_tex/arb2_tg0.vp:24-30`、`dry_tex/arb2_tg0.vp:21-27` | `.vgl` 声明 `texgen[0].object_linear.s/t`（`dry_vcol_tex/arb_tg0.vgl:9-10`） |
| `tm0` | `uv' = M₀ · (u, v, 0, 1)`，取 xy；zw=(0,1) | `dry_vcol_tex/arb2_tm0.vp:23-34`、`dry_tex/arb2_tm0.vp:21-30`（矩阵在 `c[5..8]`） | 旧 path 缺程序（§4.3） |
| `proj0` | `R = (x_es,y_es,z_es,1)`；`s = R·c[9]`、`t = R·c[10]`、`q = R·c[12]`；z=0，w=q（采样时硬件除以 q） | `dry_tex/arb2_proj0.vp:21-32`、`arb2_proj0_fog.vp:23-36` | `.vgl` 声明 `texgen[0].eye_linear`（`dry_tex/arb_proj0.vgl:8`） |

- `tg0` 的生成向量由材质 `aux[0]` 提供缩放（旁证：`material/road/asphalt.mat` 的 `bus.dif_spec.weight.tg0.fx` 材质设 `aux[0] : { 5, 5 }`；通用族没有材质用 tg0，故缩放默认值 ❓）。
- `proj0` 是唯一"投影贴图"变体（车灯/聚光投影的地面光斑式用法），且 `proj0` 的片元程序就是普通纹理程序（`dry_tex/arb2.fp:14`）——投影除法由采样器的 4 分量坐标完成。

### 3.5 α 测试、`.a`、`flat` 的边界说明

- 通用族的效果名里**没有** `.a` 后缀；α 测试只由 `.rs` 的 `alpha{}` 块决定，通用族中只有两处用到：`dry.sign`（`xx_xx_a_decal_over.rs`）与 `dry.tex.mask.zfill`（`nc_xx_a_offset_none_cf.rs`）。
- `.a` 与 `flat` 出现在 bus 族名字里（`bus.dif.a.*`、`bus.flat.dif.*`）：`a` = 换用带 α 测试的 `bus/rs/a_*.rs`（不换程序）；`flat` = 换用 `*_flat.vp`（去掉 `NORMAL` 输入、光照退化为常量方向，`base/effect/bus/dif/arb2_flat.vp:3,12-14,74-75`）。通用族没有 flat/a 程序变体。
- `dry.tex.mask.zfill` 是"只写深度 + α 裁剪"的遮罩通道（颜色写 `false false false false`），与 `dry_void` 的区别是它仍跑纹理/α 测试；它没有 `.mat` 引用（备用效果）。

---

## 4. 十个 path 交叉核对

### 4.1 每个 path 的实现角色与雾位置

| path | 顶点侧 | 片元侧 | 雾由谁算 | 与 arb2 数学一致性 |
|---|---|---|---|---|
| `arb` | SCS 顶点语言（`!!SCSvf1.0`，固定功能） | SCS 片元 `ffix{replace/modulate/combine}`（`arb.fgl`） | 固定功能雾 | 一致（`combine` 文本可读） |
| `arb1` | 同上 | 同上，显式 `combine`（`arb1.fgl`） | 固定功能雾 | 一致 |
| `arb2` | ARBvp1.0 文本（`.vp`） | ARBfp1.0 文本（`.fp`） | **片元内 exp2** | 基准 |
| `nv1x` | 固定功能顶点（`.vgl`） | NV 寄存器组合器 `!!RC1.0`（`.nvrc`） | 固定功能雾 | 一致（作者注释可读） |
| `nv2x` | ARBvp1.0（`.vp`） | `.nvrc` | 固定功能雾 | 一致 |
| `nv3x` | ARBvp1.0（`-DPATH_NV3X`） | NV fp30（`.nvfp`） | **片元内 exp2** | 一致 |
| `nv4x` | NV vp40（`OPTION NV_vertex_program3`） | fp40（ARB 语法 + `NV_fragment_program2`） | **片元内 exp2** | 一致 |
| `r2xx` | ARBvp1.0（`.vp`） | ATI 片元汇编 `!!ATIfs1.0`（`.atifs`） | 固定功能雾（fog 版 `.atifs` 与非 fog 版逐字相同） | 一致 |
| `sm2x` | `.vso`（`SHDO` + D3D9 `vs_2_0` 字节码，二进制） | `.pso`（`ps_2_0`，二进制） | 假定片元内（与 nv3x/arb2 同源 Cg 编译） | 未逐指令验证 ❓ |
| `sm3x` | `.vso`（`vs_3_0`） | `.pso`（`ps_3_0`） | 同上 | 未逐指令验证 ❓ |

### 4.2 一致性证据对照（同一语义在不同 path 的写法）

| 语义 | arb（固定功能） | arb1 | arb2 | nv1x/nv2x（组合器） | nv3x | nv4x | r2xx |
|---|---|---|---|---|---|---|---|
| `dry_tex` | `ffix{replace{}}`（`dry_tex/arb.fgl:7-9`） | `combine{result=tex[0]}`（`arb1.fgl:7-16`） | `TEX result.color,...`（`arb2.fp:14`） | `out.rgb=tex0.rgb`（`nv1x.nvrc:7-8`） | `TEX o[COLH]`（`nv3x.nvfp:13`） | `TEX oCol`（`nv4x.fp:18`） | `SampleMap r0,t0.str`（`r2xx.atifs:7-10`） |
| `dry_vcol` | `ffix{}`（`dry_vcol/arb.fgl:5-6`） | 同左 | `MOV result.color, texcoord[3]`（`arb2.fp:12`） | `out.rgb=col0.rgb`（`nv1x.nvrc:5-6`） | `MOV o[COLH],f[TEX3]`（`nv3x.nvfp:11`） | `MOV oCol,texcoord[3]`（`nv4x.fp:16`） | `MOV r0.rgb,r3; MOV r0.a,color0.a`（`r2xx.atifs:5-10`） |
| `dry_vcol_tex` | `modulate{}`（`dry_vcol_tex/arb.fgl:7-9`） | `combine{result=tex[0]*col[0]}`（`arb1.fgl:7-16`） | `TEX`+`MUL`（`arb2.fp:16-17`） | `col0 *= tex0`（`nv1x.nvrc:7-24`） | `TEX`+`MULH`（`nv3x.nvfp:14-15`） | `TEX`+`MULH`（`nv4x.fp:20-21`） | `SampleMap`+`MUL`（`r2xx.atifs:8-15`） |
| fog | 硬件 | 硬件 | `EX2_SAT`（`arb2_fog.fp:22-30`） | 硬件 | `EX2H_SAT`（`nv3x_fog.nvfp:17-25`） | `EX2H_SAT`（`nv4x_fog.fp:26-34`） | 硬件（`.atifs` 无雾代码） |

### 4.3 path 变体齐全性（实测引用可达性）

| 情况 | 缺失引用 | 影响 |
|---|---|---|
| `tm0` 变体的旧 path | `/effect/generic/dry_tex/{arb,arb1,nv1x}_tm0.vgl`、`dry_vcol_tex/{arb,arb1,nv1x}_tm0.vgl`（共 6 个文件不存在，但被 `dry.tex.tm0.rfx:20,36,68`、`dry.vcol.tex.tm0.rfx` 引用） | `tm0` 只在 arb2/nv2x/nv3x/nv4x/r2xx/sm2x/sm3x 可用；旧硬件的 tile 纹理 UV 走默认 TEXCOORD0（❓ 引擎可能跳过该 technique） |
| `yuv2rgb` | `/effect/generic/yuv2rgb/{arb,arb1,nv1x,nv2x,r2xx}.*` 共 10 个文件不存在（`yuv2rgb.rfx:19-20` 等） | 只实现 arb2/nv3x/nv4x/sm2x/sm3x 五条 path |
| 通用族（其余） | — | 通用族共 302 个唯一被引用 setup 文件，286 个存在、16 个缺失；缺失全部集中在上表两行（实测文件存在性扫描） |

### 4.4 SM2/SM3 二进制核对（中性说明）

- 容器：`.vso/.pso` 前 4 字节为 ASCII `SHDO`，后接 4 字节版本/偏移；内嵌 D3D9 版本 token 分别 `0xFFFE0200`/`0xFFFF0200`（SM2，`dry_tex/sm2x.vso`、`sm2x.pso`）与 `0xFFFE0300`/`0xFFFF0300`（SM3，`sm3x.vso`、`sm3x.pso`）。
- 未逐指令解析；但常量表校验显示 fog 变体的 `.pso` 含字节 `00 A0 B8 3F`（= float `1.4423828`）与字符串 `fog`，`dry_vcol` 的 fog `.pso` 含 `3B AA B8 3F`（= `1.442695`），与文本路径的雾常量一致（❓ 公式一致性由同源 Cg 编译与常量吻合推断）。

---

## 5. 世界建筑 / 招牌 / 光晕：它们其实用 `bus.*`

**分界线**：`dry*` 是"无光照通用材质"；世界上的**建筑、地形、路面等不透明大几何用 `bus.*` 动态光照族**（sun + truck 两盏灯在顶点程序里算）。两者不能混为一谈。实测旁证：`material/terrain` 34 个材质中 32 个用 `bus.dif_spec.weight.tg0.fx`（其余 2 个 `bus.water.fx`），`material/road` 49 个材质中 24 个 `bus.dif_spec.weight.fx`、10 个 `bus.dif_spec.weight.tg0.fx`、7 个 `bus.dif_spec.fx`，没有一个是 `dry.*`；`dry.*` 的 24 个直接引用全部落在贴花/UI/编辑器材质上（§1.3）。

### 5.1 建筑效果定位

| 效果 | `.rfx` | render.class / flags | 程序目录 | 纹理槽 | `.mat` 引用 |
|---|---|---|---|---|---:|
| `bus.building.day` | `base/effect/bus/dif_spec/bus.building.day.rfx:1,5-6` | `bus_single_textured` / `0x18000000` | `bus/dif_spec/*` | `ts/single_textured.ts` | 27 |
| `bus.building.add.env.day` | `base/effect/bus/dif_spec_add_env/bus.building.add.env.day.rfx:1,5-6` | `bus_double_textured_env` / `0x40000000` | `bus/dif_spec_add_env/*` | `ts/double_textured_env.ts` | 228 |
| `bus.building.night` | `base/effect/bus/dif_lum/bus.building.night.rfx:1,5-6` | `bus_single_textured` / `0x20000000` | `bus/dif_lum/*` | `ts/single_textured.ts` | 0 |
| `bus.building.add.env.night` | `base/effect/bus/dif_lum/bus.building.add.env.night.rfx:1,5-6` | `bus_single_textured` / `0x80000000` | `bus/dif_lum/*` | `ts/single_textured.ts` | 24 |

- 材质来源：`automat/**/**.mat` 的 `texture[0]` 指向 `/model/building/...tobj`（实测抽样，例 `base/automat/00/277f6e.mat`、`base/automat/03/51a03a.mat`），即建筑模型的自动生成材质实例。
- night 与 add.env.night 的 `.rfx` 除名字/flags 外完全相同（同 shader、同 state、同 ts；`bus.building.night.rfx` 与 `bus.building.add.env.night.rfx` 逐行 diff 仅 2 处），说明夜间两份效果的差异由 flags 交给引擎处理，而不在 pass 结构里（❓ flags 高位的确切作用未证实）。
- 招牌/光晕走通用族（见 §1.3 别名）：`bus.sign` → `dry.sign`（α 测试 + decal + over + 雾），`bus.flare` → `dry.vcol.tex.fog.add`（加色光晕 + 雾）。`bus.none` → `dry.none`（不渲染）。
- `bus.building.add.env.day` 的 `arb1` path 是**2 pass**（`bus.building.add.env.day.rfx:30-45`：`arb1_1` 主色 + `arb1_2` 环境加色，第二 pass 状态 `x_xxxxx_none_2_add.rs`、纹理槽 `double_textured_env.ts`），而 arb2/nv2x/nv3x/nv4x/r2xx/sm2x/sm3x 都是**单 pass**（`:57-61` 等）——现代路径只需实现单 pass 语义（与 `03-bus-shading.md` 的结论一致）。

### 5.2 建筑着色公式（与 `dry*` 的关键差异：有动态光照）

顶点阶段（`base/effect/bus/dif_spec/arb2.vp:12-28`）：输入多了 `NORMAL`，常量多了 `sun.es_direction/ambient/diffuse/specular`（c[9..12]）与 `truck.es_position/es_direction/spot_exponent/attenuation/ambient/diffuse/specular`（c[13..19]，即 `defaults.sii:12-13` 的 `scene_light`/`truck_light` 参数包）；输出 `diffuse`（TEXCOORD1）= `COLOR0 × 光照和`、`specular`（TEXCOORD2）、`fog_coord`。

片元阶段（`bus/dif_spec/arb2.fp:24-34` + `nv1x.nvrc:13-39` 注释）：

```
D = COLOR0.rgb × ( sunAmb + sunDif·max(N·L,0) + truckTerm )     # 顶点程序
S = sunSpec·(N·H)^shininess + truckSpec…                        # 顶点程序
color.rgb = 2·T.rgb·D + T.a·S                                   # 2× 过亮系数
color.a   = COLOR0.a × T.a
fog: mix(fog_color, color, exp2(-1.4423828·(density·(-z_es))²))  # 与 dry* 同一公式
```

- `bus.dif_lum`（夜间建筑）：`color.rgb = mix(2·T·D + S, T.rgb, T.a)`——贴图 α 作"自发光/亮窗"掩码（`bus/dif_lum/arb2.fp:25-36`；组合器注释 `bus/dif_lum/nv1x.nvrc:18-21`：`luminous = lerp(sum, base_texel.rgb, base_texel.a)`）。
- `bus.dif_spec_add_env`（白天反射建筑）：在 `2·T·D + T.a·S` 上再加
  `fresnel · (T.a · environment · cube(reflDir))`，`fresnel = saturate((1-N·R)·fresnel.x + fresnel.z)`（`bus/dif_spec_add_env/arb2.fp:33-57`；组合器注释 `nv1x.nvrc:13-47`）。
- 也就是说：**建筑/地形/车辆有真实动态光照；`dry*` 只有烘焙顶点色**。Godot 里如果对 `dry*` 材质启用 PBR/环境光，就会得到"双倍光照"；反过来对建筑用 unshaded 则丢失昼夜变化。

---

## 6. 移植到 Godot 的直接含义（8 条）

1. **`dry*` = unshaded**：`ShaderMaterial` 里 `render_mode unshaded`，`ALBEDO = texture × COLOR.rgb`（`dry_tex` 去掉 COLOR，`dry_vcol` 去掉 texture），`COLOR` 打开 `vertex_color_use_as_albedo`（或自定义 `varying` 读 COLOR）。禁止再加环境光/方向光。
2. **α 与混合**：`dry_vcol_tex` 的 α = `COLOR.a × tex.a`；over/add/mult/mult2/sub 分别对应 Godot 的 `BLEND_MODE_MIX/ADD/MUL` 等，`sub`（`dst·(1-src)`）与 `mult2`（`2·src·dst`）没有内置等价，需自定义 shader 输出或改用 `blend_mode` + 预乘技巧（❓ 具体实现留待渲染层试验）。
3. **贴花**：`decal` = 深度写关 + polygon offset；Godot 对应 `depth_draw_never` + `render_priority` 排序（原数据还有材质参数 `queue_bias`，18 个材质使用，例 `material/decal/lamp1.mat` 的 `queue_bias : 5`，可作为排序参考）。
4. **α 测试**：`gequal 0.05` → `ALPHA_SCISSOR_THRESHOLD = 0.05`（并关闭 alpha 抗锯齿以保持硬边）；`dry.sign` 必须保留，否则招牌文字会糊。
5. **雾**：建议在 unshaded 片元程序里复刻 `mix(fog_color, color, exp2(-1.4423828*(density*(-z_es))²))`；`fog_color/density` 每张地图/天气来自 `sky_data.def` 对应条目（Godot 环境雾可以近似，但 `EXP2` 密度语义需换算，否则远景雾感不一致）。
6. **UI/地图**：`ui` 效果 = 无深度、无剔除的 `tex×COLOR` + over 混合，直接用 `CanvasItem` shader；`ui.mult2`/`ui.sub` 等需要自定义混合（272 个材质只用 `over`）。
7. **建筑/建筑夜景要分开**：世界建筑用 `bus.building.*` 的动态光照（sun+truck、2× 过亮、贴图 α 自发光做夜景窗户），不能用 unshaded；`bus.building.add.env.day` 的现代路径是单 pass（旧 arb1 是 2 pass，可忽略）。
8. **`dry.none`/`dry.void`**：`dry.none` = 完全不画（0 pass）；`dry.void` 系列 = 只写深度（深度预填/遮挡），Godot 对应 `depth_draw_always` + 颜色遮罩全关（`ShaderMaterial` 中 `ALPHA = 0` 并配合 depth prepass 或直接 `ColorRect` 深度方案，❓ 视渲染管线）。

---

## 7. 未解问题（❓）

1. `fog_color` 的 rgb 是否由引擎做 /255 归一化：`sky_data.def` 存 0–255 整数，着色器按 0–1 使用（数据侧无显式转换代码）。
2. `nz`（无 depth 块）究竟是"深度关闭"还是"沿用外部默认状态"：由用途与命名推断为关闭，但状态系统本身没有显式 "disable" 字段。
3. `tintadd` 的 `const_color` 来源：通用族没有材质设置 tint，通用族也无材质引用 tintadd；bus 族对应材质带 `tint` 字段，可作交叉线索。
4. `flags` 高位的真正语义（尤其 `dry.vcol.mult2` = `0x10001` 这类不合成规律的值）；`mask.zfill` 与 `dry.tex` flags 相同说明 flags 与状态无强绑定。
5. `ui`/`yuv2rgb` 的调用方：数据里没有 `.mat` 或场景引用 `yuv2rgb`（`opacity` 常量来源亦无数据侧定义），应属引擎视频播放路径。
6. `tm0` 旧 path 缺失程序是"从未实现"还是"打包遗漏"；引擎选中缺失 path 时的回退行为未知。
7. SM2/SM3 二进制的逐指令公式（本次仅以容器头 + 内嵌常量 + 同源 Cg 推断一致）。
8. 建筑 `flags` 高位（`0x18000000` 白天 / `0x20000000` 夜间 / `0x40000000` 白天反射 / `0x80000000` 夜间反射）的选择逻辑；night 与 add.env.night 程序完全相同，差异只能由引擎按 flags 处理。

---

## 8. 证据索引（关键文件）

| 内容 | 文件 |
|---|---|
| 通用族效果定义总表 | `base/effect/generic/{dry_tex,dry_vcol,dry_vcol_tex,dry_void}/*.rfx` |
| 基准顶点/片元程序（纹理×顶点色+雾） | `base/effect/generic/dry_vcol_tex/arb2.vp`、`arb2.fp`、`arb2_fog.vp`、`arb2_fog.fp` |
| 语义主证据（文本源码/组合器注释） | `base/effect/generic/*/arb.fgl`、`arb1.fgl`、`nv1x.nvrc`、`nv1x_fog.nvrc`、`r2xx.atifs` |
| 状态原语 | `base/effect/generic/dry/*.rs`、`dry_tex/zeq_*.rs`、`dry_void/*.rs` |
| 纹理槽 | `base/effect/generic/dry/{textured,untextured}.ts`、`yuv2rgb/yuv2rgb.ts` |
| UI 效果 | `base/effect/generic/ui/ui.{add,mult,mult2,over,sub}.rfx` |
| YUV→RGB | `base/effect/generic/yuv2rgb/{yuv2rgb.rfx,arb2.vp,arb2.fp,nv4x.fp,nv3x.nvfp}` |
| 别名解析 | `base/effect/generic/effect_alias.txt`、`base/effect/bus/effect_alias.txt` |
| 雾颜色/密度 | `base/def/sky_data.def:7-22`、`base/effect/bus/defaults.sii:32` |
| 世界建筑效果 | `base/effect/bus/dif_spec/bus.building.day.rfx`、`dif_spec_add_env/bus.building.add.env.day.rfx`、`dif_lum/bus.building.{night,add.env.night}.rfx` |
| 建筑着色程序 | `base/effect/bus/dif_spec/arb2.{vp,fp}`、`dif_lum/arb2.fp`、`dif_spec_add_env/arb2.{vp,fp}`、`*/nv1x.nvrc`、`*/arb1.fgl` |
| 建筑纹理槽/状态 | `base/effect/bus/ts/{single_textured,double_textured_env}.ts`、`base/effect/bus/rs/x_xxxxx_none.rs` |
