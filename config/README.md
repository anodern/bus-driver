# 项目配置覆盖层（`config/`）

本目录是**纯增量**配置：`GameDataMount` 把它作为**最低优先级** VFS 层挂载（base 游戏数据与 `mods/` 优先），
通过 `GamePaths.Vfs` 以游戏相对路径读取。它不会修改 `base/`，也不影响原版 exe 的逻辑。

## 动力系统配置（纯电 / 混动）

- **`powertrain/profiles.json`**：按车辆绑定动力 profile。车辆可以是纯电
  （`battery_electric`）或并联混动（`parallel_hybrid`），参数全部为 SI 单位
  （s、m/s、rad/s、N·m、kW、kWh、°C；SOC 为 0–1 比例；扭矩默认指电机轴）。
  - 绑定键（优先级从高到低）：`vehicle_path`（如 `vehicle/driveable/bydbus1.sii`）→
    `vehicle_unit`（如 `vehicle.bydbus1`）→ `vehicle_stem`（如 `bydbus1`）。
  - 未列出的车辆保持**原版柴油链**；同一 id/绑定键重复是配置错误。
  - 省略的字段保留核心模型标定默认值；`display_name` 会替换自动追加的 `[BEV]`/`[HYBRID]` 名称。
  - 允许 `//` 注释与尾逗号（`System.Text.Json` 宽松模式）。
- **`vehicle/driveable/*.sii`**：可选的增量车辆定义。`bydbus2.sii` 用标准 SII
  （`driveable_vehicle_data` + `engine_data` + `transmission_data`）复用 bydbus 车身，提供
  混动发动机与 6 挡 AMT。

### 当前已配置的车辆

| 车辆 SII | 目录 profile | 动力 | 说明 |
|---|---|---|---|
| `vehicle/driveable/bydbus1.sii` | `bydbus1-bev` | 纯电 | 350 kWh / 250 kW 中央电机、固定 6.2 减速比；原 SII 的 engine/transmission 在装配时被移除 |
| `vehicle/driveable/bydbus2.sii`（本项目增量文件） | `bydbus2-hybrid` | 并联混动 | 120 kWh / 160 kW 电机 + SII 小排量发动机（legacy 标定约 1610 Nm）+ 6 挡 AMT，C0 1200 Nm |
| `vehicle/driveable/bydbus3.sii`（本项目增量文件） | `bydbus3-vvvf` | 纯电（VVVF） | 复用 bydbus 车身；`drive_model=im_vvvf` 平均 V/f 异步电机 + `audio_model=vvvf` 声音后端，参数见 profile 的 `motor.induction` |
| 其他车辆 | 无绑定 | 原版柴油 | 读取路径、标定与原逻辑一致 |

### 选择车辆

- 调试控制台：`vehicle list` 会列出 `config/vehicle/driveable/` 里的车辆；`vehicle bydbus1` /
  `vehicle bydbus2` / `vehicle bydbus3` 直接切换（bydbus1=generic 纯电、bydbus2=混动、
  bydbus3=VVVF 电驱+声音，便于 A/B 预听）。
- 开发场景 `MapDriveTest` / `RouteDriveTest` 通过任务/控制台选择车辆时自动按目录绑定。
- 环境变量 `BUSDRIVER_POWERTRAIN=diesel|bev|hybrid` 可强制覆盖目录绑定（仅调试用；显式传入的
  profile 优先级最高）；声音后端可单独用 `BUSDRIVER_AUDIO_MODEL=generic|vvvf` 强制切换（A/B）。

### 失败行为

- 目录文件缺失：打印一行日志，车辆继续柴油链（与以前完全一致）。
- JSON/SII 非法或 profile 校验失败：打印带 `catalog '<source>': profile '<id>': ...` 的错误，
  该车辆不绑定（回退柴油，但错误显式可见）；若目录有效但运行时 preset 校验失败，加载直接失败，
  绝不静默生成柴油车。

### 注意（SII 语法兼容）

旧版 SII 扫描器用「unit body 花括号前最后一个 `:`」推导类名，**unit 之间的注释会被拼进类名**。
增量 SII 的说明文字必须写在第一个 unit body 内部（行首 `#`），不要写在 `SiiNunit {` 与第一个
unit 之间或两个 unit 之间。`powertrain/profiles.json` 不受此限制（JSON 解析器允许注释）。

实现与完整契约见 `docs/electrified-powertrain-impl.md` §5.8。
