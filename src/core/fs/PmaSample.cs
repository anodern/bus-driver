using System;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>
/// A quaternion as stored in a <c>.pma</c> animation record: <b>(w, x, y, z)</b>, unit length.
///
/// <para>The component order was fixed by the data itself: every animated single-axis rotation in
/// the shipped files is stored with a zero <c>x</c>/<c>y</c>/<c>z</c> and a non-zero <c>w</c> that
/// decreases smoothly towards the rotation's half-angle (e.g. a 90° door opening reaches
/// <c>w = cos(45°) = 0.7071</c>), and the <c>(w, x, y, z)</c> reading is the only one that makes the
/// per-frame series continuous. The <c>(x, y, z, w)</c> reading would place <c>w = 0</c> (a 180°
/// flip) on the very first step of every door, wiper and rotor animation.</para>
/// </summary>
public readonly struct PmaQuat {
    public readonly float W;
    public readonly float X;
    public readonly float Y;
    public readonly float Z;

    public PmaQuat(float w, float x, float y, float z) {
        W = w;
        X = x;
        Y = y;
        Z = z;
    }

    public static PmaQuat Identity => new(1f, 0f, 0f, 0f);

    /// <summary>Euclidean norm; 1.0 for every quaternion actually stored in the shipped files.</summary>
    public float Length => MathF.Sqrt(W * W + X * X + Y * Y + Z * Z);

    /// <summary>Absolute deviation from unit length — the classic rotation-encoding test.</summary>
    public float NormError => MathF.Abs(Length - 1f);

    /// <summary>Rotation angle in degrees, computed from <c>|w|</c> (double cover safe).</summary>
    public float AngleDegrees {
        get {
            float w = MathF.Min(1f, MathF.Abs(W));
            return 2f * MathF.Acos(w) * (180f / MathF.PI);
        }
    }

    public override string ToString() => $"({W:F4},{X:F4},{Y:F4},{Z:F4})";
}

/// <summary>
/// One decoded <c>.pma</c> body record — the transform of a single deformable part (a PMG
/// <c>bone</c>, i.e. one rigid piece of the model: door leaf, wiper arm, rotor blade, flag rib, …)
/// at a single animation frame.
///
/// <para><b>Byte layout, verified on all 47 shipped files</b> (see <see cref="PmaFile"/>):</para>
/// <code>
/// +0x00  f32[4]  AuxRotation  second unit quaternion   (role unresolved — identity in 7903/8102 records)
/// +0x10  f32[4]  Rotation     the animated local rotation, bind pose included
/// +0x20  f32[3]  Position     local translation of the part
/// +0x2C  f32[3]  Scale        local scale (always uniform: x == y == z)
/// </code>
///
/// <para><b>Evidence that <see cref="Rotation"/> is the animation channel and
/// <see cref="AuxRotation"/> is not.</b> <c>Rotation</c> sweeps smoothly and symmetrically through
/// the whole range of the motion (rotor/flag/door/wiper: 0° → 88° → 0°, up to 178° for the UFO),
/// mirrors correctly between left/right parts, and its frame-0 value equals the part's stored bind
/// orientation. <c>AuxRotation</c> is exactly <c>(1,0,0,0)</c> in 7903 of 8102 records, is never
/// multiplied into the motion without destroying that smooth sweep, and in the 199 records where it
/// is not identity it is sporadic, axis aligned (avg 2.93 of its 4 components are bit-exact zero)
/// and unrelated to the neighbouring frames or to the PMG parent chain.</para>
///
/// <para><see cref="Position"/> and <see cref="Rotation"/> are <b>local</b> (relative to the parent
/// part): in <c>flag_wind.pma</c> the frame-0 translation of every channel equals the sibling
/// <c>flags.pmg</c> bone's local translation, and the accumulated chain (root y = -5.49, first rib
/// y = +22.486) lands inside the mesh AABB (y ∈ [-0.72, 19.28] … rib chain), which a model-space
/// reading would not.</para>
/// </summary>
public readonly struct PmaSample {
    public readonly PmaQuat AuxRotation;
    public readonly PmaQuat Rotation;
    public readonly Vec3 Position;
    public readonly Vec3 Scale;

    public PmaSample(PmaQuat auxRotation, PmaQuat rotation, Vec3 position, Vec3 scale) {
        AuxRotation = auxRotation;
        Rotation = rotation;
        Position = position;
        Scale = scale;
    }

    public override string ToString() =>
        $"rot={Rotation} aux={AuxRotation} pos=({Position.x:F4},{Position.y:F4},{Position.z:F4}) " +
        $"scale=({Scale.x:F4},{Scale.y:F4},{Scale.z:F4})";
}
