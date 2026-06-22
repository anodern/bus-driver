using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Code-built default presets so the system is usable without authoring .tres files. Geometry uses
/// the +Z forward convention. Values are representative of a European 6x4 tractor and a tri-axle
/// semi-trailer and are intended as a tuning starting point.
/// </summary>
public static class VehiclePresetFactory {
    private static WheelPreset SteerWheel() => new() {
        Radius = 0.52f,
        Width = 0.38f,
        Mass = 90f,
        SuspensionTravel = 0.35f,
        // ~2.2x static load per steer wheel (8000 kg / 2 axles share).
        SpringMaxForce = 48000f,
        DamperBumpSlow = 14000f,
        DamperBumpFast = 22000f,
        DamperReboundSlow = 16000f,
        DamperReboundFast = 24000f,
        LoadRating = 50000f,
        RollingResistanceTorque = 70f,
    };

    private static WheelPreset DriveWheel() => new() {
        Radius = 0.52f,
        Width = 0.60f, // dual tires combined
        Mass = 140f,
        SuspensionTravel = 0.32f,
        SpringMaxForce = 40000f,
        DamperBumpSlow = 22000f,
        DamperBumpFast = 32000f,
        DamperReboundSlow = 26000f,
        DamperReboundFast = 34000f,
        LoadRating = 90000f,
        RollingResistanceTorque = 95f,
    };

    private static WheelPreset TrailerWheel() => new() {
        Radius = 0.50f,
        Width = 0.55f,
        Mass = 120f,
        SuspensionTravel = 0.36f,
        SpringMaxForce = 55000f,
        DamperBumpSlow = 20000f,
        DamperBumpFast = 30000f,
        DamperReboundSlow = 24000f,
        DamperReboundFast = 32000f,
        LoadRating = 85000f,
        RollingResistanceTorque = 95f,
    };

    /// <summary>A 6x4 tractor unit: front steering axle, two driven rear axles with dual tires.</summary>
    public static VehiclePreset Tractor6x4() {
        var preset = new VehiclePreset {
            DisplayName = "6x4 Tractor",
            Mass = 8000f,
            CenterOfMass = new Vector3(0f, 0.2f, -0.6f),
            // Keep the box bottom above wheel contact so the chassis collider does not land first.
            BodyColliderExtents = new Vector3(1.25f, 0.75f, 3.1f),
            BodyColliderOffset = new Vector3(0f, 1.05f, 0f),
            DragArea = 6.5f,
            DefaultFriction = FrictionPreset.Tarmac(),
            Engine = new EnginePreset { MaxTorque = 2400f, IdleRpm = 600f, MaxRpm = 2200f, PeakTorqueRpm = 1150f },
            Transmission = new TransmissionPreset(),
            MaxSteerAngle = 38f,
        };

        preset.Axles.Add(new AxlePreset {
            Name = "Front",
            PositionZ = 1.9f,
            MountHeight = 0.30f,
            TrackWidth = 2.0f,
            Wheel = SteerWheel(),
            IsSteering = true,
            SteerCoefficient = 1f,
            BrakeCoefficient = 0.9f,
            HandbrakeCoefficient = 0f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Drive1",
            PositionZ = -1.4f,
            MountHeight = 0.30f,
            TrackWidth = 1.85f,
            Wheel = DriveWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.LimitedSlip,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Drive2",
            PositionZ = -2.75f,
            MountHeight = 0.30f,
            TrackWidth = 1.85f,
            Wheel = DriveWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.LimitedSlip,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
        });

        return preset;
    }

    /// <summary>A tri-axle semi-trailer: no drive, brakes slaved to the towing vehicle.</summary>
    public static VehiclePreset SemiTrailer() {
        var preset = new VehiclePreset {
            DisplayName = "Tri-axle Semi-trailer",
            IsTrailer = true,
            Mass = 15000f,
            CenterOfMass = new Vector3(0f, 0.3f, -1.0f),
            BodyColliderExtents = new Vector3(1.3f, 1.2f, 6.5f),
            BodyColliderOffset = new Vector3(0f, 1.75f, 0f),
            DragArea = 8.0f,
            DefaultFriction = FrictionPreset.Tarmac(),
            MaxSteerAngle = 0f,
            MaxBrakeTorque = 16000f,
            HandbrakeTorque = 18000f,
        };

        float[] axleZ = { -3.8f, -4.9f, -6.0f };
        for (int i = 0; i < axleZ.Length; i++) {
            preset.Axles.Add(new AxlePreset {
                Name = $"Trailer{i + 1}",
                PositionZ = axleZ[i],
                MountHeight = 0.30f,
                TrackWidth = 1.85f,
                Wheel = TrailerWheel(),
                IsSteering = false,
                IsPowered = false,
                BrakeCoefficient = 1f,
                HandbrakeCoefficient = 1f,
            });
        }

        return preset;
    }

    private static WheelPreset BusRearWheel() => new() {
        Radius = 0.52f,
        Width = 0.55f,
        Mass = 110f,
        SuspensionTravel = 0.34f,
        SpringMaxForce = 100000f,
        DamperBumpSlow = 24000f,
        DamperBumpFast = 34000f,
        DamperReboundSlow = 28000f,
        DamperReboundFast = 36000f,
        LoadRating = 95000f,
        RollingResistanceTorque = 85f,
    };

    /// <summary>Two-axle city bus: front steer, rear drive. Default geometry until PMG locators override.</summary>
    public static VehiclePreset CityBus2Axle() {
        var preset = new VehiclePreset {
            DisplayName = "City Bus",
            Mass = 13500f,
            CenterOfMass = new Vector3(0f, 1.0f, -0.3f),
            CenterOfMassHeightRatio = 0.42f,
            CenterOfMassLongitudinalRatio = 0.42f,
            AutoCenterOfMass = true,
            BodyColliderExtents = new Vector3(1.3f, 1.35f, 6.0f),
            BodyColliderOffset = new Vector3(0f, 1.1f, 0f),
            DragArea = 7.5f,
            DefaultFriction = FrictionPreset.Tarmac(),
            Engine = new EnginePreset { MaxTorque = 1800f, IdleRpm = 600f, MaxRpm = 2200f, PeakTorqueRpm = 1200f },
            Transmission = new TransmissionPreset(),
            MaxSteerAngle = 48f,
            MaxBrakeTorque = 20000f,
        };

        preset.Axles.Add(new AxlePreset {
            Name = "Front",
            PositionZ = 3.2f,
            MountHeight = 0.75f,
            TrackWidth = 2.06f,
            Wheel = SteerWheel(),
            IsSteering = true,
            SteerCoefficient = 1f,
            BrakeCoefficient = 0.85f,
        });
        preset.Axles.Add(new AxlePreset {
            Name = "Rear",
            PositionZ = -2.8f,
            MountHeight = 0.75f,
            TrackWidth = 1.86f,
            // Bus rear axle carries most of the mass — use a stiffer wheel than the 6×4 drive tire.
            Wheel = BusRearWheel(),
            IsPowered = true,
            PowerBias = 1f,
            Differential = DifferentialType.Open,
            BrakeCoefficient = 1f,
            HandbrakeCoefficient = 1f,
        });

        return preset;
    }
}
