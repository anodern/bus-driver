using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Builds a drivable <see cref="VehicleController"/> from an <see cref="Ets2CoachCatalog"/> entry so the
/// dev scenes can swap to an ETS2 coach <b>at runtime</b> (console <c>vehicle ets2:man_lions_24</c>)
/// exactly like they swap between Bus Driver <c>vehicle/driveable/*.sii</c> units.
///
/// <para>The overlay data unit (<c>def/ets2_coach/man_lions_24.sii</c>, optionally mounted from
/// <c>mods/ets2_coach_mod/</c>) still supplies the physics knobs; only
/// <see cref="Ets2CoachDriveDef.Ets2VehiclePath"/> is pointed at the requested ETS2 definition, so the
/// whole catalog shares one tuned preset (19 t / 3-axle MAN values) instead of requiring one mod file
/// per coach. <c>BUSDRIVER_ETS2_ANIM=wiper|doors|both</c> reaches the loader through the same variable
/// the dedicated coach scene uses.</para>
///
/// <para>Never throws: the caller keeps driving its current vehicle when this returns false.</para>
/// </summary>
public static class Ets2CoachVehicleFactory {
    /// <summary>Environment variable selecting the PMA clips to play (see <c>Ets2BusLoadOptions.Animation</c>).</summary>
    public const string AnimationVariable = "BUSDRIVER_ETS2_ANIM";

    /// <summary>
    /// Builds the coach named by <paramref name="catalogEntry"/> and adds it to <paramref name="parent"/>
    /// at <paramref name="groundY"/>. Returns false with a console-ready <paramref name="error"/> when
    /// ETS2 data is missing or the rig cannot compose the body.
    /// </summary>
    public static bool TryBuild(Node parent, string catalogEntry, float groundY,
        out VehicleController? vehicle, out string error) {
        vehicle = null;
        error = "";
        if (parent == null) {
            error = "vehicle: no parent node for the ETS2 coach";
            return false;
        }

        string definitionPath = Ets2CoachCatalog.DefinitionPath(catalogEntry);
        if (definitionPath.Length == 0) {
            error = $"vehicle: '{catalogEntry}' is not an ETS2 coach entry";
            return false;
        }

        try {
            string animation = (System.Environment.GetEnvironmentVariable(AnimationVariable) ?? "")
                .Trim().ToLowerInvariant();

            // The overlay unit (mod or built-in defaults) owns mass/steering/brake/drag values; only the
            // body definition is swapped, so every catalog coach gets the same tuned physics preset.
            Ets2CoachDriveDef def = Ets2CoachDriveDef.Load(GamePaths.Vfs);
            def.Ets2VehiclePath = "/" + definitionPath;

            Ets2CoachDriveRig rig = Ets2CoachDriveRig.Build(
                GamePaths.Vfs,
                parent,
                groundY,
                readPlayerInput: true,
                animation: animation,
                definition: def);

            if (!rig.Ok || rig.Vehicle == null) {
                if (rig.Vehicle != null && GodotObject.IsInstanceValid(rig.Vehicle)) {
                    rig.Vehicle.QueueFree();
                }
                error = "vehicle: ETS2 coach build failed: " +
                        (rig.Error.Length > 0 ? rig.Error : "no vehicle was produced");
                return false;
            }

            foreach (string warning in rig.Warnings) {
                GD.PushWarning($"Ets2Coach: {warning}");
            }

            vehicle = rig.Vehicle;
            GD.Print($"Ets2Coach: built '{definitionPath}' from '{catalogEntry}' " +
                     $"(def={(rig.Def.FromMod ? rig.Def.SourcePath : "builtin")}, " +
                     $"meshes={rig.MeshInstances}, tris={rig.Triangles}, axles={rig.Axles.Count}, " +
                     $"wheels={vehicle.GetWheels().Count}, mass={rig.Preset?.Mass:0} kg, " +
                     $"anim={(animation.Length > 0 ? animation : "off")})");
            return true;
        } catch (Exception exception) {
            error = $"vehicle: ETS2 coach build threw {exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }
}
