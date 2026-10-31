using System;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>Creates the physical model for a validated definition. Fails loudly for unimplemented kinds.</summary>
public static class TransmissionModelFactory {
    public static ITransmissionModel Create(TransmissionDefinition definition) {
        if (definition == null) {
            throw new ArgumentNullException(nameof(definition));
        }
        return definition.Kind switch {
            TransmissionKind.PlanetaryAt => new PlanetaryAtModel(definition),
            TransmissionKind.Amt => new AmtModel(definition),
            // Manual (MT) shares the AMT mechanics; only the C1 control authority differs (clutch pedal).
            TransmissionKind.Manual => new AmtModel(definition),
            TransmissionKind.Dct => new DctModel(definition),
            TransmissionKind.Cvt => new CvtModel(definition),
            TransmissionKind.SingleSpeed => new SingleSpeedModel(definition),
            TransmissionKind.LegacyDiscrete => throw new TransmissionConfigurationException(
                $"{definition.Id}: legacy_discrete is not a physical model"),
            _ => throw new TransmissionConfigurationException($"{definition.Id}: unsupported kind {definition.Kind}"),
        };
    }

    /// <summary>True when the kind has a complete physical implementation in this build.</summary>
    public static bool IsPhysical(TransmissionKind kind) => kind
        is TransmissionKind.PlanetaryAt or TransmissionKind.Amt or TransmissionKind.Manual
        or TransmissionKind.Dct or TransmissionKind.Cvt or TransmissionKind.SingleSpeed;
}
