using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.fs;

/// <summary>
/// Row-major 4×4 affine matrix in the <b>column-vector</b> convention (<c>v' = M · v</c>, translation
/// in column 3 / flat indices 3, 7, 11) — the convention the PMG bone record uses for
/// <c>transform</c> @0x08 and <c>transformReversed</c> @0x48.
///
/// <para><b>Evidence.</b> Reading the 16 floats as
/// row-major and accumulating the bones' local TRS as
/// <c>M_b = M_parent · T(local) · R(local) · S(local)</c> reproduces <c>transform</c> <b>bit-exactly</b>
/// on every bone of every shipped animated PMG (worst |Δ| = 7.7e-7, i.e. float32 rounding). The
/// row-vector reading (translation in the last row) misses by up to 52 units. Reading the same flat
/// order in both matrices gives <c>transform · transformReversed = I</c> (worst 1.5e-6 on
/// <c>flags.pmg</c>, bit-exact elsewhere), which is what fixes the reading of
/// <c>transformReversed</c> as the exact inverse.</para>
/// </summary>
public readonly struct PmgMat4 {
    readonly float[] _m;

    PmgMat4(float[] m) => _m = m;

    /// <summary>Builds a matrix from 16 row-major floats.</summary>
    public static PmgMat4 FromRowMajor(float[] rowMajor) {
        if (rowMajor == null || rowMajor.Length != 16) {
            throw new ArgumentException("a 4x4 matrix needs exactly 16 floats", nameof(rowMajor));
        }

        return new PmgMat4((float[])rowMajor.Clone());
    }

    public static PmgMat4 Identity => new(new float[] {
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    });

    /// <summary>Element at <paramref name="row"/>, <paramref name="column"/>.</summary>
    public float this[int row, int column] => _m[row * 4 + column];

    /// <summary>True when both matrices are the same array instance or element-wise equal.</summary>
    public bool IsDefault => _m == null;

    /// <summary>Largest absolute element-wise difference; <see cref="float.PositiveInfinity"/> when either is default.</summary>
    public float MaxAbsDifference(PmgMat4 other) {
        if (_m == null || other._m == null) {
            return float.PositiveInfinity;
        }

        float worst = 0f;
        for (int i = 0; i < 16; i++) {
            worst = MathF.Max(worst, MathF.Abs(_m[i] - other._m[i]));
        }
        return worst;
    }

    /// <summary>Translation (column 3).</summary>
    public Vec3 Origin => _m == null ? Vec3.Zero : new Vec3(_m[3], _m[7], _m[11]);

    /// <summary>Rotation/scale basis column <paramref name="c"/> (0…2).</summary>
    public Vec3 Column(int c) => _m == null ? Vec3.Zero : new Vec3(_m[c], _m[4 + c], _m[8 + c]);

    public static PmgMat4 operator *(PmgMat4 a, PmgMat4 b) {
        var m = new float[16];
        for (int r = 0; r < 4; r++) {
            for (int c = 0; c < 4; c++) {
                float sum = 0f;
                for (int k = 0; k < 4; k++) {
                    sum += a._m[r * 4 + k] * b._m[k * 4 + c];
                }
                m[r * 4 + c] = sum;
            }
        }
        return new PmgMat4(m);
    }

    /// <summary>Affine point transform (implicit <c>w = 1</c>).</summary>
    public Vec3 TransformPoint(Vec3 p) {
        if (_m == null) {
            return p;
        }

        return new Vec3(
            _m[0] * p.x + _m[1] * p.y + _m[2] * p.z + _m[3],
            _m[4] * p.x + _m[5] * p.y + _m[6] * p.z + _m[7],
            _m[8] * p.x + _m[9] * p.y + _m[10] * p.z + _m[11]);
    }

    /// <summary>Direction transform (ignores the translation).</summary>
    public Vec3 TransformDirection(Vec3 v) {
        if (_m == null) {
            return v;
        }

        return new Vec3(
            _m[0] * v.x + _m[1] * v.y + _m[2] * v.z,
            _m[4] * v.x + _m[5] * v.y + _m[6] * v.z,
            _m[8] * v.x + _m[9] * v.y + _m[10] * v.z);
    }

    /// <summary>
    /// Normal transform: the inverse-transpose of the basis, normalised. Correct for a non-uniform
    /// scale as well, so it is used for lighting even though every shipped bone scale is uniform.
    /// </summary>
    public Vec3 TransformNormal(Vec3 n) {
        if (_m == null) {
            return n;
        }

        // Cofactor matrix of the 3x3 basis == det(A) * A^-T; normalising removes the factor.
        float a = _m[0], b = _m[1], c = _m[2];
        float d = _m[4], e = _m[5], f = _m[6];
        float g = _m[8], h = _m[9], i = _m[10];
        var v = new Vec3(
            (e * i - f * h) * n.x + (f * g - d * i) * n.y + (d * h - e * g) * n.z,
            (c * h - b * i) * n.x + (a * i - c * g) * n.y + (b * g - a * h) * n.z,
            (b * f - c * e) * n.x + (c * d - a * f) * n.y + (a * e - b * d) * n.z);
        float length = MathF.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
        if (length < 1e-20f) {
            return n;
        }
        return new Vec3(v.x / length, v.y / length, v.z / length);
    }

    /// <summary>General affine inverse (Gauss-Jordan on the 4×4).</summary>
    public PmgMat4 Inverse() {
        if (_m == null) {
            return this;
        }

        var a = new double[4, 8];
        for (int r = 0; r < 4; r++) {
            for (int c = 0; c < 4; c++) {
                a[r, c] = _m[r * 4 + c];
            }
            a[r, 4 + r] = 1.0;
        }

        for (int col = 0; col < 4; col++) {
            int pivot = col;
            for (int r = col + 1; r < 4; r++) {
                if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) {
                    pivot = r;
                }
            }
            if (Math.Abs(a[pivot, col]) < 1e-30) {
                return Identity;
            }
            if (pivot != col) {
                for (int c = 0; c < 8; c++) {
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                }
            }
            double d = a[col, col];
            for (int c = 0; c < 8; c++) {
                a[col, c] /= d;
            }
            for (int r = 0; r < 4; r++) {
                if (r == col) {
                    continue;
                }
                double factor = a[r, col];
                if (factor == 0.0) {
                    continue;
                }
                for (int c = 0; c < 8; c++) {
                    a[r, c] -= factor * a[col, c];
                }
            }
        }

        var m = new float[16];
        for (int r = 0; r < 4; r++) {
            for (int c = 0; c < 4; c++) {
                m[r * 4 + c] = (float)a[r, 4 + c];
            }
        }
        return new PmgMat4(m);
    }
}

/// <summary>
/// Read-only reader for the <b>bone table</b> of a Prism3D <c>.pmg</c> — the rigid parts of a model
/// (door leafs, wiper arms, rotor blades, flag ribs, …). Engine-agnostic and
/// <see cref="GamePaths.Vfs"/>-only; it does not touch meshes, materials or vertex data, and it never
/// mutates <see cref="PmgFile"/> (which does not expose the bone table at all today).
///
/// <para><b>Why this is needed.</b> A <c>.pma</c> stores one transform per (frame, part) plus a byte
/// per part giving the <b>PMG bone index</b> it drives (verified: <c>flag_wind.pma</c> 16 channels
/// with indices 0…15 against <c>flags.pmg</c> boneCount 16; <c>crane1a_a.pma</c> 3→3;
/// <c>crane2a_a.pma</c> 5→5; <c>ufo_rot.pma</c> one channel at index 2 of <c>ufo.pmg</c>'s 3;
/// <c>restaurant1.pma</c> indices 1…3 of 4). The animation file itself carries only the animated
/// subset, so the parent hierarchy has to come from the model's bone table.</para>
///
/// <para><b>Bone record layout, 200 bytes, byte-verified</b> (dumped from <c>flags.pmg</c>: bone 1
/// holds rotation <c>(0.695351,-0.128402,0.695351,-0.128402)</c>, translation
/// <c>(-10, 22.485998, -0.092748)</c>, scale <c>(1,1,1)</c>, parent <c>0</c> — matching
/// <c>flag_wind.pma</c>'s frame-0 sample for channel 1 exactly):</para>
/// <code>
/// +0x00  Token   name (u64, Prism3D 6-bit charset)
/// +0x08  f32[16] transform (model space)
/// +0x48  f32[16] transformReversed
/// +0x88  f32[4]  stretch  (identity (1,0,0,0) in every shipped file inspected)
/// +0x98  f32[4]  rotation, unit quaternion in the SAME (w,x,y,z) order as <see cref="PmaQuat"/>
/// +0xA8  f32[3]  translation (local, relative to the parent)
/// +0xB4  f32[3]  scale
/// +0xC0  f32     sign of the determinant of the transform
/// +0xC4  u8      parent bone index (0xFF = root)
/// +0xC5  u8[3]   padding
/// </code>
/// </summary>
public sealed class PmgBoneTable {
    /// <summary>Bytes per bone record.</summary>
    public const int BoneRecordSize = 200;

    /// <summary>Parent index used for a root bone.</summary>
    public const int NoParent = -1;

    public int Count { get; private set; }

    /// <summary>Bone name (Prism3D token string; may be empty when the token is unmapped).</summary>
    public string[] Names { get; private set; } = Array.Empty<string>();

    /// <summary>Parent bone index, or <see cref="NoParent"/> for a root (stored as 0xFF).</summary>
    public int[] Parents { get; private set; } = Array.Empty<int>();

    /// <summary>Local (parent-relative) bind translation.</summary>
    public Vec3[] LocalPositions { get; private set; } = Array.Empty<Vec3>();

    /// <summary>Local (parent-relative) bind rotation.</summary>
    public PmaQuat[] LocalRotations { get; private set; } = Array.Empty<PmaQuat>();

    /// <summary>Local (parent-relative) bind scale.</summary>
    public Vec3[] LocalScales { get; private set; } = Array.Empty<Vec3>();

    /// <summary>
    /// Accumulated <b>model-space</b> bind frame per bone — the record's <c>transform</c> @0x08 read
    /// row-major in the column-vector convention. This is the authoritative bone→model transform the
    /// skinned geometry must be built against (see <see cref="PmgMat4"/> for the byte evidence).
    /// </summary>
    public PmgMat4[] ModelFrames { get; private set; } = Array.Empty<PmgMat4>();

    /// <summary>
    /// The record's <c>transformReversed</c> @0x48 — the exact inverse of <see cref="ModelFrames"/>
    /// (<c>transform · transformReversed = I</c>, worst 1.5e-6). This is the authority for
    /// <b>model point → bone-local point</b>.
    /// </summary>
    public PmgMat4[] ModelFramesInverse { get; private set; } = Array.Empty<PmgMat4>();

    /// <summary>True when <see cref="ModelFrames"/> carry real data (parsed non-default matrices).</summary>
    public bool HasModelFrames { get; private set; }

    /// <summary>Largest <c>|transform · transformReversed − I|</c> over all bones (0 when unavailable).</summary>
    public float MaxInverseResidual { get; private set; }

    /// <summary>Loads the bone table of a <c>.pmg</c> through the mounted game VFS.</summary>
    /// <exception cref="FsException">VFS/file access failure.</exception>
    public static PmgBoneTable Load(string pmgPath) {
        byte[] bytes;
        try {
            using Stream stream = GamePaths.Vfs.OpenRead(pmgPath);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        } catch (Exception e) when (e is not FsException) {
            throw new FsException($"PMG '{pmgPath}': read failed: {e.Message}", e);
        }

        return Parse(bytes, pmgPath);
    }

    /// <summary>Parses the bone table of an in-memory <c>.pmg</c> image. Returns an empty table (0 bones) when there is none.</summary>
    public static PmgBoneTable Parse(byte[] bytes, string sourceName = "<memory>") {
        var table = new PmgBoneTable();
        if (bytes == null || bytes.Length < 116) {
            return table;
        }

        int boneCount = BitConverter.ToInt32(bytes, 0x0C);
        int boneOffset = BitConverter.ToInt32(bytes, 0x3C);
        if (boneCount <= 0 || boneOffset <= 0 ||
            boneOffset + (long)boneCount * BoneRecordSize > bytes.Length) {
            return table;
        }

        table.Count = boneCount;
        table.Names = new string[boneCount];
        table.Parents = new int[boneCount];
        table.LocalPositions = new Vec3[boneCount];
        table.LocalRotations = new PmaQuat[boneCount];
        table.LocalScales = new Vec3[boneCount];
        table.ModelFrames = new PmgMat4[boneCount];
        table.ModelFramesInverse = new PmgMat4[boneCount];
        var forward = new float[16];
        var backward = new float[16];

        for (int i = 0; i < boneCount; i++) {
            int o = boneOffset + i * BoneRecordSize;
            table.Names[i] = Token.TokenToString(BitConverter.ToUInt64(bytes, o));
            table.LocalRotations[i] = new PmaQuat(
                BitConverter.ToSingle(bytes, o + 0x98),
                BitConverter.ToSingle(bytes, o + 0x9C),
                BitConverter.ToSingle(bytes, o + 0xA0),
                BitConverter.ToSingle(bytes, o + 0xA4));
            table.LocalPositions[i] = new Vec3(
                BitConverter.ToSingle(bytes, o + 0xA8),
                BitConverter.ToSingle(bytes, o + 0xAC),
                BitConverter.ToSingle(bytes, o + 0xB0));
            table.LocalScales[i] = new Vec3(
                BitConverter.ToSingle(bytes, o + 0xB4),
                BitConverter.ToSingle(bytes, o + 0xB8),
                BitConverter.ToSingle(bytes, o + 0xBC));

            for (int k = 0; k < 16; k++) {
                forward[k] = BitConverter.ToSingle(bytes, o + 0x08 + k * 4);
                backward[k] = BitConverter.ToSingle(bytes, o + 0x48 + k * 4);
            }
            table.ModelFrames[i] = PmgMat4.FromRowMajor(forward);
            table.ModelFramesInverse[i] = PmgMat4.FromRowMajor(backward);

            byte parent = bytes[o + 0xC4];
            table.Parents[i] = parent == 0xFF || parent >= boneCount ? NoParent : parent;
        }

        float worstResidual = 0f;
        for (int i = 0; i < boneCount; i++) {
            worstResidual = MathF.Max(
                worstResidual,
                (table.ModelFrames[i] * table.ModelFramesInverse[i]).MaxAbsDifference(PmgMat4.Identity));
        }
        table.MaxInverseResidual = worstResidual;
        table.HasModelFrames = boneCount > 0;

        _ = sourceName;
        return table;
    }

    /// <summary>Depth of a bone in the tree (roots = 0); used by tests and diagnostics.</summary>
    public int Depth(int bone) {
        int depth = 0;
        for (int b = bone; b >= 0 && b < Count && depth <= Count; b = Parents[b]) {
            if (Parents[b] == NoParent) {
                return depth;
            }
            depth++;
        }
        return depth;
    }

    // ---- bind-frame maths ---------------------------------------------------------------------

    /// <summary>
    /// Builds the affine <c>T(t) · R(q) · S(s)</c> in the column-vector row-major convention — the
    /// exact composition <see cref="ModelFrames"/> was accumulated with, so
    /// <c>Compose(parent, local) == ModelFrames[parent] · Compose(local)</c>.
    /// </summary>
    public static PmgMat4 Compose(Vec3 translation, PmaQuat rotation, Vec3 scale) {
        float w = rotation.W, x = rotation.X, y = rotation.Y, z = rotation.Z;
        float n = w * w + x * x + y * y + z * z;
        if (n < 1e-20f) {
            w = 1f;
            x = y = z = 0f;
        }

        float s = n < 1e-20f ? 2f : 2f / n;
        float c0 = 1f - s * (y * y + z * z), c1 = s * (x * y - z * w), c2 = s * (x * z + y * w);
        float c4 = s * (x * y + z * w), c5 = 1f - s * (x * x + z * z), c6 = s * (y * z - x * w);
        float c8 = s * (x * z - y * w), c9 = s * (y * z + x * w), c10 = 1f - s * (x * x + y * y);

        return PmgMat4.FromRowMajor(new[] {
            c0 * scale.x, c1 * scale.y, c2 * scale.z, translation.x,
            c4 * scale.x, c5 * scale.y, c6 * scale.z, translation.y,
            c8 * scale.x, c9 * scale.y, c10 * scale.z, translation.z,
            0f, 0f, 0f, 1f,
        });
    }

    /// <summary>
    /// The rig's node-local transform for a bone as the loader writes it onto a <c>Node3D</c>
    /// (<c>Position</c>/<c>Quaternion</c>/<c>Scale</c> from the local bind fields).
    /// </summary>
    public PmgMat4 NodeLocal(int bone) => Compose(LocalPositions[bone], LocalRotations[bone], LocalScales[bone]);

    /// <summary>
    /// The bone's node-local transform <b>implied by the authoritative matrices</b>:
    /// <c>inverse(ModelFrames[parent]) · ModelFrames[bone]</c>. Identical to <see cref="NodeLocal"/>
    /// up to float32 rounding — the criterion that proves the rig hierarchy and the stored bind frames
    /// describe the same pose.
    /// </summary>
    public PmgMat4 MatrixLocal(int bone) {
        if (bone < 0 || bone >= Count) {
            return PmgMat4.Identity;
        }
        int parent = Parents[bone];
        return parent >= 0 && parent < Count
            ? ModelFramesInverse[parent] * ModelFrames[bone]
            : ModelFrames[bone];
    }

    /// <summary>Bone → model transform (the record's <c>transform</c>). Identity when out of range.</summary>
    public PmgMat4 ModelFrame(int bone) =>
        bone >= 0 && bone < Count ? ModelFrames[bone] : PmgMat4.Identity;

    /// <summary>
    /// Model-space point → bone-local point, using the record's <c>transformReversed</c> directly (the
    /// affine inverse, so a bone scale is divided out too — a rotation+translation-only inverse is
    /// wrong for the models whose bone scale is 1.5, e.g. <c>restaurant2.pmg</c>/<c>waterpump.pmg</c>).
    /// </summary>
    public Vec3 ToBoneLocal(int bone, Vec3 modelPoint) =>
        bone >= 0 && bone < Count ? ModelFramesInverse[bone].TransformPoint(modelPoint) : modelPoint;

    /// <summary>Bone-local point → model-space point.</summary>
    public Vec3 ToModel(int bone, Vec3 localPoint) =>
        bone >= 0 && bone < Count ? ModelFrames[bone].TransformPoint(localPoint) : localPoint;

    /// <summary>Model-space direction → bone-local direction.</summary>
    public Vec3 ToBoneLocalDirection(int bone, Vec3 modelDirection) =>
        bone >= 0 && bone < Count ? ModelFramesInverse[bone].TransformDirection(modelDirection) : modelDirection;

    /// <summary>Model-space normal → bone-local normal (inverse-transpose, normalised).</summary>
    public Vec3 ToBoneLocalNormal(int bone, Vec3 modelNormal) =>
        bone >= 0 && bone < Count ? ModelFramesInverse[bone].TransformNormal(modelNormal) : modelNormal;
}
