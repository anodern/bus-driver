# ETS2 客车开发场景（M4）

`scenes/dev/Ets2BusTest.tscn` 在 Godot 内验证完整的 **ETS2 + 客车 DLC** 数据链：

```
GameDataMount (HashFS v2, ~100 个 dlc_*.scs)
  → Ets2DefLibrary / Ets2VehicleChainResolver   （def 层：车种 → 配件槽 → 配件 def）
  → Ets2Pmg + Ets2Pmd                            （几何容器：网格/look/variant/材质槽）
  → Ets2MaterialSet + Ets2Automat                （PMD 材质表 → automat → texture 槽）
  → TobjTexture + DdsTextureFactory              （tobj → DDS → Godot 纹理）
  → Ets2BusMeshBuilder / Ets2BusVehicleLoader    （ArrayMesh + StandardMaterial3D + 配件组装）
```

实现分层：`src/core/`（无 Godot，只解析）→ `src/loaders/Ets2BusMeshBuilder.cs`（单模型：
PMG/PMD → Godot 网格与材质）→ `src/loaders/Ets2BusVehicleLoader.cs`（整车：chassis + cabin +
interior + doors + windows + 默认 addon 配件 + wheels）→ `src/tests/Ets2BusTestScene.cs`
（场景、自检、截图）。

## 运行

```powershell
# 1) 先构建 C#（主工程）
dotnet build "Bus Driver.csproj" -v q --nologo

# 2) 无头自检（不需要 ETS2 时输出 SKIP 并 exit 0，CI 保持绿）
$env:BUS_DRIVER_ETS2='D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2'
$env:BUSDRIVER_ETS2_SELFTEST='1'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . --headless --fixed-fps 60 scenes/dev/Ets2BusTest.tscn

# 3) 截图（去掉 --headless；保存视口后退出）
$env:BUSDRIVER_ETS2_SELFTEST=''   # 截图模式不需要自检
$env:BUSDRIVER_ETS2_CAPTURE='D:/tmp/ets2bus.png'
$env:BUSDRIVER_ETS2_CAPTURE_FRAMES='60'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
    --path . --fixed-fps 60 scenes/dev/Ets2BusTest.tscn
```

编辑器内直接运行 `scenes/dev/Ets2BusTest.tscn` 也可以（需要已启用 `GameBootstrap` 自动加载；
若 `GameBootstrap` 已把 ETS2 安装根挂到 `GamePaths.Vfs`，场景会复用，否则自行用
`BUS_DRIVER_ETS2` / `GameDataMount.ResolveEts2InstallRoot()` 挂载）。

## 环境变量

| 变量 | 默认 | 作用 |
|------|------|------|
| `BUS_DRIVER_ETS2` | `GameDataMount.ResolveEts2InstallRoot()` 的探测结果 | ETS2 安装根（也可由 `GameBootstrap`/`BUS_DRIVER_BASE` 预先挂载） |
| `BUSDRIVER_ETS2_VEHICLE` | `def/vehicle/bus_desktop/man_lions_24.sii` | 客车 def；找不到时依次回退 `scania_touring_23.sii`、`volvo_9700_23.sii` |
| `BUSDRIVER_ETS2_SELFTEST` | `0` | `1` = 5 帧后跑断言并打印 `Ets2BusTest PASS/FAIL`，退出码 0/1 |
| `BUSDRIVER_ETS2_CAPTURE` | 空 | 非 headless：第 N 帧保存视口 PNG 后退出 |
| `BUSDRIVER_ETS2_CAPTURE_FRAMES` | `30` | 截图帧号 |
| `BUSDRIVER_ETS2_PAINT` | 取自 `paint_job` 的 `base_color` | `"r,g,b"` 覆盖车漆 |
| `BUSDRIVER_ETS2_CAMERA_DIR` | `"1.5,0.85,-2.6"` | 相机方向（从包围盒中心指向相机） |
| `BUSDRIVER_ETS2_NO_CHASSIS`/`_NO_CABIN`/`_NO_INTERIOR`/`_NO_DOORS`/`_NO_WHEELS`/`_NO_ADDONS`/`_NO_WINDOWS` | `0` | 逐部件关闭（调试） |
| `BUSDRIVER_ETS2_FLIP_V` | `0` | 纹理 V 翻转（仅供 A/B） |
| `BUSDRIVER_ETS2_DEBUG_MATERIALS` | `0` | 每个材质的 automat/effect/texture 槽解析结果打印到 stdout |
| `BUSDRIVER_ETS2_DUMP_TEXTURES` | `0` | 把加载成功的纹理（level 0）存到 `user://ets2textures`（可用 `BUSDRIVER_ETS2_DUMP_TEXTURES_DIR` 改目录）便于目视排查 |

自检失败时打印缺失项（材质/纹理/包围盒/网格数），任何一项失败 → 非 0 退出码。

## 当前加载内容（`man.lions_24` 6x2/4，实测）

| 部件 | 模型 | 网格 | 三角形 | 说明 |
|------|------|------|--------|------|
| chassis | `vehicle/bus/man_lions_24/chassis/chs_139_6x24.pmd` | 0（可见）| 0 | 该 PMG 只有 `eut2.fakeshadow` 阴影代理网格（1 mesh/18 tris），按阴影跳过；车轮定位 locator 来自它 |
| cabin | `.../cabin/cab_139h6.pmd` | 24 | 61,652 | 车身主体 25 个材质槽（1 个阴影槽） |
| interior | `.../interior/model/standard_139h6_int.pmd` | 43 | 87,187 | 44 材质槽；挂到 cabin PMG 的 `interior` locator |
| doors | `.../cabin/doors_139h6.pmd` | 14 | 3,833 | 由 cabin def 的 `vehicle_animation_data { type: entrance_doors }` 解析 |
| windows | `.../cabin/win_open.pmd` | 2 | 146 | cabin def 的 `windows_model`（可开启窗玻璃，cabin 空间，原地位姿） |
| addons | `.../accessory/*/…pmd`（21 个工厂默认件） | 38 | 47,047 | 由 `data.sii` 的 `defaults[]` 经链解析出的 `accessory_addon_data` 槽组成，按 cabin PMG 同名 locator 放置 |
| wheels | `front_1/rear_1` + disc/hub/nuts/cover | 60 | ~30k | 30 个实例（a 组 0/2 两种 offset + b 组），按 `wheel_<letter>_<offset+side>` locator 摆放 |
| **合计** | | **181** | **232,077** | 240 材质槽，145 个有纹理，阴影网格 18 个跳过，缺失材质/纹理 0 |

包围盒 `size=(2.632, 4.234, 13.884)`、`pos=(-1.316, 0.009, -5.611)`（13.9 m 三轴客车）。

## 默认 addon 配件（前脸/尾部闭合）

客车车壳（`cab_*.pmd`）只包含车身，保险杠、格栅、灯具、后视镜、门窗框等是独立的
`accessory_addon_data` 配件。`Ets2BusVehicleLoader.AttachAddons` 在默认模式（`AddonSlots` 为空）
下自动组装所有 **已解析且 cabin PMG 里有同名 locator** 的 addon 槽：

- 定位规则：ETS2 的 addon 模型自身没有 locator、也**不在 def 里写挂点名**；挂点来自宿主
  （cabin）PMG 的 locator，其名字就是配件槽名（如 `f_bumper`、`mirror`、`f_wnd_frame`）。
  PMG locator 的 64 位名字字段是 **base-38 编码**（`Token.GetString`），即使名字没有进入
  字符串块也能解出 `f_bumper` 等槽名（本场景此前误以为这些是哈希，导致前脸悬空）。
- 模型字段是 `exterior_model`（不是 `model`），look/variant 原样传给 mesh builder。
- 实测 21 个默认件：`f_bumper`(7 mesh/6,459 tri)、`r_bumper`(1/2,378)、`f_wnd_frame`(3/2,210)、
  `mirror`(7/3,810)、`r_light`(3/1,062)、`f_intake_bar`(2/696)、`rv_mirror`(2/190)、
  `f_intake_cab`(1/396)、`p_seats`(1/20,403)、`curtains`(1/2,460)、`carpet`(1/260)、
  `codrv_seat`(1/2,519)、`steering_w`(1/586)、badge/logo 等；`intlight_bgr` 因 variant 过滤后
  0 网格（保留警告）。
- `windows_model`（`win_open.pmd`）单独组装，填补可开启侧窗的缺口。
- 关闭开关在 `Ets2BusLoadOptions`（`IncludeAddons`/`AddonSlots`/`IncludeWindows`）；场景脚本暂未暴露
  对应 env（需要 A/B 时可加）。

结果：前脸（保险杠+格栅+MAN 标+大灯+风窗前框）、后部（后保险杠+尾灯+尾标）与侧窗全部闭合，
之前"前脸缺失、悬空小碎片"的观感消失。

## 材质近似（`eut2.*` → `StandardMaterial3D`）

| ETS2 effect | 近似 | 偏差 |
|-------------|------|------|
| `eut2.glass*` | 透明 `StandardMaterial3D`（Alpha、双面、低粗糙度、禁用深度绘制） | 未使用 `texture_reflection` 立方体（环境反射丢失），玻璃颜色/透明度按纹理 alpha 近似 |
| `eut2.dif.spec*` / `eut2.dif.spec.weight*` | 不透明 PBR：`texture_base` → Albedo、`*nmap*` → Normal、`shininess` → Roughness | `texture_reflection`、`texture_nmap_detail`、`env_factor`/`fresnel` 等参数忽略；顶点色作为 albedo 乘子 |
| `eut2.dif.lum*` / `lamp*` | 自发光（Emission + EmissionTexture） | 无真正的灯光遮罩 |
| `eut2.paint*` | `paint_job` 的 `base_color`（或 `BUSDRIVER_ETS2_PAINT`）作为 Albedo | 无贴花 paint job 层 |
| `eut2.shadowonly`/`eut2.fakeshadow` | 跳过（计入 `shadowMeshes`） | 不渲染阴影代理 |
| 立方体纹理（`vehicle_reflection` 等） | 跳过（计入 `cubeSkips`） | 无环境反射 |

UV：ETS2 同一模型里混用两种 UV 空间 —— 车身/`tsnmapuv` 材质是 **texel 空间**（除以 diffuse
纹理宽高），车轮/贴花等是 **0..1**；`Ets2BusMeshBuilder.BuildArrayMesh` 按每个网格的
`max(|u|,|v|) > 1.02` 判定，避免把 0..1 的 UV 再除一次（此前车轮因此采样到单像素、显示为绿色圆盘）。

## 坐标与朝向

ETS2 模型空间：**+X = 右，+Y = 上，+Z = 车尾（车头朝 -Z）**，与 Godot 的“前 = -Z”一致，
所以顶点按原值加载、不做翻转；与项目车辆物理约定（+Z = 前）不同，这是本场景的已知偏差。
PMG locator 的旋转在文件里是 **(w, x, y, z)** 顺序（多数为 `(1,0,0,0)` = 单位四元数）；
`Ets2PmgLocator.Rotation` 按原始顺序保存，加载器使用 M1 补充的
`Ets2PmgLocator.RotationXyzw` 视图转成 Godot 的 (x,y,z,w)。

## 已知问题 / 限制

1. **纹理格式（M1 已修复）**：`src/core/fs/TobjTexture.cs` 曾把
   `(formatFlags=0xE, selector=0x4)` 映射为 BC7，但 ETS2 1.50 的这批 payload 实际是
   **BC3/DXT5**（两者 4×4/16 B 的 footprint 相同，旧 `DetectFormat` 只能信任 selector 所以选错）。
   修复后的格式表：`(0xD,4)`/`(0xE,4)` 与立方图 `(0xD,0x54)`/`(0xE,0x54)` → DXGI BC3 → `Dxt5`；
   `(0x3,5)` → `Bc5`（法线）；`(0x0,5)` → `Bc4`；`(0xD,3)` → `R8`。`DdsTextureFactory` 已原生映射
   `Bc4`/`Bc5`/`R8`（Godot `RgtcR`/`RgtcRg`/`R8`，压缩数据直传、不 CPU 解压），所以轮胎/金属/贴纸/
   内饰纹理现在都是干净可读的（本场景不再需要任何绕过补丁）。
2. **addon 配件变体/涂装未细化**：默认 addon 已按工厂默认 look/variant 组装，但配件目录里的
   其他可选项（不同保险杠/格栅/轮毂样式）、addon 的 variant 组切换、paint job 贴花层都没有实现；
   部分 addon（如 `intlight_bgr`）在默认 variant 下所有组被隐藏，建出 0 网格。
3. **动画未播放**：`wiper_anim.pma`、`entrance_anim_139h6.pma`、内饰 `anim.pmd` 只解出模型路径，
   未接 PMA 动画播放（`windows_model` 与 `doors` 都按绑定姿态渲染）。
4. **碰撞体未接**：PMD 旁的 `.pmc` 未加载（本场景只做渲染验证）。
5. 轮毂 locator 旋转按单位四元数处理（`UseWheelLocatorRotation` 选项保留）；轮毂的 PBR
   反射、chrome 环境贴图未表现。
6. **前轮上方轮拱间隙**：车轮 y 取自 chassis PMG 的 `wheel_a_*` locator（y≈0.517，与轮胎半径
   0.512 m 匹配、胎面正好落地），前转向轴轮拱本身按转向余量开得更高，因此视觉上前轮上方
   比后轮多约 0.1 m 间隙；不是定位错误（后轮 locator y≈0.515，同样贴地）。
7. `--headless` 退出时 Godot 会打印若干 RID/ObjectDB 泄漏警告（`GetTree().Quit` 的已知噪音，
   与其它 dev 场景一致），不影响退出码。

## 集成细节（M3 API 行为）

- `Ets2PmgMesh.Uvs` 永不为 null：无 UV 的网格是**空数组**（`Length == 0`），加载器按
  `Uvs.Length == VertexCount` 判断是否可用；`Colors`/`Tangents`/`Uv2`/`Uv3` 同理。
- `Ets2Pmd.IsGroupVisible(IReadOnlyList<int> variants, int group)` 是 **AND** 语义（要求所有
  variant 都可见）；多 look/variant 叠加时需要加载器自己取并集（`IsGroupVisibleForAnyVariant`）。
- `Ets2PmgLocator.Rotation` 是文件原始顺序 **(w, x, y, z)**；Godot 侧应使用
  `Ets2PmgLocator.RotationXyzw`（M1 补充的 (x,y,z,w) 视图），不要把 raw 分量手工重排。
- PMD 材质槽索引 = `look * MaterialCount + material`；`Ets2MaterialSet.Get(look, material)` 已按
  此展开，`Ets2MaterialSlot.Automat == null` 表示该槽缺失（加载器用洋红兜底材质并计入
  `MissingMaterials`）。

## 相关文件

- `src/loaders/Ets2BusMeshBuilder.cs` — PMG/PMD → `ArrayMesh` + `StandardMaterial3D` 单模型构建，
  `Ets2ModelRequest`/`Ets2ModelBuild`（含 locators、统计、警告）
- `src/loaders/Ets2BusVehicleLoader.cs` — 整车组装（`Ets2BusVehicleLoader.Load(vfs, defPath)`）
- `src/tests/Ets2BusTestScene.cs` — 场景脚本（挂载、日志、自检、截图）
- `src/textures/DdsTextureFactory.cs` — BC4/BC5/R8 原生映射（`RgtcR`/`RgtcRg`/`R8`）
- `docs/ets2-model-formats.md` — PMG v0x15 / PMD v4 / automat 格式细节
- `docs/scs-hashfs-v2.md` — HashFS v2 容器与 GDeflate
