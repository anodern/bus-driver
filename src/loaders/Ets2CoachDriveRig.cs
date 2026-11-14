using System;
using System.Collections.Generic;
using System.Linq;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver;

/// <summary>
/// Data-only description of how an ETS2 coach body (Coaches DLC, <c>def/vehicle/bus_desktop/*</c>)
/// is fitted with the project's own vehicle physics. This is what a small overlay mod overrides:
/// the mod ships one <c>ets2_coach_drive_data</c> unit and nothing else, so the base game data is
/// never edited and every numeric knob lives in a data file.
/// <para>
/// The defaults below match the MAN Lion's Coach (<c>man.lions_24</c>, chassis <c>139_6x24</c>) of
/// the ETS2 Coaches DLC: 3 axles (steer / drive / steer-tag), 53° steering lock, ~19 t in service.
/// Every field can be overridden by the unit named <c>ets2_coach_drive_data : &lt;name&gt;</c>.
/// </para>
/// </summary>
public sealed class Ets2CoachDriveDef {
    /// <summary>Game-relative path the dev scene looks up first (the overlay mod writes it).</summary>
    public const string DefaultGamePath = "/def/ets2_coach/man_lions_24.sii";

    /// <summary>Vanilla ETS2 coach definition used when the overlay mod is not mounted.</summary>
    public const string DefaultEts2VehiclePath = "/def/vehicle/bus_desktop/man_lions_24.sii";

    /// <summary>VFS path this definition was read from; empty for the built-in defaults.</summary>
    public string SourcePath = "";

    /// <summary>True when the overlay mod supplied the unit (otherwise built-in defaults are used).</summary>
    public bool FromMod;

    /// <summary>ETS2 vehicle definition to load the body from.</summary>
    public string Ets2VehiclePath = DefaultEts2VehiclePath;

    /// <summary>Service mass (kerb + fuel + passengers), kg.</summary>
    public float Mass = 19000f;

    /// <summary>Height of the physics body origin above the ground, metres.</summary>
    public float BodyOriginHeight = 1.0f;

    /// <summary>Maximum steering angle of the front axle, degrees (ETS2 chassis value).</summary>
    public float MaxSteerAngle = 53f;

    /// <summary>Steer coefficient of the trailing (tag) steering axle; negative = counter-steer.</summary>
    public float TagSteerCoefficient = -0.4f;

    /// <summary>Wheel travel used by the project's spring model, metres.</summary>
    public float SuspensionTravel = 0.30f;

    /// <summary>Per-wheel maximum service brake torque, N·m.</summary>
    public float MaxBrakeTorque = 24000f;

    /// <summary>Per-wheel parking brake torque (applied to the powered axle), N·m.</summary>
    public float HandbrakeTorque = 30000f;

    /// <summary>Drag coefficient × frontal area, m².</summary>
    public float DragArea = 8.6f;

    /// <summary>Box collider is shrunk by this factor across the body width.</summary>
    public float ColliderWidthFactor = 0.93f;

    /// <summary>Box collider is shrunk by this factor along the body length.</summary>
    public float ColliderLengthFactor = 0.95f;

    /// <summary>World height of the collider bottom (ground clearance), metres.</summary>
    public float ColliderBottomHeight = 0.45f;

    /// <summary>World height of the collider top, metres.</summary>
    public float ColliderTopHeight = 3.9f;

    /// <summary>Optional linear paint override parsed from the tuple <c>paint_rgb</c>.</summary>
    public Vector3? PaintColor;

    /// <summary>Compose the interior accessory (costs ~87k triangles; useful for cockpit views).</summary>
    public bool IncludeInterior = true;

    /// <summary>Compose the factory-default addon accessories (bumpers, lights, mirrors...).</summary>
    public bool IncludeAddons = true;

    /// <summary>
    /// Reads the overlay definition through <see cref="IVirtualFileSystem"/> (never the raw file
    /// system). Missing file / missing unit / malformed values silently keep the built-in defaults so
    /// a broken mod can never stop the coach from being drivable.
    /// </summary>
    public static Ets2CoachDriveDef Load(IVirtualFileSystem vfs, string gamePath = "") {
        var def = new Ets2CoachDriveDef();
        string path = string.IsNullOrWhiteSpace(gamePath) ? DefaultGamePath : gamePath;
        def.SourcePath = path;
        if (vfs == null || !vfs.Exists(path)) {
            def.SourcePath = "";
            return def;
        }

        SiiDocument document;
        try {
            document = new Ets2DefLibrary(vfs).Load(path);
        } catch (Exception) {
            return def;
        }

        SiiUnit? unit = document.Units.FirstOrDefault(u =>
            string.Equals(u.ClassName, "ets2_coach_drive_data", StringComparison.OrdinalIgnoreCase));
        if (unit == null) {
            return def;
        }

        def.FromMod = true;
        string? vehicle = unit.Str("ets2_vehicle");
        if (!string.IsNullOrWhiteSpace(vehicle)) {
            def.Ets2VehiclePath = NormalizePath(vehicle);
        }

        def.Mass = Float(unit, "mass", def.Mass);
        def.BodyOriginHeight = Float(unit, "body_origin_height", def.BodyOriginHeight);
        def.MaxSteerAngle = Float(unit, "max_steer_angle", def.MaxSteerAngle);
        def.TagSteerCoefficient = Float(unit, "tag_steer_coefficient", def.TagSteerCoefficient);
        def.SuspensionTravel = Float(unit, "suspension_travel", def.SuspensionTravel);
        def.MaxBrakeTorque = Float(unit, "max_brake_torque", def.MaxBrakeTorque);
        def.HandbrakeTorque = Float(unit, "handbrake_torque", def.HandbrakeTorque);
        def.DragArea = Float(unit, "drag_area", def.DragArea);
        def.ColliderWidthFactor = Float(unit, "collider_width_factor", def.ColliderWidthFactor);
        def.ColliderLengthFactor = Float(unit, "collider_length_factor", def.ColliderLengthFactor);
        def.ColliderBottomHeight = Float(unit, "collider_bottom_height", def.ColliderBottomHeight);
        def.ColliderTopHeight = Float(unit, "collider_top_height", def.ColliderTopHeight);
        def.IncludeInterior = unit.Bool("include_interior") ?? def.IncludeInterior;
        def.IncludeAddons = unit.Bool("include_addons") ?? def.IncludeAddons;

        IReadOnlyList<double> paint = unit.Tuple("paint_rgb");
        if (paint.Count >= 3) {
            def.PaintColor = new Vector3((float)paint[0], (float)paint[1], (float)paint[2]);
        }

        return def;
    }

    static float Float(SiiUnit unit, string name, float fallback) {
        double? value = unit.Double(name);
        return value is { } v && !double.IsNaN(v) && !double.IsInfinity(v) ? (float)v : fallback;
    }

    static string NormalizePath(string path) {
        string p = path.Trim().Replace('\\', '/');
        return p.StartsWith('/') ? p : "/" + p;
    }
}

/// <summary>One axle recovered from the ETS2 chassis mesh wheel locators + chassis definition arrays.</summary>
public sealed class Ets2CoachAxleInfo {
    public int Index;
    public string Locator = "";
    public float PositionZ;
    public float MountHeight;
    public float TrackWidth;
    public float Radius;
    public bool IsSteering;
    public bool IsPowered;
    public float SteerCoefficient;
    public float KerbWeight;
    public float SpringMaxForce;
    public string WheelName = "";
}

/// <summary>
/// Turns an ETS2 coach body into a drivable project vehicle: the visual subtree comes from
/// <see cref="Ets2BusVehicleLoader"/>, the physics come from a generated <see cref="VehiclePreset"/>
/// (axles derived from the chassis wheel locators, engine/transmission from the ETS2 accessory defs)
/// and a <see cref="VehicleController"/> that owns both.
/// <para>
/// The ETS2 model frame is +X right / +Z rear while the project body frame is +Z front / −X right, so
/// the visual root is rotated 180° about Y and shifted so that the body origin sits at the axle
/// centroid height (<see cref="Ets2CoachDriveDef.BodyOriginHeight"/>) above the ground. Because the
/// physics wheels are placed from the same locator transforms, the ETS2 wheel meshes line up with the
/// physical wheel centres by construction.
/// </para>
/// </summary>
public sealed class Ets2CoachDriveRig {
    /// <summary>Parsed overlay/physics description.</summary>
    public Ets2CoachDriveDef Def = new();

    /// <summary>Loaded ETS2 visual (null when loading failed).</summary>
    public Ets2BusVehicle? Visual;

    /// <summary>Visual root that was attached to <see cref="Vehicle"/> as its <c>VisualBody</c>.</summary>
    public Node3D? VisualRoot;

    /// <summary>Drivable physics body (null when building failed).</summary>
    public VehicleController? Vehicle;

    /// <summary>Generated physics preset (kept for diagnostics/tests).</summary>
    public VehiclePreset? Preset;

    /// <summary>
    /// Drives the ETS2 wheel meshes from the physics wheels (spin + steer). Null when the loader produced
    /// no wheel instances; the wheels then stay rigid children of the body.
    /// </summary>
    public Ets2CoachWheelVisuals? WheelVisuals;

    /// <summary>Axles in project order (front → tag), derived from the chassis wheel locators.</summary>
    public List<Ets2CoachAxleInfo> Axles = new();

    /// <summary>Non-fatal problems encountered while composing the rig.</summary>
    public List<string> Warnings = new();

    /// <summary>Fatal build error, empty when the rig is usable.</summary>
    public string Error = "";

    /// <summary>Mesh instance / triangle counts of the loaded coach body (ETS2 stats).</summary>
    public int MeshInstances;
    public int Triangles;

    /// <summary>Ground height the rig was placed at.</summary>
    public float GroundY;

    /// <summary>Height of the physics body origin above the ground.</summary>
    public float BodyOriginHeight;

    /// <summary>Coach AABB in ETS2 model space (position = min corner, ETS2 axes).</summary>
    public Aabb ModelBounds;
    public bool HasModelBounds;

    /// <summary>Transform applied to the ETS2 model root inside the physics body (Y-180 + offset).</summary>
    public Transform3D VisualTransform = Transform3D.Identity;

    /// <summary>True when the rig built a vehicle and a visual body.</summary>
    public bool Ok => Vehicle != null && VisualRoot != null && Error.Length == 0;

    /// <summary>
    /// Builds the rig. Never throws: on failure <see cref="Error"/> is set and the scene prints it (the
    /// dev scene then exits with a SKIP/PASS-equivalent code so a missing ETS2 install is not a test
    /// failure).
    /// <para><paramref name="definition"/> overrides the overlay unit read from <paramref name="gamePath"/>
    /// (the console vehicle switch uses it to keep the mod's physics knobs while pointing the rig at the
    /// coach definition the user asked for).</para>
    /// </summary>
    public static Ets2CoachDriveRig Build(IVirtualFileSystem vfs, Node parent, float groundY,
        string gamePath = "", bool readPlayerInput = true, string animation = "",
        Ets2CoachDriveDef? definition = null) {
        var rig = new Ets2CoachDriveRig { GroundY = groundY };
        try {
            BuildCore(rig, vfs, parent, groundY, gamePath, readPlayerInput, animation, definition);
        } catch (Exception exception) {
            rig.Error = $"{exception.GetType().Name}: {exception.Message}";
        }
        return rig;
    }

    static void BuildCore(Ets2CoachDriveRig rig, IVirtualFileSystem vfs, Node parent, float groundY,
        string gamePath, bool readPlayerInput, string animation, Ets2CoachDriveDef? definition) {
        rig.Def = definition ?? Ets2CoachDriveDef.Load(vfs, gamePath);
        if (!vfs.Exists(rig.Def.Ets2VehiclePath)) {
            rig.Error = $"ETS2 coach definition not mounted: '{rig.Def.Ets2VehiclePath}' " +
                        "(set BUS_DRIVER_ETS2_EXTRA + BUS_DRIVER_ETS2_MODE=extra, DLC bus)";
            return;
        }

        var options = new Ets2BusLoadOptions {
            IncludeInterior = rig.Def.IncludeInterior,
            IncludeAddons = rig.Def.IncludeAddons,
            UseVertexColors = true,
            PaintColorOverride = rig.Def.PaintColor,
            // Wheel locator rotation stays off: the chassis locators add a 180° rotation about the model Z
            // axis that turns every tyre inside-out (see Ets2BusLoadOptions.UseWheelLocatorRotation).
            // PMA hooks (M5): empty = rigs only, no playback. `wiper`/`doors`/`both` from the env
            // variable documented in docs/ets2-coach-drive.md.
            Animation = animation ?? "",
        };
        Ets2BusVehicle visual = Ets2BusVehicleLoader.Load(vfs, rig.Def.Ets2VehiclePath, options);
        rig.Visual = visual;
        if (visual.HasError || visual.Root == null) {
            rig.Error = "ETS2 coach visual load failed: " +
                        (visual.Errors.Count > 0 ? string.Join(" | ", visual.Errors) : "no root node");
            return;
        }

        // The loader may emit PMC collision proxies; the project body collider owns physics, so drop
        // them to avoid a second (static) collision body travelling with the visual.
        StripCollisionObjects(visual.Root);
        rig.MeshInstances = visual.MeshInstances;
        rig.Triangles = visual.Triangles;
        rig.Warnings.AddRange(visual.Warnings);

        var defLibrary = new Ets2DefLibrary(vfs);
        SiiUnit? chassis = LoadAccessoryUnit(defLibrary, visual, "chassis", "accessory_chassis_data");
        SiiUnit? engine = LoadAccessoryUnit(defLibrary, visual, "engine", "accessory_engine_data");
        SiiUnit? transmission = LoadAccessoryUnit(defLibrary, visual, "transm", "accessory_transmission_data");
        if (chassis == null) {
            rig.Warnings.Add("chassis accessory def not resolved; axle arrays fall back to locator order");
        }

        List<AxleGeometry> geometry = DeriveAxles(visual, rig.Warnings);
        if (geometry.Count < 2) {
            rig.Error = "chassis PMG exposes fewer than two wheel locator pairs; cannot place axles";
            return;
        }

        float bodyOriginHeight = Mathf.Clamp(rig.Def.BodyOriginHeight, 0.4f, 2.5f);
        rig.BodyOriginHeight = bodyOriginHeight;

        float cogHeight = (float)(chassis?.Double("cog_height") ?? 1.25);
        float[] kerb = ReadAxleArray(chassis, "kerb_weight", geometry.Count);
        bool[] powered = ReadAxleBools(chassis, "powered_axle", geometry.Count);
        bool[] steerable = ReadAxleBools(chassis, "steerable_axle", geometry.Count);
        float kerbSum = kerb.Sum();
        if (kerbSum <= 0f) {
            kerbSum = geometry.Count;
        }

        // Body origin XZ = weighted axle centroid, so the longitudinal centre of mass is exactly the
        // body origin and the physics body is symmetric about it.
        float modelAxleZ = 0f;
        for (int i = 0; i < geometry.Count; i++) {
            modelAxleZ += kerb[i] / kerbSum * geometry[i].ModelZ;
        }

        var preset = new VehiclePreset {
            DisplayName = "ETS2 coach (dlc_bus)",
            SourceSiiPath = rig.Def.SourcePath,
            Mass = Mathf.Max(rig.Def.Mass, 1000f),
            AutoCenterOfMass = false,
            CenterOfMass = new Vector3(0f, cogHeight - bodyOriginHeight, 0f),
            PitchTransferGain = 0f,
            DragArea = Mathf.Max(rig.Def.DragArea, 0.1f),
            MaxSteerAngle = Mathf.Clamp(rig.Def.MaxSteerAngle, 5f, 70f),
            HighSpeedSteerFactor = 0.25f,
            SteerSpeedReference = 22f,
            SteerRate = 120f,
            SteerHighSpeedRate = 18f,
            SteerSpeedCurveExponent = 1.6f,
            UseAckermann = true,
            MaxBrakeTorque = Mathf.Max(rig.Def.MaxBrakeTorque, 1000f),
            HandbrakeTorque = Mathf.Max(rig.Def.HandbrakeTorque, 1000f),
            BrakeResponseTime = 0.15f,
            DefaultFriction = FrictionPreset.Tarmac(),
            TireModel = new TireModelPreset { NominalLoad = 32000f, LoadSensitivity = 0.12f },
            BrakeSystem = new BrakeSystemPreset { FrontBrakeShare = 0.5f },
            DrivingAids = new DrivingAidsPreset {
                AbsEnabled = true,
                RetarderEnabled = true,
                RetarderLevels = Mathf.Max(1, (int)(transmission?.Int("retarder") ?? 3)),
                RetarderMaxTorque = 3000f,
                RetarderMinSpeedMs = 2f,
                RetarderFullEffectSpeedMs = 15f,
            },
        };
        preset.Engine = BuildEngine(engine, rig.Warnings);
        preset.Transmission = BuildTransmission(transmission, rig.Warnings);

        float totalWeight = preset.Mass * 9.81f;
        var axleInfos = new List<Ets2CoachAxleInfo>();
        for (int i = 0; i < geometry.Count; i++) {
            AxleGeometry geom = geometry[i];
            float share = Mathf.Max(kerb[i] / kerbSum, 0.05f);
            float designWheelLoad = totalWeight * share * 0.5f;
            // Spring force curve is smoothstep(compression); at the 35% rest compression the factor is
            // 0.28175, so this MaxForce lands the body at exactly VehicleSpawnHelper.RestCompression.
            float springMaxForce = designWheelLoad / 0.28175f;
            float travel = Mathf.Clamp(rig.Def.SuspensionTravel, 0.1f, 0.6f);
            float mountHeight = geom.Radius + travel * (1f - VehicleSpawnHelper.RestCompression) - bodyOriginHeight;
            bool steering = steerable[i];
            bool isPowered = powered[i];

            var wheel = new WheelPreset {
                Radius = geom.Radius,
                Width = isPowered ? 0.62f : 0.315f,
                Mass = isPowered ? 140f : 80f,
                SuspensionTravel = travel,
                SpringMaxForce = springMaxForce,
                LoadRating = designWheelLoad * 1.4f,
                RollingResistanceTorque = 95f,
                DamperBumpSlow = 12000f,
                DamperBumpFast = 6000f,
                DamperReboundSlow = 15000f,
                DamperReboundFast = 8000f,
                Friction = FrictionPreset.Tarmac(),
            };

            var axle = new AxlePreset {
                Name = $"Axle{i}",
                PositionZ = modelAxleZ - geom.ModelZ,
                MountHeight = mountHeight,
                TrackWidth = geom.TrackWidth,
                Wheel = wheel,
                IsSteering = steering,
                SteerCoefficient = steering ? (i == 0 ? 1f : rig.Def.TagSteerCoefficient) : 0f,
                IsPowered = isPowered,
                PowerBias = isPowered ? 1f : 0f,
                Differential = DifferentialType.LimitedSlip,
                BrakeCoefficient = i == 0 ? 1f : (steering ? 0.7f : 1f),
                HandbrakeCoefficient = isPowered ? 1f : 0f,
                AntiRollBarForce = i == 0 ? 30000f : (isPowered ? 38000f : 24000f),
            };
            preset.Axles.Add(axle);
            axleInfos.Add(new Ets2CoachAxleInfo {
                Index = i,
                Locator = geom.Locator,
                PositionZ = axle.PositionZ,
                MountHeight = axle.MountHeight,
                TrackWidth = axle.TrackWidth,
                Radius = axle.Wheel.Radius,
                IsSteering = steering,
                IsPowered = isPowered,
                SteerCoefficient = axle.SteerCoefficient,
                KerbWeight = kerb[i] / kerbSum * preset.Mass,
                SpringMaxForce = springMaxForce,
                WheelName = axle.Name,
            });
        }

        // Box collider from the coach AABB: keep it slightly inside the body and above the ground.
        if (visual.HasBounds) {
            Aabb bounds = visual.Bounds;
            rig.ModelBounds = bounds;
            rig.HasModelBounds = true;
            float top = Mathf.Min(rig.Def.ColliderTopHeight, bounds.Position.Y + bounds.Size.Y);
            float bottom = Mathf.Min(rig.Def.ColliderBottomHeight, top - 0.5f);
            float halfY = Mathf.Max((top - bottom) * 0.5f, 0.3f);
            preset.BodyColliderExtents = new Vector3(
                Mathf.Max(bounds.Size.X * 0.5f * rig.Def.ColliderWidthFactor, 0.5f),
                halfY,
                Mathf.Max(bounds.Size.Z * 0.5f * rig.Def.ColliderLengthFactor, 1f));
            preset.BodyColliderOffset = new Vector3(
                -(bounds.Position.X + bounds.Size.X * 0.5f),
                (top + bottom) * 0.5f - bodyOriginHeight,
                modelAxleZ - (bounds.Position.Z + bounds.Size.Z * 0.5f));
        }

        rig.Preset = preset;
        rig.Axles = axleInfos;

        var vehicle = new VehicleController {
            Name = "Ets2Coach",
            Preset = preset,
            ReadPlayerInput = readPlayerInput,
            AutoBuild = true,
        };
        parent.AddChild(vehicle);
        rig.Vehicle = vehicle;

        // Attach the ETS2 body: Y-180 maps ETS2 (+X right / +Z rear) onto project (+Z front / -X right),
        // and the offset puts the body origin at the axle centroid / body_origin_height above ground.
        Node3D root = visual.Root;
        if (root.GetParent() != null) {
            root.GetParent().RemoveChild(root);
        }
        root.Name = "Ets2CoachBody";
        var visualTransform = new Transform3D(
            new Basis(new Vector3(0f, 1f, 0f), Mathf.Pi),
            new Vector3(0f, -bodyOriginHeight, modelAxleZ));
        root.Transform = visualTransform;
        rig.VisualTransform = visualTransform;
        vehicle.AttachVisualBody(root);
        rig.VisualRoot = root;

        // Pair every chassis wheel locator group with its physical wheel and move the group under that
        // wheel's Visual child. The wheel hierarchy (WheelController.UpdateVisual) then supplies steering,
        // rolling and suspension travel — the same transform chain the project's own bus wheels use — and
        // the default cylinder visuals are replaced in the process.
        Ets2CoachWheelVisuals? wheelVisuals =
            Ets2CoachWheelVisuals.Attach(visual.WheelInstances, visualTransform, vehicle, rig.Warnings);
        if (wheelVisuals != null) {
            vehicle.AddChild(wheelVisuals);
            rig.WheelVisuals = wheelVisuals;
        } else {
            foreach (WheelController wheel in vehicle.GetWheels()) {
                wheel.ReplaceVisualMesh(new Node3D { Name = "RigidEts2Wheel" });
            }
            if (visual.WheelInstances.Count > 0) {
                rig.Warnings.Add("wheels: ETS2 wheel visuals could not be attached (no physical wheel matched)");
            }
        }

        VehicleSpawnHelper.PlaceAtRest(vehicle, groundY);
    }

    /// <summary>Removes PMC collision proxies (StaticBody3D/Area3D) from the loaded visual subtree.</summary>
    static void StripCollisionObjects(Node node) {
        var victims = new List<Node>();
        Collect(node, victims);
        foreach (Node victim in victims) {
            Node? parent = victim.GetParent();
            if (parent == null) {
                continue;
            }
            parent.RemoveChild(victim);
            victim.Free();
        }
        return;

        static void Collect(Node current, List<Node> found) {
            foreach (Node child in current.GetChildren()) {
                if (child is CollisionObject3D) {
                    found.Add(child);
                } else {
                    Collect(child, found);
                }
            }
        }
    }

    /// <summary>Reads one ETS2 accessory unit through the resolved vehicle chain.</summary>
    static SiiUnit? LoadAccessoryUnit(Ets2DefLibrary library, Ets2BusVehicle visual, string slot,
        string unitClass) {
        Ets2AccessorySlot? accessory = visual.Chain?.Get(slot);
        string path = accessory?.DataPath ?? "";
        if (string.IsNullOrWhiteSpace(path) || !library.Exists(path)) {
            return null;
        }
        try {
            SiiDocument document = library.Load(path);
            return document.Units.FirstOrDefault(u =>
                       string.Equals(u.ClassName, unitClass, StringComparison.OrdinalIgnoreCase))
                   ?? document.Units.FirstOrDefault();
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>Axis-aligned chassis wheel locator pair (left/right) recovered from the wheel instances.</summary>
    sealed class AxleGeometry {
        public string Locator = "";
        public float ModelX;
        public float ModelY;
        public float ModelZ;
        public float TrackWidth;
        public float Radius;
    }

    /// <summary>
    /// Recovers the axle layout from the chassis PMG wheel locators (the loader exposes one transform
    /// per wheel accessory side). Order is front → rear in project space (project +Z = front), which is
    /// also the ETS2 chassis <c>kerb_weight[]/powered_axle[]/steerable_axle[]</c> order.
    /// </summary>
    static List<AxleGeometry> DeriveAxles(Ets2BusVehicle visual, List<string> warnings) {
        // The loader names one locator per wheel *side* ("wheel_a_0" = left front, "wheel_a_1" =
        // right front), so pair the even/odd locator index of the same group letter into one axle.
        var pairs = new Dictionary<string, (Transform3D? Left, Transform3D? Right, string Locator)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (Ets2WheelInstance instance in visual.WheelInstances) {
            if (string.IsNullOrEmpty(instance.Locator) || !TryParseWheelLocator(instance.Locator, out string letter, out int index)) {
                continue;
            }
            string key = $"{letter}_{index - index % 2}";
            pairs.TryGetValue(key, out var pair);
            if (index % 2 == 0) {
                pair.Left = instance.Transform;
            } else {
                pair.Right = instance.Transform;
            }
            pair.Locator = key;
            pairs[key] = pair;
        }

        var result = new List<AxleGeometry>();
        foreach (KeyValuePair<string, (Transform3D? Left, Transform3D? Right, string Locator)> entry in pairs) {
            if (entry.Value.Left is not { } left || entry.Value.Right is not { } right) {
                continue;
            }
            Vector3 leftOrigin = left.Origin;
            Vector3 rightOrigin = right.Origin;
            float track = Mathf.Abs(leftOrigin.X - rightOrigin.X);
            if (track < 0.3f || track > 4f) {
                warnings.Add($"wheel locator '{entry.Key}' has implausible track width {track:0.###} m; skipped");
                continue;
            }
            Vector3 centre = (leftOrigin + rightOrigin) * 0.5f;
            float radius = Mathf.Clamp(centre.Y, 0.25f, 0.9f);
            result.Add(new AxleGeometry {
                Locator = entry.Value.Locator,
                ModelX = centre.X,
                ModelY = centre.Y,
                ModelZ = centre.Z,
                TrackWidth = track,
                Radius = radius,
            });
        }

        // ETS2 model space has +Z = rear, so ascending model Z is front → drive → tag, matching the
        // chassis def's kerb_weight[]/powered_axle[]/steerable_axle[] order.
        result.Sort((a, b) => a.ModelZ.CompareTo(b.ModelZ));
        return result;
    }

    /// <summary>Parses a chassis wheel locator name <c>wheel_&lt;letter&gt;_&lt;index&gt;</c>.</summary>
    static bool TryParseWheelLocator(string locator, out string letter, out int index) {
        letter = "";
        index = 0;
        string[] parts = locator.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !string.Equals(parts[0], "wheel", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        letter = parts[1].ToLowerInvariant();
        return int.TryParse(parts[2], out index) && index >= 0 && index < 8;
    }

    static float[] ReadAxleArray(SiiUnit? unit, string name, int count) {
        var values = new float[count];
        if (unit == null) {
            for (int i = 0; i < count; i++) {
                values[i] = 1f;
            }
            return values;
        }
        IReadOnlyList<double> doubles = unit.Doubles(name);
        for (int i = 0; i < count; i++) {
            values[i] = i < doubles.Count ? (float)doubles[i] : (i == 0 ? 1f : 0f);
        }
        return values;
    }

    static bool[] ReadAxleBools(SiiUnit? unit, string name, int count) {
        var values = new bool[count];
        if (unit == null) {
            for (int i = 0; i < count; i++) {
                values[i] = i == 1;
            }
            return values;
        }
        IReadOnlyList<bool> bools = unit.Bools(name);
        for (int i = 0; i < count; i++) {
            values[i] = i < bools.Count ? bools[i] : (i == 1);
        }
        return values;
    }

    /// <summary>Builds the diesel engine preset from the ETS2 <c>accessory_engine_data</c> unit.</summary>
    static EnginePreset BuildEngine(SiiUnit? unit, List<string> warnings) {
        var preset = new EnginePreset {
            MaxTorque = 2650f,
            IdleRpm = 550f,
            MaxRpm = 2100f,
            PeakTorqueRpm = 1100f,
            EngineBrakingCoeff = 1.2f,
            Inertia = 4f,
            IdleTorqueFraction = 0.55f,
            MaxRpmTorqueFraction = 0.70f,
            EngineFrictionTorque = 80f,
            IdleGovernorGain = 3f,
            IdleCreepTorque = 60f,
            ExhaustBrakeTorque = 420f,
        };
        if (unit == null) {
            warnings.Add("engine accessory def not resolved; using MAN d2676_382 defaults");
            return preset;
        }

        float maxTorque = (float)(unit.Double("torque") ?? preset.MaxTorque);
        float maxRpm = (float)(unit.Double("rpm_limit") ?? preset.MaxRpm);
        preset.MaxTorque = Mathf.Max(maxTorque, 100f);
        preset.MaxRpm = Mathf.Max(maxRpm, 800f);
        preset.IdleRpm = Mathf.Clamp(preset.MaxRpm * 0.26f, 450f, 700f);

        IReadOnlyList<double> curve = ReadTorqueCurve(unit);
        if (curve.Count >= 4) {
            var points = new List<Vector2>();
            for (int i = 0; i + 1 < curve.Count; i += 2) {
                float rpm = (float)curve[i];
                float fraction = (float)curve[i + 1];
                float x = Mathf.Clamp((rpm - preset.IdleRpm) / Mathf.Max(preset.MaxRpm - preset.IdleRpm, 1f), 0f, 1f);
                if (points.Count > 0 && x <= points[^1].X) {
                    continue;
                }
                points.Add(new Vector2(x, Mathf.Clamp(fraction, 0f, 1f)));
            }
            if (points.Count >= 2) {
                var built = new Curve();
                foreach (Vector2 point in points) {
                    built.AddPoint(point);
                }
                preset.TorqueCurve = built;
                // Peak of the ETS2 curve (the plateau 930-1350 rpm) is the project's peak torque rpm.
                preset.PeakTorqueRpm = Mathf.Lerp(preset.IdleRpm, preset.MaxRpm, 0.55f);
            }
        }
        return preset;
    }

    /// <summary>Builds the AMT gearbox preset from the ETS2 <c>accessory_transmission_data</c> unit.</summary>
    /// <summary>
    /// Reads the ETS2 <c>torque_curve[]</c> array, whose elements are <c>(rpm, fraction)</c> tuples
    /// (a flat <c>Doubles</c> read returns nothing because each value keeps its parentheses).
    /// Returns the flattened rpm/fraction pairs.
    /// </summary>
    static List<double> ReadTorqueCurve(SiiUnit unit) {
        var values = new List<double>();
        foreach (SiiField field in unit.All("torque_curve")) {
            string raw = field.Value.Trim();
            if (raw.Length >= 2 && raw[0] == '(' && raw[^1] == ')') {
                raw = raw.Substring(1, raw.Length - 2);
            }
            foreach (string part in raw.Split(',')) {
                if (SiiUnit.TryParseDouble(part.Trim(), out double value)) {
                    values.Add(value);
                }
            }
        }
        if (values.Count == 0) {
            values.AddRange(unit.Doubles("torque_curve"));
        }
        return values;
    }

    static TransmissionPreset BuildTransmission(SiiUnit? unit, List<string> warnings) {
        var preset = new TransmissionPreset {
            ForwardGearRatios = new[] { 16.69f, 12.92f, 9.93f, 7.67f, 5.9f, 4.57f, 3.66f, 2.83f, 2.17f, 1.68f, 1.29f, 1f },
            ReverseGearRatio = 15.54f,
            FinalDriveRatio = 2.53f,
            Efficiency = 0.92f,
            UpshiftRpm = 1600f,
            DownshiftRpm = 1000f,
            UpshiftThrottleBoostRpm = 400f,
            DownshiftThrottleBoostRpm = 100f,
            ThrottleShiftCurve = 1.2f,
            KickdownThrottle = 0.75f,
            KickdownDownshiftRpm = 1100f,
            ShiftTime = 0.5f,
            PostShiftBan = 1f,
            MinUpshiftSpeed = 2f,
            Automatic = true,
            // ETS2 TipMatic is an automated manual (no hydraulic torque converter); the project's
            // automatic clutch supplies the launch behaviour instead.
            TorqueConverterEnabled = false,
        };
        if (unit == null) {
            warnings.Add("transmission accessory def not resolved; using TipMatic 12 26 DD R defaults");
            return preset;
        }

        IReadOnlyList<double> forward = unit.Doubles("ratios_forward");
        if (forward.Count >= 2) {
            preset.ForwardGearRatios = forward
                .Where(ratio => Math.Abs(ratio) > 1e-6)
                .Select(ratio => (float)Math.Abs(ratio))
                .ToArray();
        }
        IReadOnlyList<double> reverse = unit.Doubles("ratios_reverse");
        if (reverse.Count > 0) {
            preset.ReverseGearRatio = (float)Math.Abs(reverse[0]);
        }
        double differential = unit.Double("differential_ratio") ?? 0.0;
        if (differential > 0.5) {
            preset.FinalDriveRatio = (float)differential;
        }
        return preset;
    }
}
