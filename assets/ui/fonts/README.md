# assets/ui/fonts — 内置 SIL OFL 字体

Bus Driver（Godot 版）UI 正文内置字体。两份字体均为 SIL Open Font License 1.1，
可随项目分发；`OFL.txt` 为官方许可原文（含两份字体的版权声明）。

> ⚠️ 不要手工改这些文件，统一由 `tools/fonts/subset_font.py` 重新生成。

## 文件

| 文件 | 用途 | 大小 | sha256 |
|---|---|---|---|
| `NotoSans-Regular.ttf` | 拉丁/拉丁扩展/西里尔/希腊/越南语（`Theme.DefaultFont`） | 250560 bytes (244.7 KiB) | `2ae6e1daff3df81d2208fdbeadad136ccdbf48bc586966de26b468842479b176` |
| `NotoSansSC-Regular.otf` | CJK 子集（`Font.Fallbacks`，wght=400 静态实例） | 1051464 bytes (1.00 MiB) | `7720ddbd43fa76254579490afa8e499d460f967da50f669f19979f58c79dba2e` |
| `OFL.txt` | SIL OFL 1.1 官方原文 + 两份字体版权声明 | 5023 bytes (4.9 KiB) | `4d5ecb46e5981a9c8ef5e0c261ce199ec7d2f6c0b7763887c685f3de54455904` |

两份字体合计 **1302024 bytes (1.24 MiB)**（总体积预算 ≤ 8 MB）。

## 来源与版本（name 表）

| 产物 | 上游来源（jsdelivr 镜像 GitHub，HTTP 200） | name ID 6 / 3 / 5 | 源文件大小 | 源文件 sha256 | 处理 |
|---|---|---|---|---|---|
| `NotoSans-Regular.ttf` | google/fonts ofl/notosans NotoSans[wdth,wght].ttf (VF)<br>`https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosans/NotoSans%5Bwdth,wght%5D.ttf` | `NotoSans-Regular` / `2.015;GOOG;NotoSans-Regular` / `Version 2.015` | 2049096 bytes (1.95 MiB) | `bfb7bb691513f12e734dc346c03a03f784912432d7e3fa8e56efcf906fe86b3d` | instanced (wght=400, wdth=100) → 子集（2851 字符） |
| `NotoSansSC-Regular.otf` | notofonts/noto-cjk Sans/SubsetOTF/SC/NotoSansSC-Regular.otf<br>`https://cdn.jsdelivr.net/gh/notofonts/noto-cjk@main/Sans/SubsetOTF/SC/NotoSansSC-Regular.otf` | `NotoSansSC-Regular` / `2.004;GOOG;NotoSansSC-Regular;ADOBE` / `Version 2.004;hotconv 1.0.118;makeotfexe 2.5.65603` | 8331336 bytes (7.95 MiB) | `faa6c9df652116dde789d351359f3d7e5d2285a2b2a1f04a2d7244df706d5ea9` | static (已是 wght=400) → 子集（4475 字符） |

OFL 原文来源：`https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosans/OFL.txt`、`https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosanssc/OFL.txt`。

## 生成日期

2026-11-10（由 `tools/fonts/subset_font.py` 生成；下载缓存在系统临时目录，不入库）

## 为什么固定 wght=400

- `400` = Regular，与 Godot 引擎默认字体 Noto Sans 及 UI 正文排版一致；
- 上游为可变字体（`NotoSans[wdth,wght].ttf`、NotoSansSC），用 fontTools instancer 固定
  `wght=400`（源有 `wdth` 轴时同时固定 `wdth=100`）得到静态实例，避免 TextServer 在运行期
  对变量轴默认值的解析差异，保证跨平台/截图基线可复现；
- 需要其它字重时应重新生成独立文件，不要改这两份产物。

## 字符集规格

权威字符集：以 i18n CSV（24 个文件） 为权威字符集（UTF-8，逐语言取全部字符；CSV 缺失的语言以 base/script defs 补齐）。i18n CSV 更新后需重新运行 `python tools/fonts/subset_font.py --all --verify`。

CJK 子集（`NotoSansSC-Regular.otf`）请求字符 **4475** 个，构成：

1. **项目实际用字（全部 12 语言）**：1085 个字符（含中文、标点、西里尔等）；
2. **GB2312 一级汉字**：3755 个（0xB0A1–0xD7F9 枚举）；
3. **ASCII 可打印** 95 个 + **全角标点/常用符号**（U+3000–303F、U+FF01–FF5E、U+FFE0–FFE6、
   U+2000–206F、U+20A0–20CF、U+2100–214F、U+2190–21FF 的已分配码位，以及
   ★☆●○■□←→↑↓×÷±°% 等显式符号）。

其中 CJK 统一表意字符 3760 个；Noto Sans SC 实际收录 4225 个请求字符，
其余 250 个拉丁/货币/标点字符由 `NotoSans-Regular.ttf` 覆盖（两字体按
`Theme.DefaultFont` + `Font.Fallbacks` 链式回退）。

`NotoSans-Regular.ttf` 保留区间：ASCII 可打印、Latin-1/Ext-A/Ext-B（U+00A0–024F）、IPA/修饰符
（U+0250–02FF）、组合附加符（U+0300–036F）、希腊（U+0370–03FF）、西里尔
（U+0400–052F）、越南语扩展（U+1E00–1EFF）、通用标点（U+2000–206F）、货币
（U+20A0–20CF）、字母式符号（U+2100–214F）、箭头（U+2190–21FF），外加 12 语言字符集。

### 逐语言字符集（生成时）

| locale | 字符数 | 缺字 |
|---|---:|---:|
| `cs_cz` | 101 | 0 |
| `de_de` | 81 | 0 |
| `en_gb` | 73 | 0 |
| `en_us` | 73 | 0 |
| `es_es` | 89 | 0 |
| `fr_fr` | 90 | 0 |
| `hu_hu` | 90 | 0 |
| `it_it` | 82 | 0 |
| `nl_nl` | 79 | 0 |
| `pl_pl` | 87 | 0 |
| `ru_ru` | 132 | 0 |
| `zh_cn` | 938 | 0 |

> 校验判定按 `NotoSans ∪ NotoSansSC` 回退链，目标 0 缺字。

## 覆盖校验

```bash
python tools/fonts/subset_font.py --verify
```

校验内容：TTFont 可解析、`NotoSans-Regular.ttf` 覆盖 ASCII 可打印 / U+0100–024F / U+0300–03FF /
U+0400–04FF / U+1E00–1EFF / U+20A0–20CF（对已分配码位）、CJK 字符集 100% 命中、
逐语言 0 缺字、抽样字符（ł ż ě ř б у с α β 公交车站 全角标点）。

已知缺口：

- 希腊区 U+03E2–U+03EF 为**科普特字母**，Noto Sans 上游（v2.015）不含，属非本项目语言用字；
- GB2312 二级汉字/生僻字不内置：`AllowSystemFallback = true` 由系统字体兜底（`--font-coverage` 报告）。

## 再生成命令

```bash
# 需要 Python 3.12 + fonttools（实测 4.68）: pip install fonttools
python tools/fonts/subset_font.py --all --verify
```

常用参数：

| 参数 | 说明 |
|---|---|
| `--all` | 生成两份字体 + `OFL.txt` + `README.md` |
| `--verify` | 只校验已有产物（可和 `--all` 同用） |
| `--charset-from DIR` | 权威字符集目录（默认 `i18n`，读 `i18n/ui/*.csv` + `i18n/bus_stops/*.csv`；缺失回退 defs） |
| `--latin-source PATH` / `--sc-source PATH` | 使用本地字体源（跳过下载） |
| `--out-dir DIR` | 产物目录（默认 `assets/ui/fonts`） |
| `--force-download` | 忽略缓存重新下载（报告真实 HTTP 状态） |

下载源经 jsdelivr 镜像 GitHub（`raw.githubusercontent.com` 不可用的环境可用）；
缓存目录：`%TEMP%/busdriver-fonts-cache`（不入库）。

## 许可

- 两份字体均为 **SIL Open Font License 1.1**（`OFL.txt` 为官方原文 + 版权声明），
  允许随项目分发、嵌入、子集化；保留版权与许可声明，不得单独售卖字体。
- 未修改 name 表（字体名仍为 `Noto Sans` / `Noto Sans SC`），子集化属于 OFL 允许的修改；
  OFL 的 Reserved Font Name 条款不适用于本项目对字体的内部分发（未使用保留名发布衍生字体文件）。
- Godot 侧由 `UiThemeFactory` 以 `FileAccess` 原始字节载入 `FontFile.Data`，
  `Theme.DefaultFont = NotoSans-Regular.ttf`，`Font.Fallbacks = [NotoSansSC-Regular.otf]`，
  `AllowSystemFallback = true` 兜底罕见字/emoji。
