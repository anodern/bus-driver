# 验收记录（验证 Bot 维护）

本文件只记录**实跑证据**：谁跑的、在哪个 commit、什么命令、PASS/FAIL 与关键数字。
结论口径以本文为准；过期数据请新增小节覆盖，不要改写历史小节。

约定：

- 构建/命令均在仓库根 `D:\Code\Godot\bus-driver` 执行，Godot 一律用
  `D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe --path . --headless --fixed-fps 60`。
- 跑 `--vfs-mount-tests` / `--mods-tests` 前必须先 unset `BUS_DRIVER_ETS2` / `BUS_DRIVER_ETS2_EXTRA`。
- 逐次日志落在仓库根 `.verify-before/`、`.verify-after/`（`*.log` 已 gitignore，不进工作树）。

---

## 2026-11-27 before 基线（HEAD `1b90170`）

场景：玩法 M3/M4 收口 + 车辆后视镜两条线开工前的干净基线。
基线状态：`git status --short` 为空；无并行 dotnet/Godot 进程。

| 检查 | 命令 / 入口 | 结果 | 关键数字 |
|------|-------------|------|----------|
| C# 构建 | `dotnet build "Bus Driver.csproj" --nologo` | PASS（exit 0） | 0 error / 500 warning，10.34 s（nullable/CA 既有警告） |
| 核心 smoke | `dotnet run --project tools/BusDriver.Smoke` | PASS（exit 0） | MissionData 226 / RouteSession 91 / Scoring 463 / Save 94，failures=0 |
| 动力学 | `VehicleDynamicsTest.tscn` | PASS 14/14（exit 0） | T2 11.67 s、107.1 m / T3 16.59 m / T7 蠕行 1.729 m/s / T9 锁止 22.4 km/h 1 挡 / T10 ratio 0.990 / T11 min yaw −0.0079 / T13 20.1 mm、5.3 mrad / T14 1.37°、0.051、1.06° |
| 车辆功能 | `VehicleSystemsTest.tscn` | PASS（exit 0） | 65 checks |
| 线路驾驶 | `BUSDRIVER_ROUTE_SELFTEST=1` + `RouteDriveTest.tscn` | PASS（exit 0） | 66 条 self-test 行；schoolbus2 总分 2140（乘客 1000 + 准点 740 + 驾驶 400）；energy 存档 round-trip OK（315.586 kWh / SOC 0.90167） |
| 游戏内 HUD | `BUSDRIVER_UI_HUD_SELFTEST=1` + `UiGameHudTest.tscn` | PASS（exit 0） | 45 checks |
| 结算覆盖层 | `BUSDRIVER_UI_RESULT_SELFTEST=1` + `UiResultPreview.tscn` | PASS（exit 0） | 84 checks |

**已知噪声（基线即有，不随本轮判定）**：

- `RouteDriveTest` 打印 PASS 之后退出期仍报 RID / ObjectDB / 资源泄漏：59 个 `DummyTexture` RID、122 个 `Instance` RID、811 ObjectDB 实例、11 个 resources still in use；exit 0。
- `RouteDriveTest` 加载期一条 `ERROR: [fs] Unable to open file ... vehicle/driveable/XMQ6127/Default Material.dif_spec.add.env.mat`（缺失材质，走兜底，不影响 PASS）。
- `RouteDriveTest` 自检把存档写到仓库 `save\selftest\`（`BUSDRIVER_SAVE_DIR` 未生效），该目录已 gitignore。
- `VehicleDynamicsTest` 中唯一大小写不敏感的 “error” 命中是字段名 `steer_expected_error`，无引擎 ERROR。

日志：`.verify-before/{VehicleDynamicsTest,VehicleSystemsTest,RouteDriveTest,UiGameHudTest,UiResultPreview}.log`、`.verify-before-smoke.log`。

---

## after 对比（待两条线合流后填写）

同一组命令在合流 commit 上复跑，与上表逐项对比；差异列写清“变好/变坏/仅波动”，
任何 FAIL 或关键数字越界都单独列出并交回对应 Bot。

---

## 2026-11-29 非目标站橙色停车区修复

场景：用户反馈「任务所属的站点在非下一站时也显示停车区域」。根因是 `bus_stop.def` 站牌解析在
def 没有 inactive 站牌时回退到 active 路径（`NOPLATE-*` / `A_invisible-route-*` 只有 active），
区块流生成站点时即挂上橙色 `ground_sign_road_active.pmd`；离站/任务完成后又挂回。

| 检查 | 命令 / 入口 | 结果 | 关键数字 |
|------|-------------|------|----------|
| C# 构建 | `dotnet build "Bus Driver.csproj" --nologo` | PASS（exit 0） | 0 error / 500 warning，8.77 s |
| 任务数据管线 | `--mission-tests` | PASS（exit 0） | checks=232（新增 plate variants 6 项），failures=0 |
| 线路驾驶 schoolbus2 | `BUSDRIVER_ROUTE_SELFTEST=1` + `RouteDriveTest.tscn` | PASS（exit 0） | 总分 2140；目标站 `ground_sign_road_active.pmd`，终点 model26 完成后 `active=False plate=''` |
| 线路驾驶 long1 | `BUSDRIVER_ROUTE_MISSION=long1 BUSDRIVER_TRAFFIC=0 BUSDRIVER_ROUTE_SELFTEST=1` + `RouteDriveTest.tscn` | PASS（exit 0） | 4 站；NOPLATE-hotel 到站时 active，任务完成后 `active=False plate=''` |

已知噪声：与 2026-11-27 基线一致（退出期 RID / ObjectDB 泄漏告警，exit 0；XMQ6127 缺失材质兜底）。
日志：`%TEMP%\route_selftest_schoolbus2.log`、`%TEMP%\route_selftest_long1.log`（本次会话临时目录，不入库）。
