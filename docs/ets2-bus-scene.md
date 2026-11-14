# ETS2 客车开发场景（M4）

`scenes/dev/Ets2BusTest.tscn` 在 Godot 内验证完整的 **ETS2 + 客车 DLC** 数据链：

```
GameDataMount (HashFS v2, ~100 个 dlc_*.scs)
  → Ets2DefLibrary / Ets2VehicleChainResolver   （def 层：车种 → 配件槽 → 配件 def）
  → Ets2Pmg + Ets2Pmd                            （几何容器：网格/look/variant/材质槽）
  → Ets2MaterialSet + Ets2Automat                （PMD 材质表 → automat → texture 槽）
  → TobjTexture + DdsTextureFactory              （tobj → DDS → Godot 纹理）
  → Ets2BusMeshBuilder / Ets2BusVehicleLoader    （ArrayMesh + StandardMaterial3D + 配件组装）
  → Ets2Pma + Ets2Animations → Ets2PmaPlayer     （PMA v5 骨骼动画：雨刮循环/车门开合）
  → PmcFile                                      （PMC v6 碰撞盒）
```

实现分层：`src/core/`（无 Godot，只解析）→ `src/loaders/Ets2BusMeshBuilder.cs`（单模型：
PMG/PMD → Godot 网格与材质，含骨骼 `Node3D` 层级与按骨骼刚性拆分的蒙皮网格）→
`src/loaders/Ets2PmaPlayer.cs`（骨骼层级上的 PMA 采样播放）→
`src/loaders/Ets2BusVehicleLoader.cs`（整车：chassis + cabin + interior + doors + wiper + windows +
默认 addon 配件 + wheels + PMC 碰撞体）→ `src/tests/Ets2BusTestScene.cs`（场景、自检、截图）。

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

动画定格截图：`ANIM_T` 是 0..1 的确定性相位（0 = 绑定/闭合，0.25 ≈ 雨刮中扫、车门半开），
不设 `ANIM_T` 时是实时播放：

```powershell
$env:BUSDRIVER_ETS2_ANIM='wiper'                 # wiper | doors | both
$env:BUSDRIVER_ETS2_ANIM_T='0.25'
$env:BUSDRIVER_ETS2_CAMERA_DIR='0.15,0.12,-1'    # 风窗特写（可选）
$env:BUSDRIVER_ETS2_CAMERA_DIST='1.25'
$env:BUSDRIVER_ETS2_CAPTURE='D:/tmp/ets2_wiper_mid.png'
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
| `BUSDRIVER_ETS2_ANIM` | 空（不播放） | 播放哪条 PMA 动画：`wiper`（雨刮循环）/`doors`（车门开合）/`both`（两者），也接受 `all` |
| `BUSDRIVER_ETS2_ANIM_T` | 空（实时播放） | `0..1` 相位，冻结在该时刻用于确定性截图；`0` = 绑定/闭合 |
| `BUSDRIVER_ETS2_CAMERA_DIST` | `1.9` | 相机距离系数（× 包围盒半径），`<1` 拉近 |
| `BUSDRIVER_ETS2_NO_WIPER` | `0` | `1` = 不加载 `wiper_model`（雨刮模型+动画） |
| `BUSDRIVER_ETS2_NO_COLLISION` | `0` | `1` = 不加载 PMC 碰撞盒 |
| `BUSDRIVER_ETS2_PAINT` | 取自 `paint_job` 的 `base_color` | `"r,g,b"` 覆盖车漆 |
| `BUSDRIVER_ETS2_CAMERA_DIR` | `"1.5,0.85,-2.6"` | 相机方向（从包围盒中心指向相机） |
| `BUSDRIVER_ETS2_NO_CHASSIS`/`_NO_CABIN`/`_NO_INTERIOR`/`_NO_DOORS`/`_NO_WHEELS`/`_NO_ADDONS`/`_NO_WINDOWS` | `0` | 逐部件关闭（调试） |
| `BUSDRIVER_ETS2_FLIP_V` | `0` | 纹理 V 翻转（仅供 A/B） |
| `BUSDRIVER_ETS2_DEBUG_MATERIALS` | `0` | 每个材质的 automat/effect/texture 槽解析结果打印到 stdout |
| `BUSDRIVER_ETS2_DUMP_TEXTURES` | `0` | 把加载成功的纹理（level 0）存到 `user://ets2textures`（可用 `BUSDRIVER_ETS2_DUMP_TEXTURES_DIR` 改目录）便于目视排查 |

自检失败时打印失败项（材质/纹理/包围盒/网格数/骨骼/动画位移/碰撞盒），任何一项失败 → 非 0
退出码。动画链路的三条新断言：`bones > 0`、wiper 与 doors 的 clip 都已挂到 rig 上且在两个采样
相位间骨骼转角 > 0.05 rad、`boxes > 0`。

## 当前加载内容（`man.lions_24` 6x2/4，实测）

| 部件 | 模型 | 网格 | 三角形 | 说明 |
|------|------|------|--------|------|
| chassis | `vehicle/bus/man_lions_24/chassis/chs_139_6x24.pmd` | 0（可见）| 0 | 该 PMG 只有 `eut2.fakeshadow` 阴影代理网格（1 mesh/18 tris），按阴影跳过；车轮定位 locator 来自它 |
| cabin | `.../cabin/cab_139h6.pmd` | 24 | 61,652 | 车身主体 25 个材质槽（1 个阴影槽） |
| interior | `.../interior/model/standard_139h6_int.pmd` | 43 | 87,187 | 44 材质槽；挂到 cabin PMG 的 `interior` locator |
| doors | `.../cabin/doors_139h6.pmd` | 23 | 3,833 | 由 cabin def 的 `vehicle_animation_data { type: entrance_doors }` 解析；11 骨骼，按骨骼刚性拆分后 23 个 `MeshInstance3D`（原 14 个 mesh），播放 `entrance_anim_139h6.pma` |
| wiper | `.../cabin/wiper.pmd` | 16 | 7,554 | cabin def 的 `wiper_model` + `wiper_anim`（1977 前风窗雨刮，7 骨骼），刚性拆分后 16 个实例，循环播放 `wiper_anim.pma` |
| windows | `.../cabin/win_open.pmd` | 2 | 146 | cabin def 的 `windows_model`（可开启窗玻璃，cabin 空间，原地位姿） |
| addons | `.../accessory/*/…pmd`（21 个工厂默认件） | 38 | 47,047 | 由 `data.sii` 的 `defaults[]` 经链解析出的 `accessory_addon_data` 槽组成，按 cabin PMG 同名 locator 放置 |
| wheels | `front_1/rear_1` + disc/hub/nuts/cover | 60 | ~30k | 30 个实例（a 组 0/2 两种 offset + b 组），按 `wheel_<letter>_<offset+side>` locator 摆放 |
| collision | `chs_139_6x24.pmc` + `cab_139h6.pmc` + `standard_139h6_int.pmc` | 4（盒） | — | `StaticBody3D` + `BoxShape3D`（4 盒，另有 12 个 piece locator 只计数不建形状） |
| **合计** | | **206** | **239,631** | 244 材质槽，149 个有纹理，阴影网格 18 个跳过，缺失材质/纹理 0；骨骼 19（doors 11 + wiper 7 + 1 个窗口/配件带来的单骨骼 rig），动画 2 条 |

包围盒 `size=(2.975, 4.234, 13.958)`、`pos=(-1.487, 0.009, -5.685)`（13.9 m 三轴客车；
比 M4 略大是把原先漏掉的雨刮模型与前风窗枢轴算进来的结果）。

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
- 关闭开关在 `Ets2BusLoadOptions`（`IncludeAddons`/`AddonSlots`/`IncludeWindows`）；场景脚本通过
  `BUSDRIVER_ETS2_NO_ADDONS`/`_NO_WINDOWS`/`_NO_WIPER`/`_NO_COLLISION` 暴露其中常用的几个。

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

## 动画（PMA v5，雨刮 / 车门）

格式细节见 `docs/ets2-model-formats.md` 的 “PMA v5” 一节；这里只讲场景侧行为。要点：PMA v5 的
56 字节记录是**绝对局部（父级相对）变换，含绑定姿态** —— 第 0 帧就等于 PMG 骨骼的 bind
rotation/translation（实测误差 < 0.04° / < 1e-3 m），所以播放就是“把采样值直接写到骨骼
`Node3D` 的 local transform”，不需要额外乘绑定矩阵。

- **骨骼层级**：`Ets2BusMeshBuilder` 在 `pmg.BoneCount > 0` 时建 `PmaRig` 节点（`Ets2PmaPlayer`），
  下挂 `Bone{index}`（按 `Ets2PmgBone.Parent` 建父子，0xFF 为根）。
- **刚性拆分**：每条 4×u8 权重里取主导骨骼，把该顶点分到对应骨骼的 `MeshInstance3D`
  （局部变换 = 该骨骼 `TransformReversed` 反绑定），因此 doors/wiper 这类“每顶点单骨骼”的
  蒙皮模型可以零成本播放（doors 4,880 顶点、wiper 7,870 顶点全部单骨骼）。
  跨骨骼三角形按多数骨骼归组（`CrossBoneTriangles` 统计），绑定位姿下无可见裂缝。
- **wiper**（`cabin/wiper.pmd` 7 骨骼 + `cabin/wiper_anim.pma` 17 帧/6 通道）：循环模式，
  每轮 = 扫描 `wiper_duration_and_delay[0].duration` = 1.8 s + 停顿 `delay` = 2.0 s；扫描段把帧
  0→16 铺满，停顿段停在闭合位。`Ets2Animations` 还解析出另外两组 (1.8, 0.0) / (1.0, 0.0) 备用。
- **doors**（`cabin/doors_139h6.pmd` 11 骨骼 + `cabin/entrance_anim_139h6.pma` 33 帧/10 通道）：
  one-shot 语义做成“开 → 保持开 → 关 → 保持关”循环，开/关各用整条 clip 的时长（1.333 s），
  32 帧里前门两扇开约 140°（第 16 帧最大），最后一帧回到绑定/闭合位。
- **确定性相位**：`BUSDRIVER_ETS2_ANIM_T` 直接写 `player.SetPhase(t)`（不走 `_Process`），
  同一 `t` 每次截图完全一致；`wiper` 在 t=0.25 时约在中扫位置，`doors` 在 t≈0.2 时半开。
- **自检**：`RunSelftest` 除了 `bones > 0`、两条 clip 都已挂到 rig 上，还会在两个采样相位下比较
  全部骨骼的四元数，断言最大转角 > 0.05 rad（`AnimationMotionRadians`），防止“挂了播放器但不
  动”的假通过。

## 碰撞（PMC v6）

`Ets2BusVehicleLoader.AttachCollisions` 从 chassis/cabin/interior 三个配件槽的 `collision:` 字段
各自加载 `.pmc`（`PmcFile` 新增 vfs 构造 + `allowEmpty`），在 `Ets2Coach/Collision` 下建一个
`StaticBody3D`，每个 box（type 1 记录）一个 `CollisionShape3D`（`BoxShape3D`，`Size` 直接用
pmc 的**全长**尺寸；四元数是 (w,x,y,z) → Godot (x,y,z,w)）。interior 的盒子按 cabin PMG 的
`interior` locator 摆放。type 8 的 piece locator 不是碰撞形状，只计入 `CollisionPieces`。

实测 `man_lions_24`：4 个盒（cabin 2 + interior 2，chassis 的 `chs_139_6x24.pmc` 只有 1 个 piece、
0 个盒），12 个 piece locator。它们只是**可视化/占位碰撞**（层默认 1=road，尚未接入
`src/vehicle/physics`，也不参与任何 raycast），用于未来物理验证。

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
3. **内饰动画（`anim.pmd`）未播放**：内饰 def 的 `animated_model`（72 骨骼，涵盖内饰雨刮/
   拨杆/门/指示灯）没有接入 —— 它的 6,944 个顶点带**多骨骼权重**，刚性拆分会产生裂缝，需要真正
   的 `Skeleton3D` + GPU 蒙皮（后续工作）。当前播放的是 cabin 空间的前风窗雨刮与车门，视觉上
   已能验证 PMA 链路；内饰里那套小模型仍按绑定姿态渲染。
   另：doors/wiper 是**按骨骼刚性拆分**而非 GPU 蒙皮，极端弯折处理论上可能出现接缝（实测这两
   个模型所有顶点单骨骼，绑定位姿与动作中均未见裂缝）；单个窗口/配件还带来一个 1 骨骼的
   多余 rig（`rigParts=3`，不影响渲染）。
4. **碰撞体只做占位（已接 PMC v6）**：`.pmc` 已解析并建成 `StaticBody3D` + `BoxShape3D`，但
   没有接入 `src/vehicle/physics` 的刚体/车轮查询，也不是精确碰撞（盒体近似）。
5. **车门开合的保持时长是近似值**：clip 本身是“开+关”（33 帧），场景把开门/关门各按整条 clip
   时长播放，保持时间为常数；真实 ETS2 用 `extend_retract_duration: (8.0, 7.0)` 与交互状态机
   驱动，本场景没有实现交互（只有 env 相位/自动循环）。
6. 轮毂 locator 旋转按单位四元数处理（`UseWheelLocatorRotation` 选项保留）；轮毂的 PBR
   反射、chrome 环境贴图未表现。
7. **前轮上方轮拱间隙**：车轮 y 取自 chassis PMG 的 `wheel_a_*` locator（y≈0.517，与轮胎半径
   0.512 m 匹配、胎面正好落地），前转向轴轮拱本身按转向余量开得更高，因此视觉上前轮上方
   比后轮多约 0.1 m 间隙；不是定位错误（后轮 locator y≈0.515，同样贴地）。
8. `--headless` 退出时 Godot 会打印若干 RID/ObjectDB 泄漏警告（`GetTree().Quit` 的已知噪音，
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
  `Ets2ModelRequest`/`Ets2ModelBuild`（含 locators、骨骼 rig、刚性子网格、统计、警告）
- `src/loaders/Ets2PmaPlayer.cs` — PMA v5 骨骼播放器（`PmaRig`/`Bone{i}`、循环/雨刮/车门三种模式、
  相位冻结、`RowMajorToTransform` 反绑定）
- `src/loaders/Ets2BusVehicleLoader.cs` — 整车组装（`Ets2BusVehicleLoader.Load(vfs, defPath)`，
  含 wiper / 动画挂载 / PMC 碰撞）
- `src/core/fs/Ets2Pma.cs` — PMA v5 解析（帧/通道/采样/尾部块/`Validate`）
- `src/core/fs/Ets2Animations.cs` — `animations.sui` 语义表与 `vehicle_animation_data` 绑定
- `src/core/fs/PmcFile.cs` — PMC（v3 经典 + ETS2 v6，type 1 盒 / type 8 piece）
- `src/tests/Ets2BusTestScene.cs` — 场景脚本（挂载、日志、自检、截图、动画相位）
- `src/textures/DdsTextureFactory.cs` — BC4/BC5/R8 原生映射（`RgtcR`/`RgtcRg`/`R8`）
- `tools/BusDriver.Smoke/Ets2AnimTests.cs` — PMA v5/PMC v6 全量校验（`--ets2-anim-tests`，143 checks）
- `docs/ets2-model-formats.md` — PMG v0x15 / PMD v4 / PMA v5 / PMC v6 / automat 格式细节
- `docs/scs-hashfs-v2.md` — HashFS v2 容器与 GDeflate
