# ETS2 Coaches DLC drivable mod example (inert by default)

This directory is **disabled** because of its `.disabled` suffix: `GameDataMount` skips entries
ending in `.disabled` / `.off` (see `src/core/vfs/GameDataMount.cs`), so a normal Bus Driver launch
is unaffected.

Rename the directory to enable it:

```
mods/ets2_coach_mod.disabled  ->  mods/ets2_coach_mod
```

## What it adds

```
def/ets2_coach/man_lions_24.sii   # ets2_coach_drive_data: ETS2 def path + physics overrides
```

The file is a project-specific SII unit (`ets2_coach_drive_data`), it does **not** replace or patch
any Bus Driver `driveable_vehicle_data` unit. It is read only by
`src/loaders/Ets2CoachDriveRig.cs`; the dev scene `scenes/dev/Ets2CoachDriveTest.tscn` is the
example that uses it.

## Requirements

* Bus Driver (2007) game data (`base/` or `base.scs`) — auto-discovered from the repo root.
* ETS2 1.50+ with the **Coaches DLC** (`dlc_bus.scs`), mounted additively (below the Bus Driver
  layers, so `bus1` and every original definition win):
  `BUS_DRIVER_ETS2_EXTRA=<ETS2 install root>`, `BUS_DRIVER_ETS2_MODE=extra`, `BUS_DRIVER_ETS2_DLC=bus`.

## Run

```powershell
$env:BUS_DRIVER_ETS2_EXTRA = 'D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2'
$env:BUS_DRIVER_ETS2_MODE  = 'extra'
$env:BUS_DRIVER_ETS2_DLC   = 'bus'

& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . scenes/dev/Ets2CoachDriveTest.tscn
```

Drive with `W`/`S`/`A`/`D` (hold `Shift` for full accelerator travel), `Space` for the parking
brake. The scene prints `def=mod ...` once this mod is discovered.

Headless self-test (no window, exit code 0/1):

```powershell
$env:BUSDRIVER_ETS2_DRIVE_SELFTEST = '1'
& '...\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 `
  scenes/dev/Ets2CoachDriveTest.tscn
```

Screenshot (non-headless): set `BUSDRIVER_ETS2_DRIVE_CAPTURE=<png>` and optionally
`BUSDRIVER_ETS2_DRIVE_VIEW=side|front|rear|top|three_quarter` and
`BUSDRIVER_ETS2_DRIVE_CAPTURE_FRAMES=<n>`.

Full architecture / field mapping / limitations: [`docs/ets2-coach-drive.md`](../../docs/ets2-coach-drive.md).
