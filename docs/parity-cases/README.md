# Phase 1.5 原版对照用例清单

道路/护栏/地形/Building 生成逻辑的**原版用例对照**清单目录。完整流程、四步闭环、用例矩阵、容差与门禁见 [../original-map-parity-plan.md](../original-map-parity-plan.md)。

**状态（2026-11-29）：** 立项，尚无真实用例——等待首批原版地图导出（R1、R8、T2、B3）。本目录只提交我们自己编写的 manifest，不提交任何原版地图/截图/OBJ。**P0 建图步骤已细化到 [authoring-sheet.md](authoring-sheet.md)**（用户确认原版编辑器可新建 Road/Building/Prefab；不使用遗留小图；噪声表走运行时内存 dump）。

## 文件命名

`<case-id>.json`，case-id 与方案 §3 用例矩阵一致：`R1`–`R9`（道路/护栏）、`T1`–`T5`（地形）、`B1`–`B7`（Building）、`C1`（组合）。一个用例一个文件。

## manifest 字段

| 字段 | 必填 | 说明 |
|------|------|------|
| `id` | ✓ | 用例 ID（如 `R8`） |
| `title` | ✓ | 一句话说明验证元素 |
| `map` | ✓ | 原版导出的 `.mbd` 文件名（放 `recon/parity/cases/<id>/map/`） |
| `mapSha256` | ✓ | 原版导出文件 hash（若做过字节补丁，记录补丁后 hash） |
| `source` | ✓ | `original-editor` / `original-editor+byte-patch` |
| `originalVersion` | ✓ | 原版版本/汉化状态/资产来源（如 Steam 版 + 汉化 mod 版本） |
| `views` | ✓ | 基准机位数组：`name`、`kind`（`editor-top` / `run-map-start` / `fixed`）、`camera`（`pos`/`target`/`fov`/`ortho`/`size`） |
| `elements` | ✓ | 用例包含的元素与关键字段值（道路 origin 列表、flag、railNum/railOffset、terrain quad/coef、building origin 链等） |
| `expected` | ✓ | 期望判据（计数/角色顺序/容差等），供对照器读取 |
| `measure` | ✓ | 需要 dump 的指标键（见方案 §2C 表） |
| `notes` |  | 补丁说明、画质/时间/随机性记录、已知偏差 |

模板（复制后替换即可）：

```json
{
  "id": "R1",
  "title": "straight normal road, 15 m step",
  "map": "parity_r1.mbd",
  "mapSha256": "<sha256>",
  "source": "original-editor",
  "originalVersion": "Bus Driver 2007 <version>, <localization>",
  "views": [
    {"name": "top", "kind": "editor-top", "camera": {"pos": [0, 258.4, 0], "target": [0, 0, 0], "ortho": true, "size": 120}},
    {"name": "persp", "kind": "run-map-start", "camera": {"pos": [12, 3, 40], "target": [0, 1.5, 0], "fov": 60}}
  ],
  "elements": [
    {"type": "road", "origins": [0, 1], "flags": ["normal", "normal"], "expect": "N=16 columns per segment, 15 m step"}
  ],
  "expected": {"roadColumns": 17, "segmentStepM": 15.0},
  "measure": ["road.section.vertices", "road.mesh.reference"],
  "notes": "no byte patch; deterministic day preset"
}
```

## 资产布局（本地，不入库）

```
recon/parity/cases/<case-id>/
  map/<name>.mbd
  original/<view>-<n>.png        # 原版基准截图
  original/<view>.obj            # 可选 Ninja Ripper
  godot/<view>-<n>.png           # Godot 同机位截图
  godot/metrics.json             # 几何指标 dump
  patch.diff                     # 若做 MBD 单字段补丁
  diff.md                        # 差异结论（可摘要后写入文档）
```

## 用户导出清单（每例）

P0 的具体建图步骤、字段期望值与“先解析后截图”流程见 [authoring-sheet.md](authoring-sheet.md)。通用步骤：

1. 原版编辑器新建最小图（一图只验证一类元素），放好元素后 `Save Map`，得到 `.mbd`。
2. 记录编辑器俯视机位（重开同一图应能复现）并截图（俯视）。
3. `Run Map`/固定视角截图（透视）；能固定机位时连拍 2 张确认稳定。
4. 记录分辨率、`r_*` 画质、`g_quality`、sun/sky、GPU/驱动、汉化 mod 状态。
5. 若某字段在编辑器 UI 改不到：保存合法底图后做 MBD 字节单字段补丁，**补丁图必须能被原版重新加载/`Run Map`**，并把补丁 diff 一并保存。
6. 把文件放到上述目录，填写同目录 manifest；不要提交原版资产。

## 首批 4 例建议

| 用例 | 最小图建议 |
|------|------------|
| R1 | 2–3 段直线普通路，默认 profile；一条边即可 |
| R8 | 与 R1 同图或单独 3 段路，设置 `railNum`/`railOffset`，让护栏跨 start/center/end |
| T2 | 1–2 段直路，带噪声 flag（1.5/0.85/0 各一例更佳），两侧 terrain |
| B3 | 一排 legacy/composite Building（`baseN/topN/accN`），至少 2 个 origin，便于验证刚体放置与选型 |

## 执行与判定（工装落地后）

```powershell
# 生成 + 截图（非 headless）
$env:BUSDRIVER_PARITY_CASE='docs/parity-cases/R1.json'
$env:BUSDRIVER_PARITY_CAPTURE='recon/parity/cases/R1/godot'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . scenes/dev/ParityCaseTest.tscn

# 几何 dump（headless）
$env:BUSDRIVER_PARITY_DUMP='recon/parity/cases/R1/godot'
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless scenes/dev/ParityCaseTest.tscn
```

判定遵循方案 G1–G6：拓扑/计数/朝向/选择必须完全一致，位置在容差内；缺基准或未取证标 `UNKNOWN`，不得算 PASS。PASS 后把用例 ID + 日期写入 [../parity-checklist.md](../parity-checklist.md) 对应 M1 行的证据列。

## 变更记录

| 日期 | 变更 |
|------|------|
| 2026-11-11 | 初版：目录/命名/manifest 字段与模板、本地资产布局、用户导出清单、首批 R1/R8/T2/B3 建议、执行命令占位（工装尚未实现） |
