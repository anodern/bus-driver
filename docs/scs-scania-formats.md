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

Scania 的 `automat/**/*.mat` 是文本 SII，而不是 Bus Driver 的二进制 `.mat`。例如：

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

`lods[]`、`collision`、内饰/雨刷动画目前只是解析出来，加载器先渲染主模型。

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
| 材质测试 | 218 checks / 0 failed（12 路径解析、tobj 纹理、DDS 解码、分类） |
| 全档案 census | 2,332 个 `/automat/*.mat`，0 解析失败，80 个效果名 |

## 已知缺口

- **涂装未应用**：车身显示为白色，因为还没把 `paint_job/color1.sii` 的 `base_color`
  混进材质。
- **LOD / 碰撞 / 内饰动画**：`lods[]`、`truck.pmc` 碰撞体、室内模型与 `.pma` 动画尚未接入；
  雨刷网格能解析，但 `bindStride > 0` 的蒙皮路径只验证过解析，未做视觉验证。
- **非车辆 eu2 家族**：地形混合、`unlit.*`、`sky`、`building.*` 等仍走默认回退，需世界级
  视觉验证后再映射。
