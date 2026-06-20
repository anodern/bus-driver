using System;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Tire friction surface defined by the short (simplified) version of Pacejka's Magic Formula.
/// Produces a normalized friction value [0..~D] from a slip value.
///   F(slip) = D * sin(C * atan(B*s - E*(B*s - atan(B*s))))
/// Ported from NWH Common FrictionPreset. Saved/edited as a .tres Resource.
/// </summary>
[GlobalClass]
public partial class FrictionPreset : Resource {
    /// <summary>B, C, D, E parameters of the simplified Pacejka formula.</summary>
    [Export] public Vector4 Bcde = new(10f, 1.9f, 1.0f, 0.97f);

    /// <summary>Cached slip value at which friction peaks. Recomputed when parameters change.</summary>
    [Export] public float PeakSlip = 0.12f;

    private Vector4 _cachedBcde;
    private bool _peakValid;

    public float B => Bcde.X;
    public float C => Bcde.Y;
    public float D => Bcde.Z;
    public float E => Bcde.W;

    /// <summary>Evaluate the (positive) friction curve at the given absolute slip.</summary>
    public float Evaluate(float slip) {
        float t = slip < 0f ? -slip : slip;
        float b = Bcde.X;
        float c = Bcde.Y;
        float d = Bcde.Z;
        float e = Bcde.W;
        float bt = b * t;
        return d * Mathf.Sin(c * Mathf.Atan(bt - e * (bt - Mathf.Atan(bt))));
    }

    /// <summary>Returns the cached peak slip, recomputing it if the parameters changed.</summary>
    public float GetPeakSlip() {
        if (!_peakValid || _cachedBcde != Bcde) {
            RecomputePeak();
        }
        return PeakSlip;
    }

    private void RecomputePeak() {
        float peak = 0.12f;
        float yMax = 0f;
        for (float s = 0f; s < 1f; s += 0.005f) {
            float y = Evaluate(s);
            if (y > yMax) {
                yMax = y;
                peak = s;
            }
        }
        PeakSlip = peak < 1e-4f ? 0.12f : peak;
        _cachedBcde = Bcde;
        _peakValid = true;
    }

    /// <summary>Builds a tarmac-like preset (high grip, sharp peak).</summary>
    public static FrictionPreset Tarmac() => new() { Bcde = new Vector4(10f, 1.9f, 1.0f, 0.97f) };

    /// <summary>Builds a gravel-like preset (lower peak, broader plateau).</summary>
    public static FrictionPreset Gravel() => new() { Bcde = new Vector4(9f, 2.3f, 0.82f, 1.0f) };

    /// <summary>Builds a wet/ice-like preset (low grip).</summary>
    public static FrictionPreset Ice() => new() { Bcde = new Vector4(4f, 2.0f, 0.35f, 1.0f) };

    /// <summary>
    /// Builds a friction preset from an SII Pacejka coefficient array (ETS-style a[]).
    /// The full a[] LUT is non-trivial to map exactly; we approximate the BCDE shape from
    /// the available peak/stiffness coefficients and fall back to a tarmac default otherwise.
    /// </summary>
    public static FrictionPreset FromPacejkaCoefficients(float[] a) {
        if (a == null || a.Length == 0) {
            return Tarmac();
        }
        // Heuristic mapping. a[1]~peak factor (D), a[3]~shape, others scale stiffness.
        float d = a.Length > 1 && a[1] > 0.01f ? Mathf.Clamp(a[1], 0.3f, 1.6f) : 1.0f;
        float b = a.Length > 3 && Mathf.Abs(a[3]) > 0.01f ? Mathf.Clamp(Mathf.Abs(a[3]), 4f, 18f) : 10f;
        return new FrictionPreset { Bcde = new Vector4(b, 1.9f, d, 0.97f) };
    }
}
