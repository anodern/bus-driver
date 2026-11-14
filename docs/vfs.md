# Virtual File System (VFS)

**Status: Phase 0 complete.** Godot-free virtual file system under `src/core/vfs/`. All game data reads go through `GamePaths.Vfs`.

## Mount order

`GameDataMount.Resolve()` builds a `CompositeFs` with these layers (highest priority first):

1. **Mods** — every enabled entry of a `mods/` folder: loose directories plus `.scs`/`.zip` archives
   (ZIP and HashFS v1 containers). Deterministic order — sorted alphabetically by name, later names win
   over earlier ones. See [Mods](#mods).
2. **Base** — resolved from the first *location* that contains data. A location contributes up to three
   layers: its `base/` directory (highest), the sibling `def.scs` definition archive when present
   (Scania TDS and other SCS titles), and its `base.scs` archive (lowest), so an extracted or patched
   tree wins while the archives fill in everything the tree is missing.
   The location comes from:
   - CLI / `GameBootstrap.BasePathOverride`, if set;
   - otherwise `BUS_DRIVER_BASE`, if set;
   - otherwise the first of `{executable}/`, `{executable}/../`, `{executable}/../../`, `{cwd}/` that
     has a `base/` directory and/or `base.scs` file.

   Override/environment paths are interpreted as: a `.scs` file → that archive only; an install root
   that contains `base/` or `base.scs` → both from that root; an extracted base directory → the
   directory plus its sibling `<dir>.scs` when present. Unreadable archives are skipped and reported
   through `MountResult.Warnings` instead of failing the mount.

   The legacy Bus Driver (2007) install ships an **incomplete** `base/` next to its ZIP-based
   `base.scs`; both are mounted, so files missing from the extracted tree (4,309 of 10,897 in the
   shipped copy) still resolve from the archive.

If nothing is found, a fallback empty `DirectoryFs` under `{executable}/base` is used and `ValidateBase()` fails with a clear message.

## Mods

Any number of mods may be dropped into a `mods/` folder; each becomes a high-priority layer above the
base data. Discovery roots are `{executable}/mods/`, `{executable}/../mods/` and `{cwd}/mods/` (all
matches are combined); `BUS_DRIVER_MODS=<dir>` or `GamePaths.MountGameData(base, modsDir)` replaces
discovery with one directory. `GameDataMount.EnumerateMods()` exposes the scan result
(`ModLocation.Path` / `ModLocation.Kind`) and `MountResult.Mods` / `MountResult.Warnings` report what
was actually mounted.

Accepted entries:

| Entry | Handling |
|-------|----------|
| Folder with a data root (`def/`, `model/`, …) | Mounted as-is |
| Folder packaged like an install (only `base/…`) | The nested `base/` becomes the mount root |
| Folder with a single wrapper folder (`myinstall/def/…`) | The wrapper folder becomes the mount root |
| `.scs` / `.zip` archive already aligned (`def/…` at top) | Mounted as-is |
| `.scs` / `.zip` archive with a wrapper folder (`mymod/def/…`) | The wrapper is stripped when its only top-level folder contains a known data root |
| Name starting with `.`, or ending in `.disabled` / `.off` | Ignored (mod can be switched off by renaming) |
| `.rar`, `.7z`, `.tar`, … | Not mounted; reported in `MountResult.Warnings` |

Load order is deterministic: entries are compared by name (ordinal, case-insensitive) and the
alphabetically-later entry wins, matching the historical "last mod loaded wins" convention while
staying reproducible. Container support covers what the era SCS titles accepted for mods: HashFS v1
`.scs` (18 Wheels of Steel, Euro Truck Simulator 1 and later, unpacked by `HashFsV1Archive` including
subtree archives without a root listing) and legacy ZIP `.scs`/`.zip`.

## API

```csharp
GamePaths.MountGameData(optionalOverridePath);
GamePaths.Vfs.Exists("def/world/prefab.def");
using var stream = GamePaths.Vfs.OpenRead("map/bus1.mbd");
foreach (var path in GamePaths.Vfs.EnumerateFiles("def/camera", "*.sii")) { ... }
```

Parsers in `src/core/fs/` use the internal `FsIO` helper, which delegates to `GamePaths.Vfs`.

## `.scs` support

`ScsArchiveFs` sniffs the container magic and dispatches; see [scs-hashfs.md](scs-hashfs.md) for the
format, verification evidence and CLI tools.

| Format | Support |
|--------|---------|
| ZIP-based `.scs` (`PK`) | Yes (`ScsZipArchiveFs` via `System.IO.Compression`): Bus Driver (2007) legacy `base.scs` and pre-HashFS mods. Verified on the shipped archive (11,446 entries → 10,897 files, 549 dirs; store + deflate, CRC-valid) |
| HashFS v1 (`SCS#` v1 + `CITY`) | Yes (`HashFsV1Archive`): Scania Truck Driving Simulator / pre-1.50 ETS2. Verified byte-exactly against `scs_extractor` (19,166 base files) |
| HashFS v2 (`SCS#` v2, ETS2 ≥ 1.50) | No — extract with `scs_extractor` into `base/` for now; opening one throws `NotSupportedException` with that instruction |

## Overrides

| Mechanism | Use |
|-----------|-----|
| Copy `base/` next to executable | Default zero-config workflow (M0) |
| `BUS_DRIVER_BASE=E:\path\to\base` | Point at extracted data or a `.scs` file |
| `GameBootstrap.BasePathOverride` | Godot inspector override |
| `mods/` folder | Mod overlays: folders, `.scs` (ZIP / HashFS v1), `.zip` |
| `BUS_DRIVER_MODS=E:\path\to\mods` | Replace mod discovery roots |

## Smoke tests

**Headless (no Godot):**

```powershell
cd D:\Code\Godot\bus-driver
dotnet run --project tools/BusDriver.Smoke
# or with explicit base:
dotnet run --project tools/BusDriver.Smoke -- "E:\path\to\base"

# mod / mount diagnostics
dotnet run --project tools/BusDriver.Smoke -- --mods-tests
dotnet run --project tools/BusDriver.Smoke -- --mods-info [modsDir]
dotnet run --project tools/BusDriver.Smoke -- --base-info [installRoot]
dotnet run --project tools/BusDriver.Smoke -- --vfs-mount-tests
```

**Godot:** run `scenes/dev/FsSmokeTest.tscn`. `GameBootstrap` autoload mounts VFS on startup.

Expected output includes `FsSmokeRunner OK` or Godot prints `DefReader OK` / MBD load success / `RoadDef` look verification.

## Write path

VFS 仍为只读。`MbdFile` 的字节出口是 `ToBytes()`（含 40 B 编辑器尾块）；`SaveToFile(path)` 只作为宿主路径的裸字节写（开发/工具用）。编辑器保存走 `src/core/editor/MapFileWriter.cs`：内存往返校验 → `<target>.tmp` → 读回逐字节比对 → `.bak` 备份 → 原子 `Move`，默认写入用户目录（`BUSDRIVER_EDITOR_HOME` 可覆盖），不会静默覆盖 `base/`。见 `docs/map-editor-impl.md`。
