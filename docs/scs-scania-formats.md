# Scania Truck Driving Simulator (2012) 资产格式与加载

本文记录 Scania TDS（Prism3D / SCS 引擎，2012）数据包与 Bus Driver (2007) 数据在格式上的
差异，以及项目里读取、挂载并渲染其中一辆卡车的实现。容器层（HashFS v1）见
[`scs-hashfs.md`](scs-hashfs.md)。

## 状态

| 项 | 状态 |
|---|---|
| HashFS v1 容器（`base.scs` / `def.scs` / `media.scs`） | ✅ 已支持，逐字节对齐官方 `scs_extractor` |
| PMG 0x11 / 0x12 | ✅ 版本感知解析（0x12 = Scania/新 SCS） |
| PMD v4 | ✅ 解析（修复材质路径两处 bug） |
| 文本 `.mat`（`eut2.*`） | ✅ 既有 `MatFile` 解析；`eut2.*` 家族映射新增于 `MaterialSpec.ClassifyEut2` |
| 二进制 `.tobj` | ✅ 既有 `TobjFile` 已覆盖该版本（2D + cube） |
| `.dds`（DXT5 / DXT1 cube） | ✅ 既有 `DdsFile` / `DdsTextureFactory` |
| Scania 卡车渲染 | ✅ `vehicle/truck/scania_rcab_2009/truck.pmd`（51 网格 / 12 组 / 108 locator） |
| 涂装（`paint_job`） | ✅ `PaintJobFile` + `MaterialGlobals.PaintColor` → `pbr_surface_env` 的 `use_paint` |
| 碰撞体（`.pmc`） | ✅ `PmcFile` → `StaticBody3D` + 5 个 `BoxShape3D`（层 Terrain） |
| 动画（`.pma` + 骨骼表） | ✅ 雨刷（5 骨骼）/ 内饰（32 骨骼）`PmaAnimationPlayer` 循环播放 |

## 挂载：`def.scs` 是独立容器

Scania 安装目录同时存在 `base.scs`（模型/材质/地图）与 `def.scs`（车辆、任务等定义）。
`GameDataMount` 的基础层顺序为：

1. `base/` 目录（若存在）
2. **同目录的 `def.scs`**（新增）
3. `base.scs`
4. `config/` 最低优先级覆盖层

因此 `def/vehicle/truck/scania.r/*.sii` 与 `base.scs` 里的 `vehicle/truck/...` 可以同时解析，
不需要先解包。Scania 没有 Bus Driver 的 `def/world/prefab.def`，所以 `GamePaths.ValidateBase`
会报 “Missing prefab.def”；这是 Bus Driver 专用校验，对 Scania 数据无影响。

```powershell
dotnet run --project tools/BusDriver.Smoke -- --base-info "I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator"
```

## PMG：`0x12` 与 Bus Driver `0x11` 的差异

头部两版本一致（116 字节）：

| 偏移 | 内容 |
|---|---|
| `0x00` | 4 B magic：低字节为版本号（`0x11` / `0x12`），后 3 字节 `67 6d 50` |
| `0x04` | `u32 meshCount`, `u32 groupCount`, `u32 boneCount`, `u32 locatorCount` |
| `0x14` | `BoundInfo`：10 个 `f32`（中心、对角线、两个坐标框角） |
| `0x3C` | 14 个 `i32` 偏移/长度（bone / group / locator / mesh / locatorName / animBinds / vertex / uv / triangle） |

网格记录：`0x11` 为 **96 字节**，`0x12` 为 **104 字节**。`src/core/fs/PmgFile.cs` 按版本读取：

| 字段 | 0x11 偏移 | 0x12 偏移 |
|---|---|---|
| `triangleCount` | +0 | +0 |
| `vertsCount` | +4 | +4 |
| `unknownInt0`（观测恒 `0xFFFFFFF0`） | — | +8 |
| `unknownInt1`（观测恒 `1`） | — | +12 |
| `bindStride`（骨架槽位跨度） | +8 | +16 |
| `material`（材质槽位） | +12 | +20 |
| `BoundInfo`（10 个 `f32`） | +16 | +24 |
| 10 个偏移（position/normal/uv/color/color2/tangent/triangle/bind/bindBones/bindBonesWeight） | +56 | +64 |

`0x12` 的 `material` 字段位于 **+20**，取值与 PMD 的 `materialCount` 对应（`truck.pmg` 为
0..11，共 12 个槽位）。静态网格 `bind*` 偏移为 `-1`；带骨骼的网格（wiper 等）`bindStride > 0`。
`--scania-truck-probe` 同时校验 `lod_02`（45 网格）、`wipers`（1 网格 / 5 骨骼）、
`interior/model`（31 网格 / 25 材质）、AI 车 `bmw5`（7 网格），全部按 0x12 解析通过。

## PMD v4

Scania `truck.pmd` 与 Bus Driver 的 `avenue.pmd` 都是 v4，头部布局相同（材质数、look 数、
网格数、变体数、属性数 + 7 个偏移）。修复的两处：

- 材质路径表按 `\0` 切分（原实现误按字面 `\0` 两个字符切分，导致路径粘连）；
- `GetMatPath(look, mat)` 的索引应为 `look * materialCount + mat`（原实现错用 `lookCount`）。

Scania 的材质路径是绝对路径 `/automat/<xx>/<sha1>.mat`，加载器会经 VFS 读取。

## `.mat`：text SII + `eut2.*` 家族

Scania 的 `automat/**/*.mat` 与 Bus Driver 的 `base/automat/**/*.mat` **都是文本 SII**——
本文早期版本把后者写成“二进制”，那是错的：`base/automat/00/0c8a57.mat` 的第一行就是
`material : "bus.none_spec.add.env.tintadd.fx" {`，同样由 `MatFile` + `DefReader` 解析。
两个游戏的差别只在效果名词表（Bus Driver 用 `bus.*`/旧式名字，Scania 用 `eut2.*`），
不是容器格式。例如：

```text
material : "eut2.dif.spec"
{
	texture[0] : "/vehicle/truck/scania_rcab_2009/color.tobj"
	texture_name[0] : "texture_base"
	diffuse : { 1 , 1 , 1 }
	specular : { 1 , 1 , 1 }
	shininess : 12
}
```

`MatFile` + `DefReader` 直接解析。渲染家族映射加在 `MaterialSpec.ClassifyEut2`（仅对
`eut2.` 前缀生效，Bus Driver 的旧效果名不受影响）：

| 效果名 | 家族 | 备注 |
|---|---|---|
| `eut2.glass` | Glass | `Blend=Over`，走 `glass_tint` + 环境反射 |
| `eut2.dif.spec[*]` | Surface | 反照率 + 高光；`.add.env` → SurfaceEnv（`.paint` / `.nofresnel` 亦然） |
| `eut2.dif` | SurfaceDiffuse | 纯漫反射 |
| `eut2.dif.lum[*]` | Emissive | 亮度遮罩 |
| `eut2.dif.spec.decal.over` | DecalOver | 贴花 |
| `eut2.shadowonly` / `eut2.fakeshadow` | Unknown | 无纹理，阴影通道，按设计不渲染 |

未映射的非车辆家族（地形 weight/mult 混合、`unlit.*`、`sign`、`sky`、`building.*`、
`grass`/`leaves` 等）回退到转换器的“带贴图漫反射”默认路径；它们不影响卡车加载。

## `.tobj` 与 `.dds`

Scania 的 `.tobj` 使用既有二进制布局（magic `0x70B10A01`，`type` @24：2=2D、5=cube，
filter/address 字段，偏移 40 的记录长度、偏移 48 的 ASCII `.dds` 路径）。实测：

- `color.tobj` 89 B → `/vehicle/truck/scania_rcab_2009/color.dds`（2048² DXT5，12 mips，5,592,432 B）；
- `material/link_thumbnail/facebook_scania.tobj` 92 B → 512×256 DXT5，1 mip；
- 玻璃链：`vehicle/truck/share/glass_ex.tobj`（64² DXT5，7 mips，5,616 B）+
  `/material/environment/vehicle_reflection.tobj`（298 B cube，6 × 256² DXT1）。

`DdsFile` 支持 DXT5（`0x35545844`）与 cube 的 DXT1 六面解码；`DdsTextureFactory` 负责上传到
Godot（cube 走 `CreateCubemap`）。

## 卡车定义链（`def.scs`）

```text
def/vehicle/truck/scania.r/data.sii          # accessory_truck_data : vehicle.scania.r
def/vehicle/truck/scania.r/cabin/topline.sii # model = /vehicle/truck/scania_rcab_2009/truck.pmd
                                             # lods[] = lod_02 / lod_03, collision = truck.pmc
                                             # wiper_model / wiper_anim
def/vehicle/truck/scania.r/chassis/4x2_top.sii
def/vehicle/truck/scania.r/interior/standard.sii  # interior/model.pmd + anim.pmd + .pma 动画
```

`lods[]`、`collision`、内饰/雨刷动画现在都由 `scenes/dev/ScaniaTruckTest.tscn` 实际加载
（见下三节）。

## 涂装（`paint_job`）

车漆颜色来自 `paint_job` 配件单元，而不是 PMD/PMG：

```text
def/vehicle/truck/scania.r/paint_job/color1.sii
accessory_paint_job_data : color1.scania.r.paint_job
{
    base_color: (0.3659, 0.3463, 0.3053)
    stock: true
}
```

- `src/core/fs/PaintJobFile.cs`：`TryLoad(path)` 用 `DefReader` 读 `base_color` / `stock`；
  `TryParseVector` 解析 `(r, g, b)`（括号、逗号、InvariantCulture）。
- 涂装单元不会自己带模型，渲染层只需把颜色交给“可涂装”材质：`MaterialSpec.Paint`
  （效果名含 `paint` token，`truck.pmd` 第 2 个材质 `eut2.dif.spec.add.env.paint` 即为车身）。
- `MaterialConverter` 的 SurfaceEnv 分支现在把 `use_paint = true` 与 `paint_color` 传给
  `shaders/materials/pbr_surface_env.gdshader`；颜色优先取材质自身 `tint`，否则取
  `MaterialGlobals.PaintColor`（车辆加载器在构建前设置、`_ExitTree` 复位为白）。
  着色器按纹理 alpha 做 `mix(tex.rgb, tex.rgb * paint_color, use_paint ? tex.a : 0)`，
  所以遮罩外的保险杠/格栅保持原色。
- 调试覆盖：`BUSDRIVER_SCANIA_PAINT="0.55,0.045,0.035"` 可强制车身颜色，用来证明
  涂装 uniform 生效（红色截图见验证节）。

## 碰撞体（`.pmc`）

`cabin/topline.sii` 的 `collision: /vehicle/truck/scania_rcab_2009/truck.pmc` 是碰撞盒集合：

- 头部 40 B：`version`、look 数、variant 数、材质数、piece 数、5 个偏移；默认 look/variant
  的 locator 列表在 `variantOffset` 首个 u32。
- box 记录 64 B：`int type(=1), int dataSize, uint alias, float weight, u64 nameToken,
  Vec3 center, Vec4 rotation, Vec3 size`；结束标记 `type<=0 || dataSize<=0 ||
  (type==6 && dataSize==-1)`。
- **rotation 是 `(w, x, y, z)`**（实测静止盒为 `(1,0,0,0)`）；与 `SignSpawner.ToQuaternion`
  一致（`new Quaternion(v.y, v.z, v.w, v.x)`），`BusStopSpawner` 里按 `(x,y,z,w)` 的写法是错的。
- 场景把每个 `PmcBlock` 变成 `BoxShape3D`，挂在 `StaticBody3D`（`CollisionLayer = Terrain=2`，
  `CollisionMask = 0`）下；`truck.pmc` v6 默认组合有 **5 个盒**（尺寸均通过 `IsValid`
  的 0.01..100 m 检查）。
- 调试：`BUSDRIVER_SCANIA_DEBUG_COLLISION=1` 额外画半透明红色盒（`NoDepthTest`，可透过车身
  看到），用于确认盒位置/朝向。

## 动画（`.pma` + 骨骼表）

PMG 的 `boneCount > 0` 表示蒙皮网格；`.pma` 是骨骼帧动画，二者靠骨骼名/索引绑定。
`PmgBoneTable.Load(pmgPath)` 读出骨骼表，`PmgMeshBuilder` 的 `bones` 重载会用同一套骨骼
装配网格（`reused-rig=yes`），`PmaAnimationPlayer.TryAttach(target, pmaPath, loop:true,
logScope, pmgPath, autoPlay:true)` 播放。

| 动画 | 网格 / 骨骼 | 片段 | 观测值 |
|---|---|---|---|
| 雨刷 | `wipers.pmd` + `wipers.pmg`（1 网格 / 5 骨骼） | `wipers.pma` | 12 帧，4 条骨骼轨道，1.9928 s，fps 5.52，循环；608 个蒙皮顶点，最大偏差 5.7e-7 |
| 内饰 | `interior/model.pmd`（静态 31 网格 / 25 材质）+ `interior/anim.pmd`（9 蒙皮网格） | `interior/wheel.pma` 等 | 骨骼表 `interior/anim.pmg` 32 骨骼；wheel 片段 12 帧 / 2 骨骼 / 0.9167 s；7530 个蒙皮顶点，最大偏差 3.6e-7 |

`interior/standard.sii` 里还有大量 `.pma`（转速/车速/油量/灯光/转向灯/雨刷杆等），
加载器目前只接了雨刷与 `wheel.pma` 作为代表；仪表 UI（`dashboard_path`）尚未接入。

### 内饰挂点（`interior` locator）

内饰模型不是卡车空间坐标：`interior/model.pmd` / `interior/anim.pmd` 按驾驶员眼点建模（原点附近
y 为负），直接放在模型原点会让内饰壳从驾驶室左前下方穿出——早期截图里那坨“白色盒子”就是它，
不是碰撞体（碰撞体是 `StaticBody3D` + `CollisionShape3D`，从不渲染）。正确做法是读卡车 PMG 的挂点：

| locator | 卡车空间位置 | 用途 |
|---|---|---|
| `interior` | (-0.673, 2.636, -2.368) | 左舵（LHD）内饰挂点 |
| `interior1` | (0.673, 2.636, -2.368) | 右舵（UK/RHD）内饰挂点 |

两个 locator 的 name token 都只存在 token 里（`nameOffset = -1`），用 `Token.Text` 解码即可。
`ScaniaTruckTestScene` 把静态与动画内饰都挂到 `InteriorRoot`（位置=该 locator，左舵优先），
`BUSDRIVER_SCANIA_INTERIOR_OFFSET="x,y,z"` 可手动覆盖调试。

## 场景与调试开关

`scenes/dev/ScaniaTruckTest.tscn`（脚本 `src/tests/ScaniaTruckTestScene.cs`）：

| 环境变量 | 作用 |
|---|---|
| `BUS_DRIVER_BASE` | Scania 安装目录（同时挂 `base/`、`def.scs`、`base.scs`） |
| `BUSDRIVER_SCANIA_SELFTEST=1` | 无头自检：模型 51 网格、材质 0 缺失、涂装颜色、5 个碰撞盒、雨刷/内饰动画在播；PASS/FAIL + 退出码 |
| `BUSDRIVER_SCANIA_CAPTURE=<png>` | 第 N 帧存图（`BUSDRIVER_SCANIA_CAPTURE_FRAMES`，默认 30） |
| `BUSDRIVER_SCANIA_PAINT="r,g,b"` | 强制涂装颜色（调试） |
| `BUSDRIVER_SCANIA_INTERIOR_OFFSET="x,y,z"` | 强制内饰挂点偏移（调试；默认读 `interior` locator） |
| `BUSDRIVER_SCANIA_CAMERA_DIR="x,y,z"` | 相机方向（默认前方 +X 侧 3/4 视角；`-2.6,0.6,0` 为左侧视角） |
| `BUSDRIVER_SCANIA_DEBUG_COLLISION=1` | 显示碰撞盒半透明覆盖层 |

场景的导出字段（`PmdPath`、`PaintJobPath`、`CollisionPmcPath`、`WiperPmd/Pma`、
`InteriorPmd/AnimPmd/AnimPma`）都可在 Inspector 里换成别的卡车/配件。

## 验证

```powershell
# 只读探针：校验 PMD/PMG 版本、网格、材质槽位
dotnet run --project tools/BusDriver.Smoke -- --scania-truck-probe

# 材质/纹理链：12 材质 × 2 look → automat → tobj → dds，分类断言
dotnet run --project tools/BusDriver.Smoke -- --scania-asset-tests
$env:SCANIA_ASSET_CENSUS='1'; dotnet run --project tools/BusDriver.Smoke -- --scania-asset-tests

# Godot 无头自检（5 帧后断言并退出）
$env:BUS_DRIVER_BASE='I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator'
$env:BUSDRIVER_SCANIA_SELFTEST='1'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless scenes/dev/ScaniaTruckTest.tscn

# 截图（去掉 --headless）
$env:BUSDRIVER_SCANIA_CAPTURE='D:\tmp\scania_truck.png'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . scenes/dev/ScaniaTruckTest.tscn
```

实测（`truck.pmd` / `truck.pmg`）：

| 指标 | 值 |
|---|---|
| PMD | v4, 12 材质, 2 look, 51 网格, 11 变体, 12 组, 24 条材质路径（18 个不同 automat） |
| PMG | v0x12, 51 网格, 12 组, 0 骨骼, 108 locator |
| 几何 | 272,793 三角形 / 95,502 顶点 |
| 场景 | 51 个 `MeshInstance3D`，材质全部命中（0 缺失），0 构建错误 |
| AABB | 3.46 × 3.92 × 6.91 m（中心 y≈2.12） |
| 涂装 | `color1.sii` → `base_color=(0.3659, 0.3463, 0.3053) stock=true`；车身像素由 (245,247,251) 变为 (201,203,207)，红色覆盖截图证明 uniform 生效 |
| 碰撞 | `truck.pmc` v6，5 个非法盒 0 个；覆盖层截图可见盒体积 |
| 雨刷动画 | 5 骨骼 / 4 轨道 / 1.9928 s 循环；帧 20↔60 车窗区域 1156 像素变化，60↔100 1294 像素变化 → 雨刷在动 |
| 内饰动画 | 32 骨骼；`wheel.pma` 0.9167 s 循环，蒙皮顶点残差 3.6e-7 |
| 内饰挂点 | `interior` (-0.673, 2.636, -2.368) / `interior1` (0.673, 2.636, -2.368)；挂到 `InteriorRoot` 后内饰 AABB 落在 x -1.18..1.19、y 1.56..3.67、z -3.30..-1.19（驾驶室内），左视/后视截图无穿出 |
| 材质测试 | 218 checks / 0 failed（12 路径解析、tobj 纹理、DDS 解码、分类） |
| 全档案 census | 2,332 个 `/automat/*.mat`，0 解析失败，80 个效果名 |

## 已知缺口

- **LOD 未切换**：`lod_02` / `lod_03` 能解析（0x12），但场景只渲染主模型，没有按距离切换。
- **涂装变体**：只读 `paint_job/color1.sii` 的 `base_color`；其它 paint job、`stock` 语义与
  贴花层（`decal.over`）尚未按配件组合选择。
- **内饰仪表**：`dashboard_path`、`glass_panes` 与其余 `.pma`（转速/车速/灯光等）未接 UI。
- **非车辆 eu2 家族**：地形混合、`unlit.*`、`sky`、`building.*` 等仍走默认回退，需世界级
  视觉验证后再映射。
