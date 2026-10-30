# 地图编辑器实施记录（E1–E4b）

> 日期：2026-10-29。状态：**已实现并验证**（E1 MBD 保真 / E2-lite core 文档模型 / E3 编辑器闭环 + `edit` 控制台入口 / E4a 俯视相机 + 官方 DDS 节点 pin + 底部 HUD / E4b 默认 bus1 + 视距流式 + mover 整条加载）。
> 对应设计：[map-editor-development-plan.md](map-editor-development-plan.md)（Phase 7.3 / M6）；相关原版取证：`recon/map-editor-notes/`（不入库）。
> 本文只记录**实际实现的功能、命令、测试结果与已知限制**，不把未完成项写成已完成。

## 1. 本轮交付概览

| 批次 | 内容 | 状态 |
|---|---|---|
| E1 | MBD 40 B 尾块读写保真、原子保存、往返测试 | ✅ 完成 |
| E2-lite | 引擎无关文档模型（句柄/索引重映射/校验/Undo/起点/相机 V7/原子保存） | ✅ 完成 |
| E3 | Godot 编辑器场景（打开/拾取/移动/改起点/改相机/撤销/保存/重载）+ `edit` 控制台入口 + 扩展 `editor` 命令 | ✅ 完成 |
| E4a | 原版风格俯视相机（RMB 平移 / 滚轮=PgUp/PgDn=V7 缩放，不可旋转）、官方 `ico_node_*` DDS 节点 pin、底部 HUD 栏 | ✅ 完成 |
| E4b | 默认地图 **bus1**、默认**视距流式加载**（画面外不加载）、pin 按半径过滤、mover 跨区块整条加载验证 | ✅ 完成 |
| V7 反查 | 尾块第 7 个 float 语义 | ✅ 已解：`cameraY = V7×10250 − 250` |
| pin 反查 | 节点 pin 图标/颜色官方映射 | ✅ 已解：颜色来自 DDS 像素（见 §2.1） |

## 2. V7 反查结论（2026-10-29）

- **V7 = 原版编辑器俯视相机 `top_camera` 的高度/缩放参数**（`top_camera+0x58`，float，默认 `0.05f`）。
- **公式（observed）**：`cameraY = V7 × 10250.0 − 250.0`，即 `V7 = (cameraY + 250) / 10250`。
  - 重算函数 `0x501FD0`（`fld [esi+0x58]; fmul 0x6AB488; fsub 0x6AB480; fstp [esi+0x24]`）；常量 `.rdata 0x6AB488 = 10250.0`、`0x6AB480 = 250.0`。
  - 15/15 个 `.mbd` 复算误差 0；A/B：`test-default` 0.0496→258.4、`test-move-camera` 0.0408→168.2、`test-move-start` 不变。
  - 相机不能旋转：X/Z 来自 `set_position`，Y 恒由 V7 重算；V7 由滚轮（±0.0002）与 PgUp/PgDn（±0.16/s）调整，上限 1.0（下限未取证，项目暂取 0）。
- 写尾块：`0x491A60`（序列 `0x491C74–0x491CA2`），起点在 `0x4EA510`（`0x4EA63A` 写 12 B）；保存成功后**无条件**重写尾块。
- 读侧：载入器 `0x4EA680` 强制读 12 B 起点（EOF 即加载失败）；编辑器入口 `0x4914C0` 读 12 B 口令 memcmp，不匹配**静默跳过**相机恢复（不报错）；载入器不校验口令。
- 风险（inferred，不照抄）：原版 free_camera 模式打开可能越界写 `top_camera+0x58`；移植版统一按 top_camera 语义写。
- 详细证据：`recon/map-editor-notes/v7-recon-2026-10-29.md`（不入库）。

## 2.1 E4a：俯视相机 / 官方 DDS pin / 底部 HUD（2026-10-29）

**相机（按用户提供的原版截图与反汇编）**

- 固定 **top_camera**：`rotation=(-90°,0,0)`，不旋转；相机 XZ 由尾块 camera 恢复，Y 恒等于 `V7×10250−250`。
- **按住鼠标右键拖动 = 平移视角位置（XZ，grab 语义）**；**滚轮 / PgUp / PgDn = 调整 V7**（clamp 0..1，滚轮 ±0.0002/档，PgUp/PgDn ±0.16/s）。
- 保存时由 `MbdDocument.SetEditorCamera` 写相机 XZ+Y 并按公式派生 V7；尊重 `ConsoleInputLock`。

**节点 pin（官方映射，颜色来自 DDS 像素，代码不 tint）**

| 类别（判据） | 材质/纹理 | 视觉 |
|---|---|---|
| origin 节点（MBD 节点 `flag` bit0=1） | `ico_node_in` | 红 246,3,43 |
| 普通节点（bit0=0） | `ico_node_all` | 绿 3,246,36 |
| origin 且 NoTraffic 路 | `ico_node_in_nt` | 红+白 X |
| sign 点 | `ico_node_sign` | 蓝 109,128,237 |
| cut plane 点 | `ico_node_cut` | 黄 255,242,0 |
| BusStop(0x0E) | `ico_node_start`（名字误导） | 橙 227,178,98 |
| Mission point(0x05) | `ico_node_mission` | 蓝方块 86,120,255 |
| 其它 item 类型 | `ico_node_item` | 紫 220,110,237 |
| 悬停/选中 | `ico_node_sel` | 黄星芒 232,246,3 |

- 尺寸/朝向：**固定 12×12 屏幕像素**、轴对齐屏幕 billboard、无旋转/无距离缩放（原版 `push 0xC,0xC`、半宽 6.0 @`0x6AB250`）。实现用 MultiMesh 按纹理分批（支持 2 万+ pin），12px 用 `worldSize=12×2·h·tan(fov/2)/vh` 解析换算；距离裁剪 `BUSDRIVER_EDITOR_PIN_RADIUS`。
- 拾取：屏幕空间最近 pin（tie 时 origin 优先）；E3 的 collider/AABB 后备保留。
- 官方绘制顺序：geometry → item → sign → cut plane → 标签；当前物件类型为 BusStop 时只画车站 pin。完整证据见 `recon/map-editor-notes/pin-icons-2026-10-29.md`（不入库）。

**底部 HUD（`editorhud.esc` 布局，1024×768 基准，84 px 深蓝半透明）**

- 左列 `Save Map` / `Load Map` / `New Map`；第二列 `Run Map` / `Build Map` / `Set Defaults`；第三列 `Settings` / `Help` / `Quit`；中间 `[ x , z ]` + status；右侧 `Grid` / `Current Item Type` / `Current Edit Mode` + 值。
- 已接线：Save、Quit、Help（占位面板）、Set Defaults；其余打印 placeholder。文案暂用英文原件（中文/皮肤 E5）。

## 2.2 E4b：默认 bus1 / 视距流式 / mover 整条加载（2026-10-29）

**默认值**

- 默认地图 = **`bus1`**（`BUSDRIVER_EDITOR_MAP` 可覆盖）。
- 默认**流式加载**：`BUSDRIVER_EDITOR_LOAD_ALL=1` 才全图；`BUSDRIVER_EDITOR_LOAD_ALL=0/未设` 都是流式。

**视距驱动的流式半径**（`MapEditorController.UpdateStreamingRadius`）

- 俯视相机高度 `h = CameraHeight`（即 `V7×10250−250`），垂直 FOV/aspect 计算可见地面半径：
  `viewR = √((h·tan(fov/2))² + (h·tan(fov/2)·aspect)²)`。
- `LoadRadius = clamp(viewR×1.15, 256, 4096)`，`UnloadRadius = LoadRadius×1.6`，写回 `WorldChunkManager.LoadRadius/UnloadRadius` 并 `UpdateStreaming(camera XZ)`；相机平移或 V7 变化时重算（半径未变时交给 manager 自身 `_Process`，不重复空转）。
- 效果（实测 bus1）：初始 `chunks=4/485`、`loadR=256`、`viewR=47`、`pins=335/24162`；画面外 chunk 不加载。

**pin 过滤**

- `EditorPins.RefreshPins` 只按相机 XZ + `LoadRadius` 构建 pin（选中 pin 用 `EnsurePin` 强制保留）；相机位移 >50 m 或半径变化 >20% 时重建；`BUSDRIVER_EDITOR_PIN_RADIUS` 可覆盖过滤半径。
- HUD 增加 `chunks=loaded/total`、`loadR=`、`viewR=`、`pins=` 与纹理分类计数（in/all/sign/cut/stop）。

**mover 整条加载（复用既有 WorldChunkIndex 多区块机制）**

- 编辑器保持 `SpawnMovers=true` 且流式（不 `SpawnAllChunksOnReady`）；`WorldChunkIndex` 沿 mover 航线每 64 m 把该 origin 登记到所有经过区块，`MultiChunkOrigins` 引用计数保证"任一宿主区块加载→整条生成一次；最后一个卸载→释放"。
- 自检实测（bus1 mover 4700，span 3123 m）：A 端实例 **1** → 移到 B 端（A 已卸载）仍 **1** → 远离整条航线 **0** → 回 A 端 **1**；`totalMovers` 最多 1。
- 新增控制器 API：`StreamToAsync`、`WaitForStreamingSettledAsync`、`CountSpawnedMoverInstances`（供自检/诊断）。

## 3. 新增/修改文件

**引擎无关 core（`BusDriver.Core.Editor`，不引用 Godot，自动进 smoke）**

| 文件 | 内容 |
|---|---|
| `src/core/fs/MbdFile.cs`（改） | `editorTail`（40 B raw）读写；`ToBytes/FromBytes/ReadFrom`；保存前置断言（null/计数/尾块长度）；`PrefabTerrain.reserved` 读存写回；错误信息带偏移；删除死代码 `MapData`；未知类型仍致命失败 |
| `src/core/editor/MbdTailBlock.cs` | 尾块拆装：`RunMapStart` / `EditorCamera` / `CameraParam`(V7) / 口令校验；`WithRunMapStart`、`WithEditorCamera`、`WithEditorCameraAndDerivedParam`、`DeriveCameraParam`/`CameraHeightForParam`（10250/−250） |
| `src/core/editor/MapFileWriter.cs` | 原子保存：内存往返校验 → `.tmp` → 读回比对 → `.bak` → Move；`UserMapDirectory/UserMapPath`（`BUSDRIVER_EDITOR_HOME` 可隔离） |
| `src/core/editor/MbdDocument.cs` | 文档：Payload/Tail/SourcePath/BaselineBytes/IsDirty/稳定句柄；`Open/FromBytes/Serialize/Validate/SaveAtomic/SaveToUserDirectory`；`SetStartPosition`、`SetEditorCamera`（派生 V7）、`MoveNode`、`TranslateOrigin`、`DeleteOrigin`、`Undo/Redo`、transient 事务 |
| `src/core/editor/MbdIndexRemap.cs` | origin/node 两套索引重映射（13/13 类型；保留 `0xFFFFFFFF` 哨兵；排除 PDD 局部 `Prefab.nodeIndex` 与模型编号 `Building.firstBuilding`） |
| `src/core/editor/MbdValidation.cs` | 引用越界、方向、NaN、变长数组、`Prefab↔PDD`、尾块 40B/口令、V7↔cameraY、长度恒等式；Error 拒绝落盘 |
| `src/core/editor/MbdUndoStack.cs` | 二进制快照环（默认 32 步，含句柄表元数据，Undo 后句柄可复活） |
| `src/core/editor/EditorSelection.cs`、`MbdEditCommands.cs` | 纯数据选择集；命令式事务（嵌套/异常回滚） |

**Godot 编辑器层（`BusDriver.Editor`）**

| 文件 | 内容 |
|---|---|
| `scenes/dev/MapEditorTest.tscn` + `src/editor/dev/MapEditorTestScene.cs` | 场景装配：打开地图（默认 **`bus1`**）、默认流式（视距半径）/`LOAD_ALL=1` 全图、俯视相机、pin/HUD、自检/截图入口（`BUSDRIVER_EDITOR_V7` 可覆盖初始缩放） |
| `src/editor/MapEditorController.cs` | 打开/选中（pin 优先）/拖动/方向键吸附/改起点(S)/改相机(C)/撤销重做/原子保存；pin 层与 HUD 生命周期；`edit`/`editor` 命令宿主 |
| `src/editor/EditorCamera.cs` | 固定俯视相机：RMB 拖动平移 XZ、滚轮/PgUp/PgDn 改 V7 并重算 Y、尊重 ConsoleInputLock |
| `src/editor/EditorPins.cs` | 官方 `ico_node_*` DDS pin 层：MultiMesh 按纹理分批、12px 屏幕尺寸、距离裁剪、屏幕空间拾取、选中 sel 图标 |
| `src/editor/EditorHud.cs` | 底部 HUD（`editorhud.esc` 布局）：9 按钮 + 坐标 + Grid/ItemType/EditMode；Save/Quit/Help/Set Defaults 已接线 |
| `src/editor/MbdDocumentAdapter.cs`、`IMapEditorDocument.cs` | 视图 ↔ core `MbdDocument` 适配（V7 派生、保存校验走 core） |
| `src/editor/EditorPickService.cs`、`SelectionOverlay.cs` | E3 拾取/线框后备；绿色 AABB + 中心标记高亮（保留） |
| `src/console/hosts/MapEditorConsoleCommands.cs` | 移植扩展命令 `editor info/reload/save/select <i>/start/camera/undo/redo` |
| `src/core/console/ConsoleBuiltins.cs`（改） | `IMapEditorConsoleHost` + `MapEditorConsoleBridge`；`edit` 委托宿主，无宿主时逐字保留 `edit: not implemented in this port`（返回 -2） |
| `src/autoload/DebugConsole.cs`（改） | 注册/注销地图编辑器宿主 |

**测试**

| 文件 | 内容 |
|---|---|
| `tools/BusDriver.Smoke/MbdEditorTests.cs` | E1：合成 fixture 正/负例、13 张可解析图 + `opalin/new1.mbd` 逐字节往返、`test-*` A/B 尾块字段、V7 公式、`nj.mbd` 跨 base 拒绝 |
| `tools/BusDriver.Smoke/MbdEditorDocumentTests.cs` | E2：文档序列化/变更/端点/索引重映射/删除安全/Undo/校验/原子写/选择集；真实 14 个 `.mbd` 端到端 |
| `tools/BusDriver.Smoke/Program.cs`（改） | 新增 `--mbd-editor-tests [base]`，串联 E1+E2 套件 |

## 4. 已验证能力与命令

```powershell
# 构建
dotnet build "Bus Driver.csproj"

# E1+E2 无头回归（挂 base 时覆盖真实地图；不挂 base 时跑合成套件）
dotnet run --project tools/BusDriver.Smoke -- --mbd-editor-tests "D:\Code\Godot\bus-driver\base"

# E3/E4a Godot 无头自检（打开 → pin 拾取 → 网格吸附移动 → 改起点/相机 → 保存 → 重读 → Undo/Redo → edit 命令 → 俯视相机/pin/HUD 断言）
$env:BUSDRIVER_EDITOR_SELFTEST='1'
$env:BUSDRIVER_EDITOR_HOME="$env:TEMP\busdriver-editor-home"
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/MapEditorTest.tscn

# 可视截图（去掉 --headless）
$env:BUSDRIVER_EDITOR_CAPTURE='recon\map-editor-notes\out\map-editor-e4a-ui.png'
```

**编辑器操作（E4a）**：`LMB` 选择 pin/拖动、`RMB` 平移视角、滚轮/PgUp/PgDn 缩放（V7）、方向键 nudge（`Shift` 精调）、`S` 写起点、`C` 写相机、`V` 看向相机、`Ctrl+S` 保存、`Ctrl+Z/Y` 撤销/重做、`R` 重载、`Esc` 清除选择；控制台 `edit [map]` / `editor …`。

**环境变量**

| 变量 | 作用 |
|---|---|
| `BUSDRIVER_EDITOR_MAP` | 打开的地图（默认 **`bus1`**；VFS 路径或地图名，如 `ui`/`test-default`） |
| `BUSDRIVER_EDITOR_LOAD_ALL` | `1` 全图加载；**默认流式**（未设/`0`） |
| `BUSDRIVER_EDITOR_V7` | 初始相机缩放/高度（0..1；默认取尾块 V7） |
| `BUSDRIVER_EDITOR_PIN_RADIUS` | pin 距离裁剪半径（默认由场景给） |
| `BUSDRIVER_EDITOR_HOME` | 保存目录根（默认 `Documents/Bus Driver`，写入其下 `map/`）；自检务必指向临时目录 |
| `BUSDRIVER_EDITOR_SELFTEST` | `1` 跑无头自检，输出 `MapEditorTest PASS/FAIL` + exit 0/1 |
| `BUSDRIVER_EDITOR_CAPTURE` | 截图输出路径（需去掉 `--headless`） |

## 5. 验证结果（2026-10-29 实测）

| 命令 | 结果 |
|---|---|
| `dotnet build "Bus Driver.csproj"` | 0 error |
| `--mbd-editor-tests <base>` | `MbdEditorTests PASS (81 checks)` + `MbdEditorDocumentTests PASS (297 checks)`，exit 0 |
| 同上、不挂 base | 合成套件 PASS（E2 204 checks），真实数据 SKIP，exit 0 |
| Godot `BUSDRIVER_EDITOR_SELFTEST=1` | **`MapEditorTest PASS (165 checks)`**，exit 0（先 bus1 流式段：初始 `chunks=4/485`、`pins=335/24162`、`loadR=256/viewR=47`；远移后 `3/485`、旧 chunk 卸载/新加载且不累计；mover 4700 span 3123 m 实例 1→1→0→1；再 `OpenMap("test-default")` 跑 E3/E4a 全部编辑/保存/Undo/控制台断言） |
| 变体：`BUSDRIVER_EDITOR_LOAD_ALL=1`（全图）/ `BUSDRIVER_EDITOR_MAP=test-move-camera` | 全图仍可用（较重）；非 bus1 地图时 E4b 流式段自动跳过，仅跑 test-default 编辑段 |
| 默认 smoke / `--mbd-tests` / `--console-tests` / `DebugConsoleTest` | PASS / exit 0 |
| 截图 | E4b 主图 `recon/map-editor-notes/out/map-editor-e4b-stream.png`（bus1 流式：4/485 chunks、335 pins、HUD 显示 loadR/viewR/pin 分类）；E4a `map-editor-e4a-ui.png`（ui.mbd 全图 1547 pins）；E3 `map-editor-e3.png` |

> 注：headless 退出时仍会打印 Jolt/RID 资源泄漏日志（项目既有现象，与本次编辑器功能无关）；自检判定以 `PASS` 与 exit code 为准。

## 6. 已知限制 / 未实现（勿当成完成）

1. **E4b 之后的热重建仍未做**：`WorldChunkIndex.Rebuild`/`RespawnOrigin(s)`/脏邻域、`dataHead` 包围盒重算、新建/删除 origin、Gizmo/框选、Item/Node Properties 面板；编辑仍只同步已生成 Node3D，Road/Prefab/Building 链拓扑编辑前建议 `R` 重载。
2. **流式细节**：LoadRadius 有 256 m 下限，近距 V7 时加载范围会略大于严格可视范围；pin 重建以"相机位移 >50 m / 半径变化 >20%"触发，chunk 集合单独变化不单独触发；全图模式（`LOAD_ALL=1`）很重；bus1 初始 `chunks=4/485`、`pins=335/24162` 已验证，长时间大范围漫游的内存/帧时未做长测。
3. **pin 层未完成项**：原版 item 层紫色 `ico_node_item`（当前仅在其它 item 类型回退）、`ico_height_sel`、世界 `startpos` 信号模型、"当前物体类型==BusStop 时只画车站 pin" 未做；选中仍附加 E3 AABB 线框。
4. **E2-lite 范围**：无新建/插入 origin/节点 API；删除被其它 origin 引用的节点会被拒绝（保护数据）。
5. **HUD**：布局/文案按 `editorhud.esc` 英文原件；中文/字体/皮肤/指针（`editorhelp`、图标细节）属 E5；New/Load/Build/Run/Settings 仍 placeholder。
6. **快捷键**仅实现操作子集（LMB/RMB/滚轮/PgUp/PgDn/方向键/S/C/V/Ctrl+S/Z/Y/R/Esc），原版 31 条 `edit_*` 未全接（E5/M6-16）。
7. **剪贴板/Import/复制粘贴**未做（E6）。
8. Undo 通过重新解析快照恢复；大图（bus1）Undo 延迟未实测（≤300 ms 目标未验证）。
9. `dataHead` 包围盒未重算（E4b 后续），adapter 用锚点偏移兼容选择框/拾取中心。
10. V7 下限 0 为项目假设；pin 缩放只在 V7/高度变化时重建（窗口 resize 后需一次缩放变化才更新）；`edit <newmap>` 在旧图异步加载中重载可能产生错误日志；selftest 只覆盖加载完成后的重载路径。

## 7. 下一步（与方案批次对应）

- **E4b 后续**：`WorldChunkIndex.Rebuild`、`RespawnOrigin(s)`、脏邻域、`dataHead` 重算、新建/删除 origin、Gizmo/框选、Item/Node Properties；补 item 层 `ico_node_item`/`ico_height_sel`/`startpos`/BusStop-only pin。
- **E5**：`editorhud.esc`/`editorhelp.esc` 皮肤与图标、中文/字体、31 条快捷键、Grid 7 档、文件对话框、Run/Build Map。
- **E6**：Import 语义、Prefab 兼容交互、G-C 原版手工打开门禁（`bus1` + `test-default`）、性能与内存预算实测、M6 逐项验收证据。

## 8. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-10-29 | 追加 E4b：默认地图改 **bus1**、默认**视距流式**（半径由俯视相机高度/FOV/aspect 计算，画面外不加载）、pin 按半径过滤（bus1 初始 335/24162）、mover 跨区块整条加载自检（4700 span 3123 m：1→1→0→1）；selftest 132→**165 checks**；截图 `map-editor-e4b-stream.png`。 |
| 2026-10-29 | 追加 E4a：原版俯视相机（RMB 平移 / 滚轮=PgUp/PgDn=V7，不可旋转）、官方 `ico_node_*` DDS 节点 pin（颜色来自 DDS，12px 屏幕尺寸、MultiMesh 2 万+）、底部 HUD（`editorhud.esc` 布局）；selftest 64→132 checks；补充 `EditorPins.cs`/`EditorHud.cs`/重写 `EditorCamera.cs`；截图 `map-editor-e4a-ui.png`。 |
| 2026-10-29 | 初版：E1/E2-lite/E3 实现 + V7 反查结论；记录测试命令与结果、已知限制与 E4–E6 后续项。 |
