# 第三方组件与参考来源

本文件列出 **Bus Driver (Godot)** 仓库中包含、链接或参考的第三方软件与资料。  
本仓库自身以 [GPL-2.0-or-later](LICENSE) 发布；下文各组件仍受其原始许可证约束。

**最后更新：** 2026-10-24（同步当前引擎与 .NET 版本）

---

## 摘要

| 名称 | 关系 | 许可证 | 是否随仓库分发 |
|------|------|--------|----------------|
| [SimpleJSON](#simplejson) | 源码内嵌 | MIT | 是（`src/third_party/SimpleJSON/`） |
| [Godot Engine](#godot-engine) | 运行时引擎 | MIT | 否 |
| [Jolt Physics](#jolt-physics) | Godot 物理后端 | zlib | 否 |
| [.NET / Godot.NET.Sdk](#net-运行时) | 构建与运行时 | MIT 等 | 否 |
| [TruckLib](#trucklib-算法参考) | 算法与设计参考 | GPL-2.0 | 否 |
| [ConverterPIX](#converterpix-格式参考) | 二进制布局参考 | LGPL-3.0 | 否 |
| [Bus Driver 游戏数据](#游戏数据) | 用户自备资源 | 商业/EULA | 否 |

---

## 游戏数据

本仓库 **不包含** SCS Software 的 *Bus Driver (2007)* 游戏资产（`base/`、`base.scs`、贴图、模型、地图等）。

- 用户须从合法渠道获得原版数据，并自行放置于 `base/` 或通过 `BUS_DRIVER_BASE` 挂载。
- 发布本引擎代码时 **不得** 捆绑或再分发商业游戏数据。
- 本项目的文件格式解析器仅用于读取用户已合法拥有的数据，不构成对 SCS 商标或版权的授权。

---

## 内嵌第三方代码

### SimpleJSON

| 项 | 内容 |
|----|------|
| 作者 | Markus Göbel (Bunny83) |
| 许可证 | [MIT License](https://opensource.org/licenses/MIT) |
| 主页 | https://github.com/Bunny83/SimpleJSON |
| 本仓库路径 | `src/third_party/SimpleJSON/` |
| 说明 | 自 Unity 移植工程复制；`SimpleJSONUnity.cs` 已从主工程编译中排除。源码文件头部保留原 MIT 版权声明。 |

---

## 运行时与构建依赖

以下组件 **不** 以源码形式包含在本仓库中；用户构建或运行时需自行安装。

### Godot Engine

| 项 | 内容 |
|----|------|
| 版本 | 4.8 beta1（`project.godot` 标记 4.8；主工程 SDK 为 4.8.0-beta.1） |
| 许可证 | [MIT License](https://github.com/godotengine/godot/blob/master/LICENSE.txt) |
| 主页 | https://godotengine.org/ |

Godot 以 MIT 发布，与 GPL-2.0 兼容。导出游戏时须遵守 Godot 及其依赖的许可条款。

### Jolt Physics

| 项 | 内容 |
|----|------|
| 关系 | Godot 4.x 可选 3D 物理后端（`project.godot` → `3d/physics_engine="Jolt Physics"`） |
| 许可证 | [zlib License](https://github.com/godotengine/godot-jolt/blob/master/LICENSE.txt) |
| 主页 | https://github.com/godotengine/godot-jolt |

### .NET 运行时

| 项 | 内容 |
|----|------|
| 目标框架 | 主工程、`tools/BusDriver.Smoke`、`tools/BusDriver.MaterialCheck` 统一为 .NET 10.0（`net10.0`），不再维护 .NET 8 兼容 |
| SDK | 主工程 `Godot.NET.Sdk/4.8.0-beta.1`；独立工具使用 `Microsoft.NET.Sdk` |
| NuGet | `System.Text.Encoding.CodePages` 10.0.0（各工程统一） |
| 许可证 | .NET 运行时与上述包均为 MIT（见 [dotnet/runtime](https://github.com/dotnet/runtime)） |

---

## 算法与设计参考

以下项目 **未** 以子模块、NuGet 包或复制粘贴方式纳入本仓库。  
本仓库对其中算法/布局的再实现为独立编写，并在适用处针对 *Bus Driver (2007)* 格式做了验证与调整。

> **说明：** 仅阅读公开文档或源码以理解算法，并自行重写，通常不构成对参考项目的衍生作品；  
> 但若将来 **直接复制** 某项目的源码或 **链接** 其库，须遵守该项目的许可证（例如 GPL 的传染性）。

### TruckLib（算法参考）

| 项 | 内容                                                                                                          |
|----|-------------------------------------------------------------------------------------------------------------|
| 作者 | sk-zk 等                                                                                                     |
| 许可证 | [GPL-2.0](https://github.com/sk-zk/TruckLib/blob/master/LICENSE)                                            |
| 主页 | https://github.com/sk-zk/TruckLib                                                                           |
| 本仓库关系 | 算法与设计参考，未引用 NuGet 包，未复制源码                                                                                   |
| 格式差异 | TruckLib 面向 ETS2/ATS 地图格式；本仓库目标为 **Bus Driver (2007)**，字节布局与标志位不一一对应，实现须以原版二进制为准 |

TruckLib 自身还参考了 [ConverterPIX](#converterpix-格式参考)、[SCS Blender Tools](https://github.com/SCSSoftware/BlenderTools/)（GPL-2.0）、[SII_Decrypt](https://github.com/TheLazyTomcat/SII_Decrypt) 等项目；本仓库通过 TruckLib 文档间接了解部分格式细节，但未包含上述项目的代码。

### ConverterPIX（格式参考）

| 项 | 内容 |
|----|------|
| 作者 | Michał Wójtowicz (mwl4) |
| 许可证 | [LGPL-3.0](https://github.com/mwl4/ConverterPIX) |
| 本仓库关系 | 部分二进制结构注释参考其头文件布局（如 `src/core/fs/PmcFile.cs` 中的 `pmc_header_t`）；无代码复制 |
| 说明 | LGPL 适用于库本身；独立重写解析逻辑且不链接 ConverterPIX 可执行文件/库时，通常无需将本仓库改为 LGPL |

---

## GPL 与 Godot 联动说明

- 本仓库以 **GPL-2.0-or-later** 发布（见 [LICENSE](LICENSE)）。
- Godot Engine（MIT）作为外部引擎运行本项目的场景与脚本；常见做法是：**仅 GPL 发布本仓库源码与导出的游戏逻辑**，Godot 以独立组件形式由用户获取。
- 若使用 Godot 导出模板分发可执行文件，请在发布说明中注明 Godot 与 Jolt 的版权及许可证，并指向其官方许可全文。

---

## 更新本文件的时机

在以下情况请更新 `THIRD_PARTY.md`（必要时同步修改 [LICENSE](LICENSE)）：

1. 向 `src/third_party/` 新增或删除内嵌代码
2. 添加 NuGet / 子模块 / 复制粘贴的外部源码
3. 从「参考实现」变为「直接复用」TruckLib 或其他 GPL 项目代码
4. 更换引擎、物理后端或主要构建依赖

---

## 免责声明

本文件旨在帮助贡献者与使用者了解许可与归属，**不构成法律意见**。  
对许可证有疑问时，请咨询专业法律顾问。
