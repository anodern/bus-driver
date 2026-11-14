using System.Text;
using BusDriver.Core;
using BusDriver.World;
using Godot;

namespace BusDriver;

public partial class GameBootstrap : Node {
    [Export] public string BasePathOverride = "";
    [Export] public string DataPathOverride = "";
    /// <summary>Euro Truck Simulator 2 install root to mount instead of a Bus Driver base (same as BUS_DRIVER_ETS2).</summary>
    [Export] public string Ets2InstallOverride = "";
    /// <summary>Which ETS2 DLC archives to mount: "all" (default), "none", or stems like "bus,iceland" (same as BUS_DRIVER_ETS2_DLC).</summary>
    [Export] public string Ets2DlcOverride = "";
    /// <summary>
    /// ETS2 install root mounted <b>additively</b> below the Bus Driver base layers (same as
    /// BUS_DRIVER_ETS2_EXTRA): the Bus Driver map/vehicles stay mounted while coach definitions and
    /// models resolve from ETS2. This is what the drivable-coach mod uses.
    /// </summary>
    [Export] public string Ets2ExtraOverride = "";
    /// <summary>How ETS2 is mounted: empty/"replace" (default) or "extra"/"additive" (same as BUS_DRIVER_ETS2_MODE).</summary>
    [Export] public string Ets2ModeOverride = "";

    public override void _Ready() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!string.IsNullOrWhiteSpace(DataPathOverride)) {
            GamePaths.DataPath = DataPathOverride;
        }

        // Debug/A-B switch: BUSDRIVER_GRAPHICS_PROFILE=classic runs the legacy heuristic materials.
        string? profile = System.Environment.GetEnvironmentVariable("BUSDRIVER_GRAPHICS_PROFILE");
        if (!string.IsNullOrWhiteSpace(profile) &&
            profile.Trim().Equals("classic", System.StringComparison.OrdinalIgnoreCase)) {
            GraphicsSettings.Profile = GraphicsProfile.Classic;
        }

        var baseOverride = string.IsNullOrWhiteSpace(BasePathOverride) ? null : BasePathOverride;

        // ETS2 install overrides: the mount layer resolves the whole install (base_*.scs + def.scs +
        // enabled dlc_*.scs) when it sees BUS_DRIVER_ETS2 or the inspector fields below.
        if (!string.IsNullOrWhiteSpace(Ets2InstallOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2InstallVariable, Ets2InstallOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2DlcOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2DlcVariable, Ets2DlcOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2ModeOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2ModeVariable, Ets2ModeOverride);
        }
        if (!string.IsNullOrWhiteSpace(Ets2ExtraOverride)) {
            System.Environment.SetEnvironmentVariable(
                BusDriver.Core.Vfs.GameDataMount.Ets2ExtraVariable, Ets2ExtraOverride);
            // An exported BUS_DRIVER_ETS2 would win (replace mode); the inspector field is explicit
            // intent for an additive mount, so clear the replace variable unless it was also set above.
            if (string.IsNullOrWhiteSpace(Ets2InstallOverride)) {
                System.Environment.SetEnvironmentVariable(
                    BusDriver.Core.Vfs.GameDataMount.Ets2InstallVariable, null);
            }
        }

        // Project configuration overlay: mounted read-only as the lowest-priority VFS layer. It adds
        // the data-driven powertrain profile catalog and optional vehicle-definition overlays without
        // touching base game data (see docs/electrified-powertrain-impl.md §5.8).
        if (string.IsNullOrWhiteSpace(Core.GamePaths.ConfigPathOverride)) {
            string projectConfig = ProjectSettings.GlobalizePath("res://config");
            if (!string.IsNullOrWhiteSpace(projectConfig)) {
                Core.GamePaths.ConfigPathOverride = projectConfig;
            }
        }

        GamePaths.MountGameData(baseOverride);

        if (!GamePaths.ValidateBase(out var message)) {
            GD.PushError(message);
            GD.PushWarning("Place a base/ folder next to the executable, set BUS_DRIVER_BASE, or BasePathOverride on GameBootstrap.");
        } else {
            GD.Print(message);
        }

        // Optional positional-parity calibration: install the exact vegetation pattern table from a
        // local text file (BUSDRIVER_VEG_PATTERN_FILE). No-op by default (recreated pattern is kept).
        VegetationPatternCalibration.EnsureConfigured();
    }
}
