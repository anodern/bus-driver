using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs;

/// <summary>
/// CPU <b>linear-blend skinning</b> (LBS) for one PMG mesh: the replacement for the per-bone rigid
/// segmentation that made a soft part (the flag cloth) fall apart into several layers.
///
/// <para><b>The defect it removes.</b> Rigid segmentation hangs every vertex on the bone the bind table
/// names as dominant, so a triangle whose three vertices belong to different bones is torn open: the
/// <c>--pmg-skin-probe</c> measured the rigid realisation deviating from the true weighted skin by
/// <b>0.997 model units</b> on <c>flags.pmg</c> (0.099 on <c>heli.pmg</c>) — the numerical form of the
/// "layers" the author saw. Blending the same bind table instead keeps the surface continuous.</para>
///
/// <para><b>The maths.</b> Per vertex, <c>v' = Σ_i w_i · (M_i(pose) · B_i) · v</c> with
/// <c>B_i = transformReversed_i</c> (the PMG record's stored affine bind inverse, see
/// <see cref="PmgBoneTable.ModelFramesInverse"/>) and <c>M_i(pose)</c> the bone's <b>model-space</b>
/// pose matrix for the current frame. Normals use the same blended matrix's 3×3 part, renormalised
/// (every shipped bone scale is uniform, and the bind inverse already divides any bone scale out).
/// The per-vertex influences come from <see cref="PmgSkinBinding.BuildSkinWeights"/> — the single
/// authority the probe also measures — so the renderer cannot drift from the analysed weights; the
/// discarded share of a 5-slot group (<c>flags.pmg</c>) is renormalised and reported, never silent.</para>
///
/// <para><b>Why CPU.</b> The shipped animated meshes are tiny (the whole <c>flags.pmg</c> is 210 vertices,
/// all eight animated models together 5668), so evaluating LBS on the CPU costs microseconds per frame
/// and — unlike a <c>Skeleton3D</c> + <c>Skin</c> GPU path — is exercised by the engine-free smoke probe,
/// which is what makes the "weighted reference" acceptance figure an assertion about the shipped
/// implementation rather than about a hypothetical one.</para>
///
/// <para>Engine-agnostic: <see cref="Vec3"/>/<see cref="Vec2"/>/<see cref="PmgMat4"/> only, no Godot
/// types, no file access. The Godot side (<c>PmgSkinnedMeshInstance</c>) owns the vertex arrays and
/// feeds <see cref="ApplyPose"/> the bone model matrices it reads off the rig each frame.</para>
/// </summary>
public sealed class PmgSkinnedMesh {
    /// <summary>Influences kept per vertex (the shipped tables use at most 5 slots, only <c>flags.pmg</c>).</summary>
    public const int MaxInfluences = 4;

    readonly PmgMat4[] _inverseBind;
    readonly int[] _influenceBone;
    readonly float[] _influenceWeight;
    readonly float[] _skin; // 12 floats (rows 0…2 of a 4×4) per bone, rewritten by ApplyPose

    /// <summary>The mesh the skin was built from (read-only use; its arrays are copied).</summary>
    public PmgFile.Mesh Source { get; }

    /// <summary>Vertices in the source mesh.</summary>
    public int VertexCount { get; }

    /// <summary>Bones in the model's bone table.</summary>
    public int BoneCount { get; }

    /// <summary>Source vertices in <b>model space</b> (the PMG coordinates, unmodified).</summary>
    public Vec3[] Vertices { get; }

    /// <summary>Source normals in model space.</summary>
    public Vec3[] Normals { get; }

    /// <summary>Source UVs (PMG order, not yet flipped for Godot).</summary>
    public Vec2[] Uvs { get; }

    /// <summary>Source triangle list: three vertex indices per triangle, no duplication.</summary>
    public int[] Indices { get; }

    /// <summary>Triangles in the source mesh.</summary>
    public int TriangleCount => Indices.Length / 3;

    /// <summary>True when the influences came from the mesh's own bind table (not the geometric fallback).</summary>
    public bool UsedBindTable { get; }

    /// <summary>Vertices with at least one non-zero influence.</summary>
    public int SkinnedVertexCount { get; }

    /// <summary>Vertices with two or more influences (the ones rigid segmentation moved).</summary>
    public int WeightedVertexCount { get; }

    /// <summary>Vertices whose bind group names no bone (pinned to bone 0's frame, as before).</summary>
    public int UnskinnedVertexCount { get; }

    /// <summary>Vertices that lost at least one influence to the <see cref="MaxInfluences"/> cap.</summary>
    public int CappedVertexCount { get; }

    /// <summary>Largest <b>share</b> of a vertex's table weight the cap discarded (0 when nothing was).</summary>
    public float MaxDroppedWeight { get; }

    /// <summary>Sum over the capped vertices of the weight share the cap discarded.</summary>
    public double DroppedWeightTotal { get; }

    /// <summary>Largest influence count actually used by any vertex.</summary>
    public int MaxInfluencesUsed { get; }

    /// <summary>
    /// Vertex count per (dominant) bone index — diagnostics for "which bones does this mesh actually
    /// follow". The first non-negative influence slot of each vertex is counted.
    /// </summary>
    public Dictionary<int, int> VertexCountsPerBone() {
        var counts = new Dictionary<int, int>();
        for (int v = 0; v < VertexCount; v++) {
            for (int k = 0; k < MaxInfluences; k++) {
                int bone = _influenceBone[(v * MaxInfluences) + k];
                if (bone < 0) {
                    continue;
                }
                counts.TryGetValue(bone, out int n);
                counts[bone] = n + 1;
                break;
            }
        }
        return counts;
    }

    /// <summary>Output of <see cref="ApplyPose"/>: skinned model-space positions.</summary>
    public Vec3[] PosedVertices { get; }

    /// <summary>Output of <see cref="ApplyPose"/>: skinned model-space normals (normalised).</summary>
    public Vec3[] PosedNormals { get; }

    /// <summary>
    /// Builds the skin of one mesh against a model bone table. The influences are
    /// <see cref="PmgSkinBinding.BuildSkinWeights"/>' (the mesh's own bind table, or that class's
    /// documented geometric fallback when the mesh has none).
    /// </summary>
    /// <exception cref="ArgumentException">The mesh has no vertices or the model has no bones.</exception>
    public PmgSkinnedMesh(PmgFile.Mesh mesh, PmgBoneTable bones) {
        Source = mesh ?? throw new ArgumentNullException(nameof(mesh));
        if (bones == null || bones.Count == 0) {
            throw new ArgumentException("skinning needs a PMG bone table", nameof(bones));
        }
        if (mesh.vertex == null || mesh.vertex.Length == 0) {
            throw new ArgumentException("mesh has no vertices", nameof(mesh));
        }

        VertexCount = mesh.vertex.Length;
        BoneCount = bones.Count;
        UsedBindTable = mesh.HasBindTable && mesh.bindGroups.Length == VertexCount;

        Vertices = (Vec3[])mesh.vertex.Clone();
        Normals = mesh.normal != null && mesh.normal.Length == VertexCount
            ? (Vec3[])mesh.normal.Clone()
            : new Vec3[VertexCount];
        Uvs = mesh.uv != null && mesh.uv.Length == VertexCount
            ? (Vec2[])mesh.uv.Clone()
            : new Vec2[VertexCount];

        Indices = new int[mesh.triangle?.Length ?? 0];
        for (int i = 0; i < Indices.Length; i++) {
            Indices[i] = mesh.triangle![i];
        }

        _inverseBind = new PmgMat4[BoneCount];
        for (int b = 0; b < BoneCount; b++) {
            _inverseBind[b] = bones.ModelFramesInverse[b];
        }

        PmgSkinBinding.SkinWeights weights = PmgSkinBinding.BuildSkinWeights(mesh, bones);
        _influenceBone = new int[VertexCount * MaxInfluences];
        _influenceWeight = new float[VertexCount * MaxInfluences];
        for (int i = 0; i < _influenceBone.Length; i++) {
            _influenceBone[i] = -1;
        }

        int skinned = 0, maxUsed = 0;
        for (int v = 0; v < VertexCount; v++) {
            int used = 0;
            for (int i = 0; i < MaxInfluences; i++) {
                int b = weights.Bones[v * MaxInfluences + i];
                float w = weights.Weights[v * MaxInfluences + i];
                if (b < 0 || b >= BoneCount || w <= 0f) {
                    continue;
                }
                _influenceBone[v * MaxInfluences + i] = b;
                _influenceWeight[v * MaxInfluences + i] = w;
                used++;
            }
            if (used > 0) {
                skinned++;
            }
            maxUsed = Math.Max(maxUsed, used);
        }

        // How much of a group's weight the 4-slot cap discards. Groups are shared between vertices, so
        // the per-group figures are computed once.
        var groupDistinct = new Dictionary<int, int>();
        var groupDropped = new Dictionary<int, float>();
        int capped = 0;
        double droppedTotal = 0;
        float maxDropped = 0f;
        int maxGroupDistinct = 0;
        if (UsedBindTable) {
            var merged = new Dictionary<int, double>();
            for (int v = 0; v < VertexCount; v++) {
                int group = mesh.bindGroups[v];
                if (!groupDropped.TryGetValue(group, out float dropped)) {
                    merged.Clear();
                    for (int s = 0; s < mesh.bindStride; s++) {
                        int b = mesh.BindBone(group, s);
                        if (b < 0 || b >= BoneCount) {
                            continue;
                        }
                        double w = mesh.BindWeight(group, s);
                        if (w <= 0.0) {
                            continue;
                        }
                        merged.TryGetValue(b, out double existing);
                        merged[b] = existing + w;
                    }

                    var shares = new List<double>(merged.Values);
                    shares.Sort((a, b) => b.CompareTo(a));
                    double all = 0.0, kept = 0.0;
                    for (int i = 0; i < shares.Count; i++) {
                        all += shares[i];
                        if (i < MaxInfluences) {
                            kept += shares[i];
                        }
                    }
                    dropped = all > 0.0 ? (float)((all - kept) / all) : 0f;
                    groupDropped[group] = dropped;
                    groupDistinct[group] = merged.Count;
                    maxGroupDistinct = Math.Max(maxGroupDistinct, merged.Count);
                }

                if (dropped > 0f) {
                    capped++;
                    droppedTotal += dropped;
                    maxDropped = MathF.Max(maxDropped, dropped);
                }
            }
        }

        SkinnedVertexCount = skinned;
        WeightedVertexCount = weights.BlendedVertices;
        UnskinnedVertexCount = weights.UnskinnedVertices;
        CappedVertexCount = capped;
        MaxDroppedWeight = maxDropped;
        DroppedWeightTotal = droppedTotal;
        MaxInfluencesUsed = UsedBindTable ? Math.Max(maxUsed, Math.Min(maxGroupDistinct, MaxInfluences)) : maxUsed;

        _skin = new float[BoneCount * 12];
        PosedVertices = new Vec3[VertexCount];
        PosedNormals = new Vec3[VertexCount];

        // Bind pose (identity skin) so a mesh built for a rig that is never animated is still correct.
        ApplyPose(null);
    }

    /// <summary>Bone index of influence <paramref name="slot"/> of <paramref name="vertex"/>, or -1.</summary>
    public int InfluenceBone(int vertex, int slot) {
        if (vertex < 0 || vertex >= VertexCount || slot < 0 || slot >= MaxInfluences) {
            return -1;
        }
        return _influenceBone[vertex * MaxInfluences + slot];
    }

    /// <summary>Normalised weight of influence <paramref name="slot"/> of <paramref name="vertex"/>.</summary>
    public float InfluenceWeight(int vertex, int slot) {
        if (vertex < 0 || vertex >= VertexCount || slot < 0 || slot >= MaxInfluences) {
            return 0f;
        }
        return _influenceWeight[vertex * MaxInfluences + slot];
    }

    /// <summary>
    /// Evaluates LBS for one frame. <paramref name="boneModel"/> holds each bone's <b>model-space</b>
    /// pose matrix for that frame (<c>M_i(pose)</c>; null or a short array means the bind pose, i.e. the
    /// source geometry is reproduced exactly).
    /// </summary>
    public void ApplyPose(PmgMat4[]? boneModel) {
        for (int b = 0; b < BoneCount; b++) {
            PmgMat4 pose = boneModel != null && b < boneModel.Length ? boneModel[b] : PmgMat4.Identity;
            PmgMat4 m = pose * _inverseBind[b];
            int o = b * 12;
            _skin[o + 0] = m[0, 0];
            _skin[o + 1] = m[0, 1];
            _skin[o + 2] = m[0, 2];
            _skin[o + 3] = m[0, 3];
            _skin[o + 4] = m[1, 0];
            _skin[o + 5] = m[1, 1];
            _skin[o + 6] = m[1, 2];
            _skin[o + 7] = m[1, 3];
            _skin[o + 8] = m[2, 0];
            _skin[o + 9] = m[2, 1];
            _skin[o + 10] = m[2, 2];
            _skin[o + 11] = m[2, 3];
        }

        for (int v = 0; v < VertexCount; v++) {
            float a0 = 0f, a1 = 0f, a2 = 0f, a3 = 0f;
            float a4 = 0f, a5 = 0f, a6 = 0f, a7 = 0f;
            float a8 = 0f, a9 = 0f, a10 = 0f, a11 = 0f;
            int used = 0, onlyBone = -1;
            int vi = v * MaxInfluences;

            for (int i = 0; i < MaxInfluences; i++) {
                int b = _influenceBone[vi + i];
                float w = _influenceWeight[vi + i];
                if (b < 0 || w <= 0f) {
                    continue;
                }
                used++;
                onlyBone = b;
                int o = b * 12;
                a0 += w * _skin[o + 0];
                a1 += w * _skin[o + 1];
                a2 += w * _skin[o + 2];
                a3 += w * _skin[o + 3];
                a4 += w * _skin[o + 4];
                a5 += w * _skin[o + 5];
                a6 += w * _skin[o + 6];
                a7 += w * _skin[o + 7];
                a8 += w * _skin[o + 8];
                a9 += w * _skin[o + 9];
                a10 += w * _skin[o + 10];
                a11 += w * _skin[o + 11];
            }

            if (used == 0) {
                PosedVertices[v] = Vertices[v];
                PosedNormals[v] = Normals[v];
                continue;
            }

            if (used == 1) {
                // A single influence is a rigid transform. Evaluating it the way the pre-LBS per-bone
                // path did — bone-local point first, then the bone's pose — keeps every single-influence
                // vertex (a door leaf, a rotor blade, 17 of the 20 shipped animated meshes) <b>bit
                // identical</b> to the old output, so the accepted criterion "single-influence vertices
                // have exactly zero error" holds literally rather than only to float noise.
                PmgMat4 bind = _inverseBind[onlyBone];
                PmgMat4 pose = boneModel != null && onlyBone < boneModel.Length
                    ? boneModel[onlyBone]
                    : PmgMat4.Identity;
                PosedVertices[v] = pose.TransformPoint(bind.TransformPoint(Vertices[v]));
                PosedNormals[v] = Normalise(
                    pose.TransformNormal(bind.TransformNormal(Normals[v])), Normals[v]);
                continue;
            }

            Vec3 p = Vertices[v];
            PosedVertices[v] = new Vec3(
                a0 * p.x + a1 * p.y + a2 * p.z + a3,
                a4 * p.x + a5 * p.y + a6 * p.z + a7,
                a8 * p.x + a9 * p.y + a10 * p.z + a11);

            Vec3 n = Normals[v];
            var rotated = new Vec3(
                a0 * n.x + a1 * n.y + a2 * n.z,
                a4 * n.x + a5 * n.y + a6 * n.z,
                a8 * n.x + a9 * n.y + a10 * n.z);
            PosedNormals[v] = Normalise(rotated, n);
        }
    }

    static Vec3 Normalise(Vec3 v, Vec3 fallback) {
        float length = MathF.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
        if (length < 1e-20f || !float.IsFinite(length)) {
            return fallback;
        }
        return new Vec3(v.x / length, v.y / length, v.z / length);
    }
}
