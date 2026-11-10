#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""subset_font.py — 生成 / 校验 Bus Driver 内置 SIL OFL Noto 字体子集。

产物（默认写入 assets/ui/fonts/）：
  NotoSans-Regular.ttf     Noto Sans（Latin / Latin-Ext / Greek / Cyrillic / Vietnamese）
  NotoSansSC-Regular.otf   Noto Sans SC wght=400 子集（项目实际用字 + GB2312 一级 + 全角标点/ASCII）
  OFL.txt                  两份字体的 SIL Open Font License 1.1 官方原文 + 版权声明
  README.md                来源 / 版本 / 生成日期 / 字符集规格 / 体积 / sha256 / 再生成命令 / 许可

设计要点：
  * 可重复执行：下载源缓存于系统临时目录（%TEMP%/busdriver-fonts-cache），不进仓库；
  * 变量字体先 instancer 固定 wght=400（若有 wdth 轴固定 100）得到静态实例；
  * 再用 fontTools.subset 按字符集裁剪，保留 name 表与全部 layout 特性；
  * 写出后重新用 fontTools 打开，校验可解析、cmap 覆盖与抽样字符；
  * --charset-from 指向 i18n 目录时以 i18n/ui/*.csv + i18n/bus_stops/*.csv 为权威字符集；
    目录/CSV 尚未生成时回退逐语言解码 base/script/<locale>/local.def + local_bus_stop.def
    （zh_cn=GB18030/GBK，ru_ru=cp1251，cs/hu/pl=cp1250，其余=cp1252），并在输出与 README 中注明
    “CSV 生成后需复跑”。

用法示例：
  python tools/fonts/subset_font.py --all
  python tools/fonts/subset_font.py --all --verify
  python tools/fonts/subset_font.py --verify                 # 只校验已有产物
  python tools/fonts/subset_font.py --all --force-download   # 忽略缓存重下（报告真实 HTTP 状态）
  python tools/fonts/subset_font.py --latin-source X.ttf --sc-source Y.otf --out-dir assets/ui/fonts
"""

from __future__ import annotations

import argparse
import datetime
import hashlib
import os
import sys
import tempfile
import time
import unicodedata
import urllib.error
import urllib.request
from pathlib import Path

try:  # Windows 控制台默认代码页可能不是 UTF-8
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:  # pragma: no cover - 非 TTY / 老 Python
    pass

from fontTools.ttLib import TTFont  # noqa: E402
from fontTools.subset import Options, Subsetter  # noqa: E402
from fontTools.varLib.instancer import instantiateVariableFont  # noqa: E402

# --------------------------------------------------------------------------- #
# 常量
# --------------------------------------------------------------------------- #

SCRIPT_PATH = Path(__file__).resolve()
PROJECT_ROOT = SCRIPT_PATH.parents[2]          # tools/fonts/subset_font.py -> 仓库根
DEFAULT_OUT_DIR = PROJECT_ROOT / "assets" / "ui" / "fonts"
DEFAULT_CHARSET_FROM = PROJECT_ROOT / "i18n"

WEIGHT = 400        # Regular
WIDTH = 100         # Normal（仅当源字体有 wdth 轴）
MAX_TOTAL_BYTES = 8 * 1024 * 1024   # 两份字体总体积预算 ≤ 8 MB

LOCALES = [
    "cs_cz", "de_de", "en_gb", "en_us", "es_es", "fr_fr",
    "hu_hu", "it_it", "nl_nl", "pl_pl", "ru_ru", "zh_cn",
]

# 各语言 local.def 的编码（实测；键 = 目录名）
DEF_ENCODINGS = {
    "zh_cn": ["gb18030", "gbk"],
    "ru_ru": ["cp1251"],
    "cs_cz": ["cp1250"],
    "hu_hu": ["cp1250"],
    "pl_pl": ["cp1250"],
    "de_de": ["cp1252"],
    "en_gb": ["cp1252"],
    "en_us": ["cp1252"],
    "es_es": ["cp1252"],
    "fr_fr": ["cp1252"],
    "it_it": ["cp1252"],
    "nl_nl": ["cp1252"],
}

# 字体下载源：jsdelivr 镜像 GitHub（raw.githubusercontent.com 在本环境不可用）
LATIN_SOURCES = [
    {
        "label": "google/fonts ofl/notosans NotoSans[wdth,wght].ttf (VF)",
        "url": "https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosans/NotoSans%5Bwdth,wght%5D.ttf",
        "filename": "notosans-vf.ttf",
    },
]

SC_SOURCES = [
    {
        "label": "notofonts/noto-cjk Sans/SubsetOTF/SC/NotoSansSC-Regular.otf",
        "url": "https://cdn.jsdelivr.net/gh/notofonts/noto-cjk@main/Sans/SubsetOTF/SC/NotoSansSC-Regular.otf",
        "filename": "notosanssc-regular.otf",
    },
    {
        "label": "google/fonts ofl/notosanssc NotoSansSC[wght].ttf (VF)",
        "url": "https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosanssc/NotoSansSC%5Bwght%5D.ttf",
        "filename": "notosanssc-vf.ttf",
    },
]

# 本地兜底（仅当下载全部失败时使用；许可为 SIL OFL，README 会记录）
LOCAL_SC_FALLBACK = Path("C:/Windows/Fonts/NotoSansSC-VF.ttf")

OFL_SOURCES = [
    {
        "label": "Noto Sans (Latin/Greek/Cyrillic)",
        "url": "https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosans/OFL.txt",
        "filename": "ofl-notosans.txt",
    },
    {
        "label": "Noto Sans SC",
        "url": "https://cdn.jsdelivr.net/gh/google/fonts@main/ofl/notosanssc/OFL.txt",
        "filename": "ofl-notosanssc.txt",
    },
]

# 覆盖校验要求：这些 Unicode 区间必须（对已分配码位）由 NotoSans-Regular.ttf 覆盖
REQUIRED_RANGES = [
    (0x0020, 0x007E, "ASCII printable"),
    (0x0100, 0x024F, "Latin Ext-A/Ext-B"),
    (0x0300, 0x03FF, "Combining Diacritics + Greek"),
    (0x0400, 0x04FF, "Cyrillic"),
    (0x1E00, 0x1EFF, "Latin Extended Additional (Vietnamese)"),
    (0x20A0, 0x20CF, "Currency Symbols"),
]

# Noto Sans 上游不含希腊区内的科普特字母（U+03E2–U+03EF），校验时显式豁免
GREEK_COPTIC_GAP = set(range(0x03E2, 0x03F0))

# 全角标点 / 常用符号：SC 字体与 Latin 字体都要尽量覆盖
FULLWIDTH_AND_SYMBOL_BLOCKS = [
    (0x3000, 0x303F),   # CJK Symbols and Punctuation
    (0xFF01, 0xFF5E),   # Fullwidth ASCII
    (0xFFE0, 0xFFE6),   # Fullwidth signs
    (0x2000, 0x206F),   # General Punctuation
    (0x20A0, 0x20CF),   # Currency Symbols
    (0x2100, 0x214F),   # Letterlike Symbols（№ ™ ℃ …）
    (0x2190, 0x21FF),   # Arrows（← → ↑ ↓）
]
EXPLICIT_SYMBOLS = (
    "★☆●○■□◢◣◤◥▲△▼▽◆◇"
    "←→↑↓↔↕⇐⇒⇑⇓"
    "×÷±°%‰‱№™©®℃€£¥₽"
    "·—…–―“”‘’‚„"
    "、。，！？；：（）《》【】『』「」〔〕〈〉〖〗"
    "％＃＠＆＊＋－／＝＜＞［］｛｝｜～￥＄＾＿｀"
)

# Latin 字体保留区间（子集时保留这些区间的全部 cmap 字形，外加语言字符集）
LATIN_KEEP_RANGES = [
    (0x0020, 0x007E),
    (0x00A0, 0x024F),
    (0x0250, 0x02FF),
    (0x0300, 0x036F),
    (0x0370, 0x03FF),
    (0x0400, 0x052F),
    (0x1E00, 0x1EFF),
    (0x2000, 0x206F),
    (0x20A0, 0x20CF),
    (0x2100, 0x214F),
    (0x2190, 0x21FF),
]

OUT_LATIN = "NotoSans-Regular.ttf"
OUT_SC = "NotoSansSC-Regular.otf"


# --------------------------------------------------------------------------- #
# 小工具
# --------------------------------------------------------------------------- #

def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def human_size(n: int) -> str:
    if n >= 1024 * 1024:
        return f"{n} bytes ({n / 1024 / 1024:.2f} MiB)"
    return f"{n} bytes ({n / 1024:.1f} KiB)"


def is_assigned(cp: int) -> bool:
    return unicodedata.category(chr(cp)) not in ("Cn", "Co", "Cs")


def assigned_range(a: int, b: int) -> set[str]:
    return {chr(cp) for cp in range(a, b + 1) if is_assigned(cp)}


def printable(chars) -> set[str]:
    out = set()
    for c in chars:
        if not c or not c.isprintable():
            continue
        if unicodedata.category(c).startswith("C"):
            continue
        out.add(c)
    return out


def cache_dir_default() -> Path:
    return Path(tempfile.gettempdir()) / "busdriver-fonts-cache"


def log(msg: str = "") -> None:
    print(msg, flush=True)


def print_kv(label: str, value: str) -> None:
    print(f"  {label:<22} {value}")


# --------------------------------------------------------------------------- #
# 下载 / 源解析
# --------------------------------------------------------------------------- #

def download(url: str, dest: Path, force: bool = False) -> dict:
    """下载到缓存；返回 {status, http, bytes, sha256, url}。失败抛 RuntimeError。"""
    dest.parent.mkdir(parents=True, exist_ok=True)
    if dest.exists() and dest.stat().st_size > 0 and not force:
        return {
            "status": "cache",
            "http": "cached",
            "bytes": dest.stat().st_size,
            "sha256": sha256_file(dest),
            "url": url,
        }
    req = urllib.request.Request(
        url,
        headers={"User-Agent": "bus-driver-subset-font/1.0 (+Godot project font pipeline)"},
    )
    try:
        with urllib.request.urlopen(req, timeout=300) as resp:
            status = getattr(resp, "status", resp.getcode())
            data = resp.read()
    except (urllib.error.URLError, urllib.error.HTTPError, OSError) as exc:
        raise RuntimeError(f"下载失败 {url}: {exc}") from exc
    if status != 200 or not data:
        raise RuntimeError(f"下载失败 {url}: HTTP {status}, {len(data)} bytes")
    tmp = dest.with_name(dest.name + ".part")
    tmp.write_bytes(data)
    os.replace(tmp, dest)
    return {
        "status": "downloaded",
        "http": status,
        "bytes": len(data),
        "sha256": sha256_file(dest),
        "url": url,
    }


def font_magic_ok(path: Path) -> bool:
    try:
        head = path.read_bytes()[:4]
    except OSError:
        return False
    return head in (b"\x00\x01\x00\x00", b"OTTO", b"true", b"ttcf", b"wOFF", b"wOF2")


def resolve_font_source(kind: str, sources: list[dict], cache_dir: Path,
                        explicit: str | None, force: bool) -> tuple[Path, dict]:
    """解析字体源：显式路径 > 缓存/下载 > 本地兜底（仅 SC）。
    返回 (path, info)，info 含 label/url/http/bytes/sha256。
    """
    if explicit:
        p = Path(explicit).expanduser()
        if not p.exists():
            raise RuntimeError(f"--{kind}-source 不存在: {p}")
        if not font_magic_ok(p):
            raise RuntimeError(f"--{kind}-source 不是可识别的字体文件: {p}")
        return p, {
            "label": "local file (--%s-source)" % kind,
            "url": str(p),
            "http": "-",
            "bytes": p.stat().st_size,
            "sha256": sha256_file(p),
        }

    errors = []
    for src in sources:
        dest = cache_dir / src["filename"]
        try:
            info = download(src["url"], dest, force=force)
        except RuntimeError as exc:
            errors.append(str(exc))
            log(f"  [WARN] {src['label']}: {exc}")
            continue
        if not font_magic_ok(dest):
            errors.append(f"{src['label']}: 下载内容不是字体文件")
            log(f"  [WARN] {src['label']}: 下载内容不是字体文件")
            continue
        try:  # 能打开才算成功
            TTFont(dest, lazy=True).close()
        except Exception as exc:  # noqa: BLE001
            errors.append(f"{src['label']}: TTFont 打不开 ({exc})")
            log(f"  [WARN] {src['label']}: TTFont 打不开 ({exc})")
            continue
        info.update(label=src["label"])
        return dest, info

    if kind == "sc" and LOCAL_SC_FALLBACK.exists() and font_magic_ok(LOCAL_SC_FALLBACK):
        info = {
            "label": "local system font (fallback)",
            "url": str(LOCAL_SC_FALLBACK),
            "http": "-",
            "bytes": LOCAL_SC_FALLBACK.stat().st_size,
            "sha256": sha256_file(LOCAL_SC_FALLBACK),
        }
        log(f"  [WARN] 字体下载全部失败，回退本地系统字体 {LOCAL_SC_FALLBACK}（SIL OFL，来源见 README）")
        return LOCAL_SC_FALLBACK, info

    raise RuntimeError(f"{kind} 字体源全部不可用：\n  " + "\n  ".join(errors))


# --------------------------------------------------------------------------- #
# 字符集
# --------------------------------------------------------------------------- #

def decode_def_file(path: Path, locale: str) -> tuple[str, str]:
    """解码 base/script/<locale>/local*.def；返回 (text, encoding)。"""
    raw = path.read_bytes()
    candidates: list[str] = []
    for enc in DEF_ENCODINGS.get(locale, []) + ["utf-8", "cp1252"]:
        if enc not in candidates:
            candidates.append(enc)
    for enc in candidates:
        try:
            text = raw.decode(enc)
        except UnicodeDecodeError:
            continue
        if "\ufffd" not in text:
            return text, enc
    return raw.decode("latin-1"), "latin-1"


def charsets_from_defs(root: Path) -> tuple[dict[str, set[str]], dict[str, str]]:
    """回退方案：逐语言解码 local.def + local_bus_stop.def。"""
    per: dict[str, set[str]] = {}
    enc_used: dict[str, str] = {}
    for locale in LOCALES:
        chars: set[str] = set()
        encs: list[str] = []
        for fname in ("local.def", "local_bus_stop.def"):
            p = root / "base" / "script" / locale / fname
            if not p.exists():
                continue
            text, enc = decode_def_file(p, locale)
            chars |= set(text)
            encs.append(f"{fname}:{enc}")
        per[locale] = printable(chars)
        enc_used[locale] = ", ".join(encs) if encs else "-"
    return per, enc_used


def read_csv_chars(path: Path) -> set[str]:
    try:
        text = path.read_text(encoding="utf-8-sig")
    except UnicodeDecodeError:
        text = path.read_text(encoding="gb18030")
    return printable(set(text))


def charsets_from_csv(charset_dir: Path) -> tuple[dict[str, set[str]], list[Path]]:
    """权威字符集：i18n/ui/*.csv + i18n/bus_stops/*.csv。

    `_raw/`（原始抽取）与 `_reports/` 属工具中间产物，不计入字符集。
    """
    files: list[Path] = []
    for sub in ("ui", "bus_stops"):
        d = charset_dir / sub
        if d.is_dir():
            files.extend(sorted(d.glob("*.csv")))
    if not files:
        return {}, []
    per: dict[str, set[str]] = {}
    for p in files:
        per.setdefault(p.stem, set()).update(read_csv_chars(p))
    return per, files


def gb2312_level1() -> set[str]:
    """GB2312 一级汉字 3755 个：0xB0A1–0xD7F9。"""
    chars: set[str] = set()
    for b1 in range(0xB0, 0xD8):
        for b2 in range(0xA1, 0xFF):
            try:
                chars.add(bytes((b1, b2)).decode("gb2312"))
            except UnicodeDecodeError:
                continue
    if len(chars) != 3755:  # pragma: no cover - 防御
        raise RuntimeError(f"GB2312 一级汉字枚举异常: {len(chars)} != 3755")
    return chars


def build_charsets(charset_from: Path) -> dict:
    """构建 CJK / Latin 字符集与逐语言统计。

    返回 dict:
      cjk_chars, latin_keep, per_locale, source_mode('csv'|'defs'), source_files,
      enc_used, csv_note
    """
    csv_per, csv_files = charsets_from_csv(charset_from) if charset_from.exists() else ({}, [])
    defs_per, enc_used = charsets_from_defs(PROJECT_ROOT)

    if csv_files:
        source_mode = "csv"
        per: dict[str, set[str]] = {}
        for locale in LOCALES:
            per[locale] = set(csv_per.get(locale, set()))
        for locale in LOCALES:  # CSV 缺失的语言用 defs 补齐并注明
            if not per[locale]:
                per[locale] = set(defs_per[locale])
        all_lang = set().union(*per.values())
        source_files = [str(p.relative_to(PROJECT_ROOT)) if p.is_relative_to(PROJECT_ROOT) else str(p)
                        for p in csv_files]
        csv_note = f"i18n CSV（{len(csv_files)} 个文件）"
    else:
        source_mode = "defs"
        per = {k: set(v) for k, v in defs_per.items()}
        all_lang = set().union(*per.values())
        source_files = [f"base/script/{loc}/local.def(+local_bus_stop.def)" for loc in LOCALES]
        csv_note = "base/script/*/local.def（i18n/*.csv 尚未生成，CSV 生成后需复跑）"

    ascii_printable = set(chr(c) for c in range(0x20, 0x7F))
    block_chars: set[str] = set()
    for a, b in FULLWIDTH_AND_SYMBOL_BLOCKS:
        block_chars |= assigned_range(a, b)
    block_chars |= {c for c in EXPLICIT_SYMBOLS if is_assigned(ord(c))}
    block_chars = printable(block_chars)

    cjk_chars = printable(
        set(all_lang) | gb2312_level1() | ascii_printable | block_chars
    )

    latin_keep = set(ascii_printable) | set(all_lang) | block_chars
    for a, b in LATIN_KEEP_RANGES:
        latin_keep |= assigned_range(a, b)
    latin_keep = printable(latin_keep)

    return {
        "cjk_chars": cjk_chars,
        "latin_keep": latin_keep,
        "per_locale": per,
        "source_mode": source_mode,
        "source_files": source_files,
        "enc_used": enc_used,
        "csv_note": csv_note,
        "gb2312": gb2312_level1(),
        "block_chars": block_chars,
    }


# --------------------------------------------------------------------------- #
# 字体构建
# --------------------------------------------------------------------------- #

def open_font(path: Path) -> TTFont:
    try:
        return TTFont(str(path))
    except Exception as exc:  # noqa: BLE001
        raise RuntimeError(f"无法解析字体 {path}: {exc}") from exc


def name_value(font: TTFont, name_id: int) -> str:
    try:
        rec = font["name"].getDebugName(name_id)
    except Exception:  # noqa: BLE001
        rec = None
    return rec or "-"


def pin_to_regular(font: TTFont) -> tuple[TTFont, str]:
    """固定 wght=400 / wdth=100，返回静态实例。"""
    if "fvar" not in font:
        weight = font["OS/2"].usWeightClass if "OS/2" in font else 400
        if weight != WEIGHT:  # pragma: no cover - 防御
            raise RuntimeError(f"静态字体字重 {weight} != {WEIGHT}")
        return font, "static (已是 wght=400)"

    axes = {a.axisTag for a in font["fvar"].axes}
    loc: dict[str, float] = {}
    if "wght" in axes:
        loc["wght"] = WEIGHT
    if "wdth" in axes:
        loc["wdth"] = WIDTH
    if not loc:  # pragma: no cover - 防御
        raise RuntimeError(f"变量字体没有可固定的 wght/wdth 轴: {sorted(axes)}")
    font = instantiateVariableFont(font, loc, inplace=False, updateFontNames=False)
    fixed = ", ".join(f"{k}={v:g}" for k, v in loc.items())
    return font, f"instanced ({fixed})"


def subset_to_charset(font: TTFont, chars: set[str]) -> int:
    """按字符集子集化；返回请求字符数。"""
    opts = Options()
    opts.name_IDs = ["*"]          # 保留完整 name 表（版本 / 商标 / OFL 信息）
    opts.name_languages = ["*"]
    opts.name_legacy = True
    opts.layout_features = ["*"]   # 保留 GSUB/GPOS 特性（连写、变体、CJK vert…）
    opts.glyph_names = False
    opts.notdef_outline = True
    opts.recommended_glyphs = True
    opts.legacy_kern = True
    subsetter = Subsetter(options=opts)
    subsetter.populate(unicodes=sorted({ord(c) for c in chars if ord(c) > 0}))
    subsetter.subset(font)
    return len(chars)


def save_deterministic(font: TTFont, out: Path) -> None:
    """确定性写出：不刷新 head.modified，同源同参数重复运行得到同一字节串。"""
    font.recalcTimestamp = False
    font.flavor = None
    font.save(str(out))


def sanity_reopen(out: Path) -> tuple[int, int, str]:
    """写出后用 fontTools 重新打开，确认可解析、cmap/glyph/name 非空。"""
    f = TTFont(str(out), lazy=False)
    try:
        cmap = f.getBestCmap() or {}
        glyphs = len(f.getGlyphOrder())
        name6 = name_value(f, 6) or "-"
        if not cmap:
            raise RuntimeError(f"{out.name}: cmap 为空")
        if glyphs <= 1:
            raise RuntimeError(f"{out.name}: glyph 数异常 {glyphs}")
        if not f["name"].getDebugName(1):
            raise RuntimeError(f"{out.name}: 缺少 name ID1")
        return len(cmap), glyphs, name6
    finally:
        f.close()


def build_latin(latin_src: Path, out_dir: Path, charset: dict) -> dict:
    log("\n== 生成 NotoSans-Regular.ttf")
    font = open_font(latin_src)
    font, mode = pin_to_regular(font)
    req = subset_to_charset(font, charset["latin_keep"])
    out = out_dir / OUT_LATIN
    out_dir.mkdir(parents=True, exist_ok=True)
    save_deterministic(font, out)
    cmap_n, glyph_n, name6 = sanity_reopen(out)
    font.close()
    log(f"  源: {latin_src}")
    log(f"  处理: {mode}, 请求字符 {len(charset['latin_keep'])}（subtree {req}）")
    log(f"  重开校验: 可解析, cmap={cmap_n}, glyphs={glyph_n}, name ID6={name6}, {out.stat().st_size} bytes")
    return {
        "path": out,
        "mode": mode,
        "requested": len(charset["latin_keep"]),
    }


def build_sc(sc_src: Path, out_dir: Path, charset: dict) -> dict:
    log("\n== 生成 NotoSansSC-Regular.otf")
    font = open_font(sc_src)
    font, mode = pin_to_regular(font)
    req = subset_to_charset(font, charset["cjk_chars"])
    out = out_dir / OUT_SC
    out_dir.mkdir(parents=True, exist_ok=True)
    save_deterministic(font, out)
    cmap_n, glyph_n, name6 = sanity_reopen(out)
    font.close()
    log(f"  源: {sc_src}")
    log(f"  处理: {mode}, 请求字符 {len(charset['cjk_chars'])}（subtree {req}）")
    log(f"  重开校验: 可解析, cmap={cmap_n}, glyphs={glyph_n}, name ID6={name6}, {out.stat().st_size} bytes")
    return {
        "path": out,
        "mode": mode,
        "requested": len(charset["cjk_chars"]),
    }


# --------------------------------------------------------------------------- #
# OFL.txt
# --------------------------------------------------------------------------- #

def write_ofl(out_dir: Path, cache_dir: Path, force: bool) -> dict:
    log("\n== 生成 OFL.txt")
    entries: list[dict] = []
    bodies: list[str] = []
    for src in OFL_SOURCES:
        dest = cache_dir / src["filename"]
        info = download(src["url"], dest, force=force)
        text = dest.read_text(encoding="utf-8", errors="replace")
        # 保留官方原文逐行内容（含行尾空白），仅做换行归一化，避免"手写错版"
        lines = text.replace("\r\n", "\n").split("\n")
        copyright_line = ""
        for ln in lines:
            if ln.strip():
                copyright_line = ln.strip()
                break
        body_start = None
        for i, ln in enumerate(lines):
            if ln.startswith("SIL OPEN FONT LICENSE"):
                body_start = i
                break
        if body_start is None:  # pragma: no cover - 防御
            raise RuntimeError(f"OFL 文本缺少 SIL OPEN FONT LICENSE 段: {src['url']}")
        body = "\n".join(lines[body_start:]).rstrip() + "\n"
        bodies.append(body)
        entries.append({
            "label": src["label"],
            "url": src["url"],
            "copyright": copyright_line,
            "http": info["http"],
            "sha256": info["sha256"],
        })
        log(f"  {src['label']}: HTTP {info['http']}, {len(text)} chars, sha256={info['sha256'][:16]}…")

    # 两份 OFL 的许可证正文必须一致（同一 OFL 1.1 原文）
    normalized = [" ".join(b.split()) for b in bodies]
    if len(set(normalized)) > 1:
        log("  [WARN] 两份 OFL 正文不一致，保留第一份（Noto Sans）正文")

    out = out_dir / "OFL.txt"
    lines: list[str] = [
        "本文件包含 Bus Driver（Godot 版）内置字体的 SIL Open Font License 1.1 许可声明与许可证原文。",
        "本文件覆盖 assets/ui/fonts/ 下两份字体（两者均以 SIL OFL 1.1 授权，可随项目分发）：",
        "",
    ]
    for e in entries:
        lines.append(f"=== {e['label']} ===")
        lines.append(e["copyright"])
        lines.append(f"来源: {e['url']}")
        lines.append("")
    lines += [
        "This Font Software is licensed under the SIL Open Font License, Version 1.1.",
        "This license is copied below, and is also available with a FAQ at:",
        "https://openfontlicense.org",
        "",
        "-----------------------------------------------------------",
        bodies[0].rstrip(),
        "",
    ]
    out.write_text("\n".join(lines), encoding="utf-8")
    log(f"  写出 {out} ({out.stat().st_size} bytes)")
    return {"path": out, "entries": entries}


# --------------------------------------------------------------------------- #
# 校验
# --------------------------------------------------------------------------- #

def range_coverage(cmap: dict, a: int, b: int) -> tuple[int, int, list[int]]:
    assigned = [cp for cp in range(a, b + 1) if is_assigned(cp)]
    missing = [cp for cp in assigned if cp not in cmap]
    return len(assigned) - len(missing), len(assigned), missing


def verify(out_dir: Path, charset: dict) -> dict:
    """打开产物字体，校验可解析 / cmap 覆盖 / 抽样字符；返回统计 + ok。"""
    log("\n" + "=" * 78)
    log("== 覆盖校验")
    log("=" * 78)
    log(f"字符集来源: {charset['csv_note']}")

    result: dict = {"ok": True, "fonts": {}, "locale_missing": {}, "problems": []}

    fonts: dict[str, tuple[Path, TTFont, dict]] = {}
    for name in (OUT_LATIN, OUT_SC):
        p = out_dir / name
        if not p.exists():
            log(f"  [MISS] {name} 不存在：{p}")
            result["ok"] = False
            result["problems"].append(f"{name} 不存在")
            continue
        try:
            font = TTFont(str(p))
            _ = font.getGlyphOrder()
            cmap = font.getBestCmap() or {}
        except Exception as exc:  # noqa: BLE001
            log(f"  [MISS] {name} 无法解析: {exc}")
            result["ok"] = False
            result["problems"].append(f"{name} 无法解析: {exc}")
            continue
        fonts[name] = (p, font, cmap)
        info = {
            "bytes": p.stat().st_size,
            "sha256": sha256_file(p),
            "glyphs": len(font.getGlyphOrder()),
            "cmap": len(cmap),
            "name_id3": name_value(font, 3),
            "name_id5": name_value(font, 5),
            "name_id6": name_value(font, 6),
        }
        result["fonts"][name] = info
        log(f"\n{name}")
        print_kv("文件大小", human_size(info["bytes"]))
        print_kv("sha256", info["sha256"])
        print_kv("glyph 数", str(info["glyphs"]))
        print_kv("cmap 条目", str(info["cmap"]))
        print_kv("name ID6/3/5", f"{info['name_id6']} | {info['name_id3']} | {info['name_id5']}")

    latin_cmap = fonts.get(OUT_LATIN, (None, None, {}))[2]
    sc_cmap = fonts.get(OUT_SC, (None, None, {}))[2]
    union = dict(latin_cmap)
    union.update(sc_cmap)

    # 1) Latin 字体区间覆盖
    if latin_cmap:
        log("\nNotoSans-Regular.ttf cmap 区间覆盖（对已分配码位）:")
        for a, b, label in REQUIRED_RANGES:
            covered, assigned, missing = range_coverage(latin_cmap, a, b)
            if label.startswith("Combining"):
                unexplained = [cp for cp in missing if cp not in GREEK_COPTIC_GAP]
                note = ""
                if missing:
                    note = f"; 上游缺 {len(missing)} 码位（科普特 U+03E2–03EF，非本项目语言用字）"
                status = "OK" if not unexplained else "MISS"
                log(f"  [{status}] U+{a:04X}-{b:04X} {label:<38} {covered}/{assigned}{note}")
                if unexplained:
                    result["ok"] = False
                    result["problems"].append(f"{label} 缺字: {[hex(c) for c in unexplained]}")
            else:
                status = "OK" if covered == assigned else "MISS"
                log(f"  [{status}] U+{a:04X}-{b:04X} {label:<38} {covered}/{assigned}")
                if covered != assigned:
                    result["ok"] = False
                    result["problems"].append(f"{label} 缺字: {[hex(c) for c in missing[:12]]}")

    # 2) SC 字体 CJK 覆盖
    if sc_cmap:
        cjk_req = {c for c in charset["cjk_chars"] if "\u3400" <= c <= "\u9fff"}
        cjk_missing = sorted(c for c in cjk_req if ord(c) not in sc_cmap)
        log(f"\nNotoSansSC-Regular.otf CJK 覆盖: {len(cjk_req) - len(cjk_missing)}/{len(cjk_req)}"
            f"（含 GB2312 一级 {len(charset['gb2312'])} 个）")
        if cjk_missing:
            log(f"  [MISS] 缺字: {''.join(cjk_missing[:40])}")
            result["ok"] = False
            result["problems"].append(f"SC CJK 缺字 {len(cjk_missing)}")
        sc_missing_latin = [c for c in charset["cjk_chars"]
                            if c not in cjk_req and ord(c) not in sc_cmap]
        log(f"  请求总字符 {len(charset['cjk_chars'])}，SC 内命中 "
            f"{sum(1 for c in charset['cjk_chars'] if ord(c) in sc_cmap)}；"
            f"其余 {len(sc_missing_latin)} 个拉丁/符号字符由 NotoSans-Regular.ttf 覆盖")

    # 3) 抽样字符（按 fallback 链 NotoSans → NotoSansSC 判定）
    samples = [
        ("波兰语 ł ż", "łż", OUT_LATIN),
        ("捷克 ě ř", "ěř", OUT_LATIN),
        ("俄语 б у с", "бус", OUT_LATIN),
        ("希腊 α β", "αβ", OUT_LATIN),
        ("中文 公交车站", "公交车站", OUT_SC),
        ("全角标点 ，。！？；：、（）《》【】“”‘’—…·", "，。！？；：、（）《》【】“”‘’—…·", None),
        ("符号 ★☆●○■□←→↑↓×÷±°%", "★☆●○■□←→↑↓×÷±°%", None),
    ]
    log("\n抽样字符（NotoSans ∪ NotoSansSC）:")
    for label, text, prefer in samples:
        missing = [c for c in text if ord(c) not in union]
        status = "OK" if not missing else "MISS"
        detail = ""
        if prefer:
            target = sc_cmap if prefer == OUT_SC else latin_cmap
            n_pref = sum(1 for c in text if ord(c) in target)
            detail = f"（{Path(prefer).stem}: {n_pref}/{len(text)}）"
        log(f"  [{status}] {label}{detail}  缺: {''.join(missing) or '无'}")
        if missing:
            result["ok"] = False
            result["problems"].append(f"抽样缺字 {label}: {missing}")

    # 4) 逐语言字符集覆盖（union，目标 0 缺字）
    log("\n逐语言字符集覆盖（NotoSans ∪ NotoSansSC，目标 0 缺字）:")
    for locale in LOCALES:
        chars = charset["per_locale"].get(locale, set())
        missing = sorted(c for c in chars if ord(c) not in union)
        result["locale_missing"][locale] = missing
        status = "OK" if not missing else "MISS"
        extra = f"  缺: {''.join(missing[:30])}" if missing else ""
        log(f"  [{status}] {locale:<6} chars={len(chars):<5} missing={len(missing)}{extra}")
        if missing:
            result["ok"] = False
            result["problems"].append(f"{locale} 缺字 {len(missing)}")

    # 5) 体积
    total = sum(info["bytes"] for info in result["fonts"].values())
    sc_info = result["fonts"].get(OUT_SC)
    log(f"\n体积: 两份合计 {human_size(total)}（预算 ≤ {human_size(MAX_TOTAL_BYTES)}）")
    result["total_bytes"] = total
    if total > MAX_TOTAL_BYTES:
        result["ok"] = False
        result["problems"].append(f"总体积 {total} 超过预算 {MAX_TOTAL_BYTES}")
    if sc_info and sc_info["bytes"] > MAX_TOTAL_BYTES:
        result["ok"] = False
        result["problems"].append("NotoSansSC-Regular.otf 超过 8 MB")

    log("\n" + "=" * 78)
    log(f"结果: {'PASS' if result['ok'] else 'FAIL'}")
    if not result["ok"]:
        for p in result["problems"]:
            log(f"  - {p}")
    log("=" * 78)
    for _, font, _ in fonts.values():
        font.close()
    return result


# --------------------------------------------------------------------------- #
# README.md
# --------------------------------------------------------------------------- #

def write_readme(out_dir: Path, charset: dict, latin_src: dict, sc_src: dict,
                 latin_build: dict, sc_build: dict, verify_result: dict,
                 ofl_info: dict) -> Path:
    today = datetime.datetime.now().strftime("%Y-%m-%d")
    fonts = verify_result.get("fonts", {})
    sc_info = fonts.get(OUT_SC, {})
    latin_info = fonts.get(OUT_LATIN, {})
    total = verify_result.get("total_bytes", 0)

    per_rows = []
    for locale in LOCALES:
        n = len(charset["per_locale"].get(locale, set()))
        miss = len(verify_result.get("locale_missing", {}).get(locale, []))
        per_rows.append(f"| `{locale}` | {n} | {miss} |")
    per_table = "\n".join(per_rows)

    cjk_total = len(charset["cjk_chars"])
    gb_count = len(charset["gb2312"])
    cjk_han = sum(1 for c in charset["cjk_chars"] if "\u3400" <= c <= "\u9fff")
    # 从产物字体重新打开统计 SC 实际命中的请求字符数
    sc_cmap = {}
    sc_path = out_dir / OUT_SC
    if sc_path.exists():
        f = TTFont(str(sc_path), lazy=True)
        sc_cmap = f.getBestCmap() or {}
        f.close()
    sc_hit = sum(1 for c in charset["cjk_chars"] if ord(c) in sc_cmap)
    latin_fallback = cjk_total - sc_hit

    charset_mode = charset["csv_note"]
    if charset["source_mode"] == "defs":
        charset_spec = (
            "i18n/*.csv 尚未生成，当前回退为逐语言解码 `base/script/<locale>/local.def` "
            "+ `local_bus_stop.def`（实测编码：zh_cn=GB18030、ru_ru=cp1251、"
            "cs_cz/hu_hu/pl_pl=cp1250、其余=cp1252）。**CSV 生成后需复跑** "
            "`python tools/fonts/subset_font.py --all --verify`。"
        )
    else:
        charset_spec = (
            f"以 {charset_mode} 为权威字符集（UTF-8，逐语言取全部字符；"
            "CSV 缺失的语言以 base/script defs 补齐）。"
            "i18n CSV 更新后需重新运行 `python tools/fonts/subset_font.py --all --verify`。"
        )

    readme = f"""# assets/ui/fonts — 内置 SIL OFL 字体

Bus Driver（Godot 版）UI 正文内置字体。两份字体均为 SIL Open Font License 1.1，
可随项目分发；`OFL.txt` 为官方许可原文（含两份字体的版权声明）。

> ⚠️ 不要手工改这些文件，统一由 `tools/fonts/subset_font.py` 重新生成。

## 文件

| 文件 | 用途 | 大小 | sha256 |
|---|---|---|---|
| `{OUT_LATIN}` | 拉丁/拉丁扩展/西里尔/希腊/越南语（`Theme.DefaultFont`） | {human_size(latin_info.get('bytes', 0))} | `{latin_info.get('sha256', '-')}` |
| `{OUT_SC}` | CJK 子集（`Font.Fallbacks`，wght=400 静态实例） | {human_size(sc_info.get('bytes', 0))} | `{sc_info.get('sha256', '-')}` |
| `OFL.txt` | SIL OFL 1.1 官方原文 + 两份字体版权声明 | {human_size(ofl_info['path'].stat().st_size)} | `{sha256_file(ofl_info['path'])}` |

两份字体合计 **{human_size(total)}**（总体积预算 ≤ 8 MB）。

## 来源与版本（name 表）

| 产物 | 上游来源（jsdelivr 镜像 GitHub，HTTP 200） | name ID 6 / 3 / 5 | 源文件大小 | 源文件 sha256 | 处理 |
|---|---|---|---|---|---|
| `{OUT_LATIN}` | {latin_src['label']}<br>`{latin_src['url']}` | `{latin_info.get('name_id6','-')}` / `{latin_info.get('name_id3','-')}` / `{latin_info.get('name_id5','-')}` | {human_size(latin_src.get('bytes', 0))} | `{latin_src.get('sha256','-')}` | {latin_build['mode']} → 子集（{latin_build['requested']} 字符） |
| `{OUT_SC}` | {sc_src['label']}<br>`{sc_src['url']}` | `{sc_info.get('name_id6','-')}` / `{sc_info.get('name_id3','-')}` / `{sc_info.get('name_id5','-')}` | {human_size(sc_src.get('bytes', 0))} | `{sc_src.get('sha256','-')}` | {sc_build['mode']} → 子集（{sc_build['requested']} 字符） |

OFL 原文来源：`{OFL_SOURCES[0]['url']}`、`{OFL_SOURCES[1]['url']}`。

## 生成日期

{today}（由 `tools/fonts/subset_font.py` 生成；下载缓存在系统临时目录，不入库）

## 为什么固定 wght=400

- `400` = Regular，与 Godot 引擎默认字体 Noto Sans 及 UI 正文排版一致；
- 上游为可变字体（`NotoSans[wdth,wght].ttf`、NotoSansSC），用 fontTools instancer 固定
  `wght=400`（源有 `wdth` 轴时同时固定 `wdth=100`）得到静态实例，避免 TextServer 在运行期
  对变量轴默认值的解析差异，保证跨平台/截图基线可复现；
- 需要其它字重时应重新生成独立文件，不要改这两份产物。

## 字符集规格

权威字符集：{charset_spec}

CJK 子集（`{OUT_SC}`）请求字符 **{cjk_total}** 个，构成：

1. **项目实际用字（全部 12 语言）**：{len(set().union(*charset['per_locale'].values()))} 个字符（含中文、标点、西里尔等）；
2. **GB2312 一级汉字**：{gb_count} 个（0xB0A1–0xD7F9 枚举）；
3. **ASCII 可打印** 95 个 + **全角标点/常用符号**（U+3000–303F、U+FF01–FF5E、U+FFE0–FFE6、
   U+2000–206F、U+20A0–20CF、U+2100–214F、U+2190–21FF 的已分配码位，以及
   ★☆●○■□←→↑↓×÷±°% 等显式符号）。

其中 CJK 统一表意字符 {cjk_han} 个；Noto Sans SC 实际收录 {sc_hit} 个请求字符，
其余 {latin_fallback} 个拉丁/货币/标点字符由 `{OUT_LATIN}` 覆盖（两字体按
`Theme.DefaultFont` + `Font.Fallbacks` 链式回退）。

`{OUT_LATIN}` 保留区间：ASCII 可打印、Latin-1/Ext-A/Ext-B（U+00A0–024F）、IPA/修饰符
（U+0250–02FF）、组合附加符（U+0300–036F）、希腊（U+0370–03FF）、西里尔
（U+0400–052F）、越南语扩展（U+1E00–1EFF）、通用标点（U+2000–206F）、货币
（U+20A0–20CF）、字母式符号（U+2100–214F）、箭头（U+2190–21FF），外加 12 语言字符集。

### 逐语言字符集（生成时）

| locale | 字符数 | 缺字 |
|---|---:|---:|
{per_table}

> 校验判定按 `NotoSans ∪ NotoSansSC` 回退链，目标 0 缺字。

## 覆盖校验

```bash
python tools/fonts/subset_font.py --verify
```

校验内容：TTFont 可解析、`{OUT_LATIN}` 覆盖 ASCII 可打印 / U+0100–024F / U+0300–03FF /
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
"""
    out = out_dir / "README.md"
    out.write_text(readme, encoding="utf-8")
    log(f"\n写出 {out} ({out.stat().st_size} bytes)")
    return out


# --------------------------------------------------------------------------- #
# main
# --------------------------------------------------------------------------- #

def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="生成/校验 Bus Driver 内置 SIL OFL Noto 字体子集",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=(
            "示例:\n"
            "  python tools/fonts/subset_font.py --all --verify\n"
            "  python tools/fonts/subset_font.py --verify\n"
        ),
    )
    parser.add_argument("--all", action="store_true", help="生成两份字体 + OFL.txt + README.md")
    parser.add_argument("--verify", action="store_true", help="校验产物（可与 --all 同用）")
    parser.add_argument("--latin-source", metavar="PATH", help="NotoSans 字体源（本地路径，跳过下载）")
    parser.add_argument("--sc-source", metavar="PATH", help="NotoSansSC 字体源（本地路径，跳过下载）")
    parser.add_argument("--out-dir", metavar="DIR", default=str(DEFAULT_OUT_DIR), help="产物目录")
    parser.add_argument("--charset-from", metavar="DIR", default=str(DEFAULT_CHARSET_FROM),
                        help="权威字符集目录（默认 i18n；缺失回退 base/script defs）")
    parser.add_argument("--cache-dir", metavar="DIR", default=None,
                        help="下载缓存目录（默认系统临时目录 busdriver-fonts-cache）")
    parser.add_argument("--force-download", action="store_true", help="忽略缓存重新下载")
    args = parser.parse_args(argv)

    if not args.all and not args.verify:
        parser.print_help()
        return 2

    started = time.time()
    out_dir = Path(args.out_dir).expanduser().resolve()
    charset_from = Path(args.charset_from).expanduser().resolve()
    cache_dir = Path(args.cache_dir).expanduser().resolve() if args.cache_dir else cache_dir_default()
    cache_dir.mkdir(parents=True, exist_ok=True)

    log("Bus Driver 内置字体生成器（fontTools）")
    log(f"  仓库根      : {PROJECT_ROOT}")
    log(f"  产物目录    : {out_dir}")
    log(f"  字符集目录  : {charset_from} ({'存在' if charset_from.exists() else '不存在，使用 defs 回退'})")
    log(f"  下载缓存    : {cache_dir}")

    charset = build_charsets(charset_from)
    log(f"  字符集来源  : {charset['csv_note']}")
    log(f"  CJK 请求字符: {len(charset['cjk_chars'])}（GB2312 一级 {len(charset['gb2312'])}）")
    log(f"  Latin 保留  : {len(charset['latin_keep'])} 字符")

    build = {"latin": None, "sc": None, "latin_src": None, "sc_src": None, "ofl": None}
    if args.all:
        out_dir.mkdir(parents=True, exist_ok=True)
        latin_path, latin_src = resolve_font_source(
            "latin", LATIN_SOURCES, cache_dir, args.latin_source, args.force_download)
        log(f"\nNotoSans 源: {latin_src['label']} ({latin_src['http']}), "
            f"{human_size(latin_src['bytes'])}, sha256={latin_src['sha256']}")
        sc_path, sc_src = resolve_font_source(
            "sc", SC_SOURCES, cache_dir, args.sc_source, args.force_download)
        log(f"NotoSansSC 源: {sc_src['label']} ({sc_src['http']}), "
            f"{human_size(sc_src['bytes'])}, sha256={sc_src['sha256']}")

        build["latin"] = build_latin(latin_path, out_dir, charset)
        build["sc"] = build_sc(sc_path, out_dir, charset)

        if charset["source_mode"] == "defs":
            log("\n  [NOTE] i18n/*.csv 尚未生成：本次使用 base/script defs 回退字符集。")
            log("         待 i18n CSV 生成后需复跑：python tools/fonts/subset_font.py --all --verify")

        build["ofl"] = write_ofl(out_dir, cache_dir, args.force_download)

    verify_result = {"ok": False, "fonts": {}, "locale_missing": {}}
    if args.verify or args.all:
        verify_result = verify(out_dir, charset)

    if args.all and build["latin"] and build["sc"] and build["ofl"]:
        write_readme(out_dir, charset, latin_src, sc_src, build["latin"], build["sc"],
                     verify_result, build["ofl"])

    log(f"\n耗时 {time.time() - started:.1f}s")
    return 0 if verify_result.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main())
