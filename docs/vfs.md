# Virtual File System (VFS)

**Status: Phase 0 complete.** Godot-free virtual file system under `src/core/vfs/`. All game data reads go through `GamePaths.Vfs`.

## Mount order

`GameDataMount.Resolve()` builds a `CompositeFs` with these layers (highest priority first):

1. **Mods** — every `mods/*.scs` file (ZIP or HashFS v1 containers), sorted alphabetically with later names winning over earlier ones.
2. **Base** — first match from:
   - CLI / `GameBootstrap.BasePathOverride`
   - `BUS_DRIVER_BASE` environment variable (directory or `.scs` file)
   - `{executable}/base/`
   - `{executable}/../base/` (Godot editor dev layout)
   - `{executable}/../../base/`
   - `{cwd}/base/`
   - `{executable}/base.scs`

If nothing is found, a fallback empty `DirectoryFs` under `{executable}/base` is used and `ValidateBase()` fails with a clear message.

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
| ZIP-based `.scs` (`PK`) | Yes (`ScsZipArchiveFs` via `System.IO.Compression`) |
| HashFS v1 (`SCS#` v1 + `CITY`) | Yes (`HashFsV1Archive`): Scania Truck Driving Simulator / pre-1.50 ETS2. Verified byte-exactly against `scs_extractor` (19,166 base files) |
| HashFS v2 (`SCS#` v2, ETS2 ≥ 1.50) | No — extract with `scs_extractor` into `base/` for now; opening one throws `NotSupportedException` with that instruction |

## Overrides

| Mechanism | Use |
|-----------|-----|
| Copy `base/` next to executable | Default zero-config workflow (M0) |
| `BUS_DRIVER_BASE=E:\path\to\base` | Point at extracted data or a `.scs` file |
| `GameBootstrap.BasePathOverride` | Godot inspector override |
| `mods/*.scs` | Mod overlays (ZIP or HashFS v1) |

## Smoke tests

**Headless (no Godot):**

```powershell
cd D:\Code\Godot\bus-driver
dotnet run --project tools/BusDriver.Smoke
# or with explicit base:
dotnet run --project tools/BusDriver.Smoke -- "E:\path\to\base"
```

**Godot:** run `scenes/dev/FsSmokeTest.tscn`. `GameBootstrap` autoload mounts VFS on startup.

Expected output includes `FsSmokeRunner OK` or Godot prints `DefReader OK` / MBD load success / `RoadDef` look verification.

## Write path

VFS 仍为只读。`MbdFile` 的字节出口是 `ToBytes()`（含 40 B 编辑器尾块）；`SaveToFile(path)` 只作为宿主路径的裸字节写（开发/工具用）。编辑器保存走 `src/core/editor/MapFileWriter.cs`：内存往返校验 → `<target>.tmp` → 读回逐字节比对 → `.bak` 备份 → 原子 `Move`，默认写入用户目录（`BUSDRIVER_EDITOR_HOME` 可覆盖），不会静默覆盖 `base/`。见 `docs/map-editor-impl.md`。
